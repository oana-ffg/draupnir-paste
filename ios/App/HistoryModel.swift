import LocalAuthentication
import SwiftUI
import UniformTypeIdentifiers

@MainActor
final class HistoryModel: ObservableObject {
    /// Boards the app provides; a label may not take these names.
    static let builtInBoards = ["all", "pinned", "staged", "private", "vault", "archive", "activity"]

    @Published var query = ""
    @Published var board = "all"
    @Published private(set) var labels: [String] = []
    @Published private(set) var clips: [Clip] = []
    @Published private(set) var ready = false
    @Published private(set) var hasMore = false
    @Published private(set) var account: Account?
    @Published private(set) var syncing = false
    @Published private(set) var configuring = false
    @Published private(set) var syncState = ""
    /// Why sync stopped until the user acts, such as a revoked device.
    @Published private(set) var stopped: CoreError.Code?
    @Published private(set) var devices: [Device]?
    @Published private(set) var devicesFailure: String?
    @Published private(set) var problems = Problems()
    @Published private(set) var failedShares: [URL] = []
    /// Private clips shown unmasked. Cleared whenever Draupnir leaves the screen.
    @Published private(set) var revealed: Set<String> = []
    /// A short confirmation.
    @Published var message: String?
    /// A failed action the user just took.
    @Published var failure: String?

    let thumbnails = Thumbnails()
    private let core = Core()
    private var generation = 0
    /// The query and board the shown pages belong to.
    private var shown: (query: String, board: String)?
    private var nextSync = Date.distantFuture
    private var nextMaintenance = Date.distantPast
    private var schedule = SyncSchedule()
    private var active = false
    private var copying = false
    /// Device authentication for possible secrets lasts until Draupnir leaves the screen.
    private var unlocked = false

    func run() async {
        active = true
        await refresh(userInitiated: true)
        while !Task.isCancelled {
            if ready && Date.now >= nextMaintenance { await maintain() }
            if Date.now >= nextSync { await sync() }
            do { try await Task.sleep(for: .seconds(1)) }
            catch is CancellationError { return }
            catch { failure = error.localizedDescription; return }
        }
    }

    /// Draupnir left the screen: forget device authentication and reveals.
    func pause() {
        active = false
        unlocked = false
        revealed = []
    }

    /// iOS would not register or schedule background refresh.
    func refreshUnavailable() {
        problems.set(.refresh, [Problems.Entry(code: "refresh_unavailable", message: RefreshRequest.unavailable)])
    }

    /// Ask iOS for a background refresh whenever Draupnir leaves the screen,
    /// so shares the extension could not announce are still imported. With
    /// sync on, each refresh asks for the next one.
    func scheduleRefresh() async {
        do {
            try await RefreshRequest.submit(after: 15 * 60)
            problems.set(.refresh, [Problems.Entry]())
        } catch {
            refreshUnavailable()
        }
    }

    func backgroundRefresh() async -> Bool {
        do {
            try await RefreshCycle.run(
                available: { !active && UIApplication.shared.isProtectedDataAvailable },
                optedIn: { Core.syncEnabled },
                reschedule: { await scheduleRefresh() },
                drain: {
                    problems.set(.history, try await core.open())
                    try Task.checkCancellation()
                    guard UIApplication.shared.isProtectedDataAvailable else { return }
                    record(try await core.drain())
                },
                sync: {
                    guard !syncing, !configuring, schedule.stopped == nil, Date.now >= nextSync || !schedule.backingOff
                    else { return }
                    syncing = true
                    defer { syncing = false }
                    do { applied(try await core.sync()) }
                    catch is CancellationError { throw CancellationError() }
                    catch { failed(error) }
                })
            return failedShares.isEmpty
        } catch is CancellationError { return false }
        catch {
            problems.set(.imports, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                   message: "Background import failed. " + Self.describe(error),
                                                   actions: [.retryImports])])
            return false
        }
    }

    /// Open history, import shares, reload and sync. When the user asks
    /// (pull to refresh, returning to Draupnir), sync now despite any backoff.
    func refresh(userInitiated: Bool = false) async {
        do {
            problems.set(.history, try await core.open())
            ready = true
        } catch {
            problems.set(.history, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                   message: "History could not be opened. " + Self.describe(error))])
            return
        }
        await loadAccount()
        await importShares()
        await load()
        if userInitiated { schedule.reset(); stopped = nil }
        scheduleSync(in: 0)
    }

    private func loadAccount() async {
        do {
            account = try await core.account()
            problems.set(.pairing, [Problems.Entry]())
        } catch {
            account = nil
            problems.set(.pairing, [Problems.Entry(code: "pairing_unreadable",
                                                message: "The sync pairing cannot be read. " + Self.describe(error),
                                                actions: [.forgetPairing])])
        }
    }

    private func maintain() async {
        do {
            let reply = try await core.maintain()
            problems.set(.maintenance, reply.problems)
            if reply.more {
                nextMaintenance = .now
            } else {
                nextMaintenance = .now.addingTimeInterval(3600)
                await load()
            }
        } catch {
            problems.set(.maintenance, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                 message: "Expiry and cleanup failed. " + Self.describe(error))])
            nextMaintenance = .now.addingTimeInterval(60)
        }
    }

    // MARK: History

    /// Reload keeps as many clips as are shown, so earlier "Load more" pages
    /// survive syncs and edits. `more` appends the next keyset page.
    func load(more: Bool = false) async {
        guard ready else { return }
        generation += 1
        let request = generation
        let search = query
        let filter = board
        let continuing = shown?.query == search && shown?.board == filter
        func current() -> Bool { request == generation && query == search && board == filter }
        do {
            if more {
                guard continuing, let last = clips.last else { return }
                let page = try await core.page(query: search, board: filter, after: last)
                guard current() else { return }
                clips = clips.appending(page: page)
                hasMore = page.count == Core.pageSize
            } else {
                let count = continuing ? max(Core.pageSize, clips.count) : Core.pageSize
                let fresh = try await core.reload(query: search, board: filter, count: count)
                let boards = try await core.labels()
                guard current() else { return }
                clips = fresh
                labels = boards
                shown = (search, filter)
                hasMore = fresh.count == count
                if !Self.builtInBoards.contains(board) && !boards.contains(board) { board = "all" }
            }
        } catch { failure = "History could not be read. " + Self.describe(error) }
    }

    func paste(_ providers: [NSItemProvider]) async {
        do {
            let outbox = try Storage.outbox(initialize: true)
            let (saved, refusal) = await Input.enqueue(providers, outbox: outbox, source: .paste)
            if let refusal { failure = "Pasted \(saved) of \(providers.count). \(refusal)" }
        } catch { failure = Outbox.describe(error) }
        await importShares()
        await load()
    }

    private func importShares() async {
        do { record(try await core.drain()) }
        catch is CancellationError { return }
        catch {
            problems.set(.imports, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                   message: "Shares could not be imported. " + Self.describe(error),
                                                   actions: [.retryImports])])
        }
    }

    private func record(_ report: ImportReport) {
        failedShares = report.failed
        var entries: [Problems.Entry] = []
        if let reason = report.reason, !report.failed.isEmpty {
            entries.append(Problems.Entry(
                code: "import_failed",
                message: "\(report.failed.count) encrypted shares could not be imported. \(reason)",
                actions: [.retryImports, .discardFailedShares]))
        }
        if let cleanup = report.cleanup {
            entries.append(Problems.Entry(code: CoreError.Code.storageUnavailable.rawValue,
                                          message: "Incomplete shares could not be removed. \(cleanup)"))
        }
        problems.set(.imports, entries)
        var parts: [String] = []
        if report.saved > 0 { parts.append("Saved \(report.saved) to history") }
        if report.kept > 0 { parts.append("Kept \(report.kept) on this device only, as possible secrets") }
        if !parts.isEmpty {
            message = parts.joined(separator: ". ")
            scheduleSync(in: 2)
        }
    }

    func retryImports() async {
        await importShares()
        await load()
    }

    func discardFailedShares() async {
        do {
            try Storage.outbox(initialize: false).discard(failedShares)
            message = "Discarded encrypted shares"
        } catch { failure = Outbox.describe(error) }
        await importShares()
    }

    func edit(_ item: Clip, pinned: Bool, label: String) async {
        do {
            try await core.edit(item.id, pinned: pinned, label: label)
            scheduleSync(in: 2)
            await load()
        } catch { failure = Self.describe(error) }
    }

    func delete(_ item: Clip) async {
        do {
            problems.set(.deletion, try await core.delete(item.id))
            scheduleSync(in: 2)
            await load()
        } catch { failure = Self.describe(error) }
    }

    // MARK: Possible secrets

    /// Device authentication, once per visit to Draupnir.
    private func unlock() async -> Bool {
        if unlocked { return true }
        let context = LAContext()
        do {
            try await context.evaluatePolicy(.deviceOwnerAuthentication,
                                             localizedReason: "Show and use possible secrets kept on this device.")
            unlocked = true
            return true
        } catch let error as LAError where [.userCancel, .appCancel, .systemCancel].contains(error.code) {
            return false
        } catch let error as LAError where error.code == .passcodeNotSet {
            failure = "Set a device passcode to show possible secrets."
            return false
        } catch {
            failure = "Device authentication failed."
            return false
        }
    }

    func toggleReveal(_ clip: Clip) async {
        if revealed.contains(clip.id) {
            revealed.remove(clip.id)
        } else if await unlock() {
            revealed.insert(clip.id)
        }
    }

    /// "Not a secret": the clip becomes ordinary history and syncs. It
    /// reveals the clip, so it needs device authentication too.
    func declassify(_ clip: Clip) async {
        guard await unlock() else { return }
        do {
            try await core.declassify(clip.id)
            revealed.remove(clip.id)
            message = "Moved to history. It syncs to your other devices."
            scheduleSync(in: 2)
            await load()
        } catch { failure = Self.describe(error) }
    }

    /// Copy to this device's pasteboard only. A possible secret needs device
    /// authentication and expires from the pasteboard after a minute.
    func copy(_ clip: Clip, mode: String = "original") async {
        guard !copying else { return }
        copying = true
        defer { copying = false }
        if clip.isPrivate { guard await unlock() else { return } }
        do {
            let item = try await core.item(clip.id, mode: mode)
            guard active else { throw Problem("Return to Draupnir to copy this item.") }
            var representations: [String: Any] = [:]
            if !item.text.isEmpty { representations[UTType.utf8PlainText.identifier] = item.text }
            if item.kind == "url", let url = URL(string: item.text), !url.isFileURL {
                representations[UTType.url.identifier] = url
            }
            let types: [String: UTType] = ["png": .png, "webp": .webP, "jpeg": .jpeg, "html": .html, "rtf": .rtf]
            if let data = item.data, let type = types[item.kind] {
                representations[type.identifier] = data
            }
            guard !representations.isEmpty else { throw Problem("No content in this format.") }
            var options: [UIPasteboard.OptionsKey: Any] = [.localOnly: true]
            if clip.isPrivate { options[.expirationDate] = Date.now.addingTimeInterval(60) }
            UIPasteboard.general.setItems([representations], options: options)
            message = clip.isPrivate ? "Copied on this device for one minute" : "Copied on this device"
        } catch { failure = Self.describe(error) }
    }

    // MARK: Sync

    enum Change {
        case join(Pairing), enable, disable, revoke(Device), forget
    }

    func configure(_ change: Change) async {
        guard !configuring else { return }
        configuring = true
        defer { configuring = false }
        nextSync = .distantFuture
        await finishSync()
        var unpairable: Problems.Entry?
        do {
            switch change {
            case .join(let pairing):
                try await core.join(pairing)
                message = "Paired. Sync is on."
            case .enable: await core.setEnabled(true)
            case .disable: await core.setEnabled(false)
            case .revoke(let device):
                try await core.revoke(device.id)
                message = device.current ? "This device was revoked and its pairing forgotten" : "Device revoked"
            case .forget:
                try await core.forget()
                message = "Pairing forgotten on this device"
            }
            schedule.reset()
            stopped = nil
            syncState = ""
            problems.set(.sync, [Problems.Entry]())
        } catch {
            let text = SyncSchedule.message(for: error) ?? "Sync is still running. Try again in a moment."
            failure = text
            if case .join = change, SyncSchedule.code(of: error) == .accountMismatch {
                // History is still bound to an account this device holds no
                // pairing for; Forget is the only way to pair again.
                unpairable = Problems.Entry(code: CoreError.Code.accountMismatch.rawValue, message: text,
                                            actions: [.forgetPairing])
            }
        }
        await loadAccount()
        if let unpairable { problems.set(.pairing, [unpairable]) }
        devices = nil
        if account != nil { await loadDevices() }
        scheduleSync(in: 0)
    }

    func loadDevices() async {
        guard account != nil else {
            devices = nil
            return
        }
        await finishSync()
        do {
            devices = try await core.devices()
            devicesFailure = nil
        } catch {
            devicesFailure = SyncSchedule.message(for: error) ?? "Sync is still running. Try again in a moment."
        }
    }

    /// Calls that take the core's sync lock wait for a running sync, which
    /// would otherwise make them fail as busy.
    private func finishSync() async {
        while syncing {
            do { try await Task.sleep(for: .milliseconds(200)) }
            catch { return }
        }
    }

    /// Sync soon, unless sync is off, stopped or backing off after a failure.
    private func scheduleSync(in seconds: TimeInterval) {
        guard account?.enabled == true, schedule.stopped == nil, !schedule.backingOff else { return }
        nextSync = min(nextSync, .now.addingTimeInterval(seconds))
    }

    /// "Sync now": try immediately, whatever the backoff.
    func syncNow() async {
        schedule.reset()
        stopped = nil
        await sync()
    }

    func sync() async {
        guard account?.enabled == true, !syncing, !configuring, active, schedule.stopped == nil else { return }
        syncing = true
        defer { syncing = false }
        nextSync = .distantFuture
        do {
            let reply = try await core.sync()
            guard account?.enabled == true, !configuring else { return }
            applied(reply)
            await load()
        } catch {
            guard account?.enabled == true, !configuring else { return }
            failed(error)
        }
    }

    private func applied(_ reply: SyncReply) {
        let wait = schedule.succeeded(more: reply.more, retryAfter: reply.retryAfter)
        stopped = nil
        problems.set(.sync, reply.problems)
        syncState = reply.more ? "Receiving more history…"
            : "Synced at \(Date.now.formatted(date: .omitted, time: .shortened))"
        nextSync = .now.addingTimeInterval(wait)
    }

    private func failed(_ error: Error) {
        let code = SyncSchedule.code(of: error)
        let next = schedule.failed(code)
        let text = SyncSchedule.message(for: error)
        switch next {
        case .stop:
            stopped = code
            syncState = "Sync stopped"
            nextSync = .distantFuture
        case .after(let wait):
            nextSync = .now.addingTimeInterval(wait)
            if text != nil { syncState = "Retrying in \(Int(wait)) seconds" }
        }
        // `busy` resolves itself and keeps the problems already listed.
        guard let text else { return }
        let actions: [Problems.Action] = next == .stop ? [.forgetPairing] : [.syncNow]
        problems.set(.sync, [Problems.Entry(code: code.rawValue, message: text, actions: actions)])
    }

    /// A message for people. Only the core's and Draupnir's own messages are
    /// shown; system errors can name file paths.
    static func describe(_ error: Error) -> String {
        (error as? CoreError)?.message ?? (error as? Problem)?.message ?? "Something went wrong."
    }
}
