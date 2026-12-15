import Combine
import CoreGraphics
import Foundation
import UniformTypeIdentifiers

@MainActor
final class HistoryModel: ObservableObject {
    @Published var query = ""
    @Published var board: Board = .all {
        didSet { if board == .private { query = "" } }
    }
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
    /// Shares still in the outbox that need a decision.
    @Published private(set) var waiting = ImportReport()
    struct Detail: Identifiable {
        let id = UUID()
        let item: Clip
        let image: CGImage?
        let markup: String?
        fileprivate let visit: UUID
    }
    @Published private(set) var detail: Detail?
    /// A short confirmation.
    @Published var message: String?
    /// A failed action the user just took.
    @Published var failure: String?

    let thumbnails: Thumbnails
    private let services: Services
    private let core: Core
    private var generation = 0
    /// The shown pages and the query and board they belong to.
    private var pager = Pager()
    private var shown: (query: String, board: Board)?
    private var nextSync = Date.distantFuture
    private var nextMaintenance = Date.distantPast
    private var schedule = SyncSchedule()
    private var active = false
    private var copying = false
    private let gate: PrivacyGate

    init(services: Services) {
        self.services = services
        gate = PrivacyGate(authenticator: services.authenticator)
        core = Core(bridge: services.bridge, preferences: services.preferences, pairing: services.pairing,
                    outbox: services.outbox,
                    history: services.history, recognize: services.recognize)
        thumbnails = Thumbnails(bridge: services.bridge)
    }

    func activate() async {
        guard services.system.protectedDataAvailable else { endVisit(); return }
        active = true
        if gate.becameActive() { await refresh(userInitiated: true) }
    }

    func run() async {
        await activate()
        while active && !Task.isCancelled {
            if ready && services.clock.now >= nextMaintenance { await maintain() }
            if services.clock.now >= nextSync { await sync() }
            do { try await Task.sleep(for: .seconds(1)) }
            catch is CancellationError { return }
            catch { failure = error.localizedDescription; return }
        }
    }

    func becameInactive() {
        active = false
        gate.becameInactive()
    }

    func endVisit() {
        active = false
        gate.end()
        detail = nil
    }

    func protectedDataLost() {
        endVisit()
        Task { await thumbnails.clear() }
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
            try await services.system.scheduleRefresh()
            problems.set(.refresh, [Problems.Entry]())
        } catch {
            refreshUnavailable()
        }
    }

    func backgroundRefresh() async -> Bool {
        do {
            try await RefreshCycle.run(
                available: { !active && services.system.protectedDataAvailable },
                optedIn: { core.syncEnabled },
                reschedule: { await scheduleRefresh() },
                drain: {
                    if let opened = try await core.open() { problems.set(.history, opened) }
                    try Task.checkCancellation()
                    guard services.system.protectedDataAvailable else { return }
                    record(try await core.drain())
                },
                sync: {
                    guard !syncing, !configuring, schedule.stopped == nil, services.clock.now >= nextSync || !schedule.backingOff
                    else { return }
                    syncing = true
                    defer { syncing = false }
                    do { applied(try await core.sync()) }
                    catch is CancellationError { throw CancellationError() }
                    catch { failed(error) }
                })
            return waiting.failed.isEmpty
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
            // Nil: history was already open and nothing was checked again.
            if let opened = try await core.open() { problems.set(.history, opened) }
            ready = true
        } catch is HistoryKeyMissing where services.system.protectedDataAvailable {
            problems.set(.history, [Problems.Entry(code: "history_key_missing",
                message: "The key for this encrypted history is missing. Try opening it again before starting fresh.",
                actions: [.setHistoryAside])])
            return
        } catch where SyncSchedule.code(of: error) == .newerSchema {
            problems.set(.history, [Problems.Entry(code: CoreError.Code.newerSchema.rawValue,
                message: "A newer Draupnir wrote this history. Update the app to open it.")])
            return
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

    func setHistoryAside() async {
        guard !ready, active, services.system.protectedDataAvailable,
              problems.all.contains(where: { $0.actions.contains(.setHistoryAside) }) else { return }
        do {
            try await core.setHistoryAside()
            await refresh(userInitiated: true)
        } catch { failure = "Could not move history aside. " + Self.describe(error) }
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
                nextMaintenance = services.clock.now
            } else {
                nextMaintenance = services.clock.now.addingTimeInterval(3600)
                await load()
            }
        } catch where SyncSchedule.code(of: error) == .busy {
            // Another maintenance call is still running; it ends soon.
            nextMaintenance = services.clock.now.addingTimeInterval(SyncSchedule.busy)
        } catch {
            problems.set(.maintenance, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                 message: "Expiry and cleanup failed. " + Self.describe(error))])
            nextMaintenance = services.clock.now.addingTimeInterval(60)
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
        let core = core
        func fetch(_ cursor: Clip?, _ limit: Int) async throws -> [Clip] {
            try await core.page(query: search, board: filter, after: cursor, limit: limit)
        }
        do {
            if more {
                guard continuing else { return }
                var next = pager
                try await next.load(Core.pageSize, fetch: fetch)
                guard current() else { return }
                pager = next
            } else {
                var fresh = Pager()
                try await fresh.load(continuing ? max(Core.pageSize, pager.clips.count) : Core.pageSize, fetch: fetch)
                let boards = try await core.labels()
                guard current() else { return }
                pager = fresh
                labels = boards
                shown = (search, filter)
                if case .label(let name) = board, !boards.contains(name) { board = .all }
            }
            clips = pager.clips
            hasMore = pager.more
        } catch { failure = "History could not be read. " + Self.describe(error) }
    }

    func paste(_ providers: [NSItemProvider]) async {
        do {
            let outbox = try services.outbox()
            let result = await Input.enqueue(providers, outbox: outbox, source: .paste)
            if let refusal = result.refusal { failure = "Queued \(result.saved) of \(providers.count). \(refusal)" }
        } catch { failure = Outbox.describe(error) }
        await importShares()
        await load()
    }

    private func importShares() async {
        await imported { try await core.drain() }
    }

    /// Show what an import did. Shares that wait are listed in Settings,
    /// each with its own decision.
    private func imported(_ work: () async throws -> ImportReport) async {
        do { record(try await work()) }
        catch is CancellationError { return }
        catch {
            problems.set(.imports, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                   message: "Shares could not be imported. " + Self.describe(error),
                                                   actions: [.retryImports])])
        }
    }

    private func record(_ report: ImportReport) {
        waiting = report
        var entries: [Problems.Entry] = []
        let count = report.failed.count + report.held.count + report.interrupted.count
        if count > 0 {
            entries.append(Problems.Entry(code: "shares_waiting",
                                          message: count == 1 ? "1 share waits for a decision below."
                                              : "\(count) shares wait for a decision below."))
        }
        if let cleanup = report.cleanup {
            entries.append(Problems.Entry(code: CoreError.Code.storageUnavailable.rawValue,
                                          message: cleanup, actions: [.retryImports]))
        }
        problems.set(.imports, entries)
        var parts: [String] = []
        if report.saved > 0 { parts.append("Saved \(report.saved) to history") }
        if report.kept > 0 { parts.append("Kept \(report.kept) on this device only, as private clips") }
        if !parts.isEmpty {
            message = parts.joined(separator: ". ")
            scheduleSync(in: 2)
        }
    }

    func retryImports() async {
        await importShares()
        await load()
    }

    /// Try these failed or interrupted shares again.
    func retry(_ ids: Set<String>) async {
        await imported { try await core.retry(ids) }
        await load()
    }

    /// Keep shares held after a pairing change as private clips.
    func keepAsPrivate(_ ids: Set<String>) async {
        await imported { try await core.keepAsPrivate(ids) }
        await load()
    }

    /// Discard exactly the shares someone confirmed.
    func discard(_ ids: Set<String>) async {
        do {
            try await core.discard(ids)
            message = ids.count == 1 ? "Discarded 1 share" : "Discarded \(ids.count) shares"
        } catch { failure = Self.describe(error) }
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

    private func valid(_ visit: UUID) -> Bool {
        !Task.isCancelled && gate.current == visit && services.system.protectedDataAvailable
    }

    private func authorize(_ visit: UUID) async -> Bool {
        do throws(AuthenticationFailure) {
            return try await gate.authorize(visit) && valid(visit)
        } catch {
            guard valid(visit) else { return false }
            switch error {
            case .cancelled: break
            case .passcodeNotSet: failure = "Set a device passcode to show possible secrets."
            case .failed: failure = "Device authentication failed."
            }
            return false
        }
    }

    private func content(_ row: Clip, mode: String, visit: UUID) async throws -> Clip? {
        guard valid(visit) else { return nil }
        if row.isPrivate, !(await authorize(visit)) { return nil }
        let item = try await core.item(row, mode: mode)
        guard valid(visit) else { return nil }
        if item.isPrivate && !row.isPrivate, !(await authorize(visit)) { return nil }
        return item
    }

    /// Do not offer release until the complete content can be inspected.
    func inspect(_ clip: Clip) async {
        guard let visit = gate.current, detail == nil else { return }
        do {
            guard let item = try await content(clip, mode: "original", visit: visit) else { return }
            let image: CGImage?
            var markup: String?
            if item.isImage, let data = item.data {
                image = try await Task.detached { try ImageCapture.display(data) }.value
            } else {
                image = nil
                if let data = item.data {
                    guard let text = String(data: data, encoding: .utf8) else {
                        throw Problem("This attachment cannot be reviewed as text. It has not been released.")
                    }
                    markup = text
                }
            }
            guard valid(visit), detail == nil else { return }
            detail = Detail(item: item, image: image, markup: markup, visit: visit)
        } catch { failure = Self.describe(error) }
    }

    func closeDetail() { detail = nil }

    func declassify(_ opened: Detail) async {
        guard opened.item.isPrivate, detail?.id == opened.id, valid(opened.visit) else { return }
        detail = nil
        do {
            try await core.declassify(opened.item.id)
            message = "Moved to ordinary history. Eligible items can sync with their account."
            scheduleSync(in: 2)
            await load()
        } catch { failure = Self.describe(error) }
    }

    func copy(_ clip: Clip, mode: String = "original") async {
        guard !copying, let visit = gate.current else { return }
        copying = true
        defer { copying = false }
        do {
            guard let item = try await content(clip, mode: mode, visit: visit) else { return }
            let isPrivate = clip.isPrivate || item.isPrivate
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
            guard valid(visit) else { return }
            services.pasteboard.publish(representations, expires: isPrivate ? services.clock.now.addingTimeInterval(60) : nil)
            message = isPrivate ? "Copied on this device for one minute" : "Copied on this device"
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
        nextSync = min(nextSync, services.clock.now.addingTimeInterval(seconds))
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
            : "Synced at \(services.clock.now.formatted(date: .omitted, time: .shortened))"
        nextSync = services.clock.now.addingTimeInterval(wait)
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
            nextSync = services.clock.now.addingTimeInterval(wait)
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
