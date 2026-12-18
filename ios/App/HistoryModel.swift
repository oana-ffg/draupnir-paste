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
    /// A visit is complete only once its first page has been published.
    /// Once the store and sync state are ready, retries need only the page.
    enum Phase { case closed, opening, openFailed, loading, loadFailed, visible }
    @Published private(set) var phase: Phase = .closed
    var ready: Bool {
        switch phase {
        case .closed, .opening, .openFailed: false
        case .loading, .loadFailed, .visible: true
        }
    }
    var listVisible: Bool { phase == .visible }
    @Published private(set) var unlockRevision = 0
    @Published private(set) var hasMore = false
    @Published private(set) var sync = SyncCoordinator.Status()
    @Published private(set) var syncing = false
    @Published private(set) var configuring = false
    @Published private(set) var loadingDevices = false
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
    private let coordinator: SyncCoordinator
    private var maintaining = false
    private var deletionRevision = 0
    private var nextMaintenance = Date.distantPast
    private var active = false
    private var copying = false
    private var inspecting = false
    private let gate: PrivacyGate

    init(services: Services) {
        self.services = services
        gate = PrivacyGate(authenticator: services.authenticator)
        core = Core(bridge: services.bridge, preferences: services.preferences,
                    outbox: services.outbox,
                    history: services.history, recognize: services.recognize)
        coordinator = SyncCoordinator(core: core, services: services)
        thumbnails = Thumbnails(bridge: services.bridge)
    }

    func activate() async {
        guard services.system.protectedDataAvailable else { endVisit(); return }
        active = true
        gate.becameActive()
        if !ready { await refresh(userInitiated: true) }
        else if !listVisible { await load() }
    }

    func run() async {
        await activate()
        while active && !Task.isCancelled {
            await tick()
            do { try await Task.sleep(for: .seconds(1)) }
            catch is CancellationError { return }
            catch { failure = error.localizedDescription; return }
        }
    }

    func tick() async {
        guard active && ready else { return }
        if services.clock.now >= nextMaintenance { await maintain() }
        if active, !syncing, !configuring, await coordinator.due() { _ = await synchronize(.automatic) }
    }

    func becameInactive() {
        active = false
        gate.becameInactive()
    }

    func endVisit() {
        active = false
        gate.end()
        detail = nil
        // Discard both the displayed page and the pager's copy. Invalidate
        // a read suspended over lock, even if its query hasn't changed.
        generation += 1
        phase = .closed
        clips = []
        labels = []
        pager = Pager()
        shown = nil
        hasMore = false
        Task { await thumbnails.clear() }
    }

    func protectedDataLost() { endVisit() }

    /// The scene can already be active when data protection lifts. Restart
    /// its foreground task only if activation hasn't succeeded in the meantime.
    func protectedDataBecameAvailable() {
        guard !active, services.system.protectedDataAvailable else { return }
        unlockRevision += 1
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
        var syncFailed = false
        do {
            if !active && services.system.protectedDataAvailable {
                guard await openHistory(background: true) else { return false }
                show(await coordinator.load())
            }
            try await RefreshCycle.run(
                available: { !active && services.system.protectedDataAvailable },
                optedIn: { sync.enabled },
                reschedule: { await scheduleRefresh() },
                drain: {
                    await record(try await core.drain())
                    if !Task.isCancelled, !active, services.system.protectedDataAvailable,
                       services.clock.now >= nextMaintenance { await maintain() }
                },
                sync: {
                    syncFailed = await synchronize(.background) == .failed
                })
            return !Task.isCancelled && !syncFailed && waiting.failed.isEmpty && waiting.cleanup == nil
        } catch is CancellationError { return false }
        catch {
            reportImportFailure(error)
            return false
        }
    }

    private func openHistory(background: Bool) async -> Bool {
        do {
            // Nil: history was already open and nothing was checked again.
            if let opened = try await core.open() { problems.set(.history, opened) }
        } catch is HistoryKeyMissing where services.system.protectedDataAvailable {
            problems.set(.history, [Problems.Entry(code: "history_key_missing",
                message: "The key for this encrypted history is missing. Try opening it again before starting fresh.",
                actions: [.setHistoryAside])])
            return false
        } catch where SyncSchedule.code(of: error) == .newerSchema {
            problems.set(.history, [Problems.Entry(code: CoreError.Code.newerSchema.rawValue,
                message: "A newer Draupnir wrote this history. Update the app to open it.")])
            return false
        } catch {
            problems.set(.history, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                   message: "History could not be opened. " + readable(error))])
            // Sync consent isn't known before open. A share may also
            // need another chance even when sync is off.
            if background { await scheduleRefresh() }
            return false
        }
        return true
    }

    /// Open history, import shares, reload and sync. When the user asks
    /// (pull to refresh, returning to Draupnir), reset transient backoff only.
    func refresh(userInitiated: Bool = false) async {
        guard let visit = gate.current else { return }
        // An interrupted manual retry can outlive reactivation. Only the
        // latest opening attempt may start import or publish a first page.
        let opening = !ready
        if opening {
            generation += 1
            phase = .opening
        }
        let attempt = generation
        func current() -> Bool { valid(visit) && (!opening || attempt == generation) }
        defer {
            if attempt == generation && phase == .opening { phase = .openFailed }
        }
        guard await openHistory(background: false), current() else { return }
        let status = await coordinator.load()
        guard current() else { return }
        show(status)
        await importShares()
        guard current() else { return }
        await loadPage(visit)
        // The page request owns a new generation. The visit still has
        // to be current before resetting backoff or publishing the result.
        guard valid(visit) else { return }
        if userInitiated { await coordinator.resume() }
        let refreshed = await coordinator.current()
        guard valid(visit) else { return }
        show(refreshed)
    }

    func setHistoryAside() async {
        guard !ready, active, services.system.protectedDataAvailable,
              problems.all.contains(where: { $0.actions.contains(.setHistoryAside) }) else { return }
        do {
            try await core.setHistoryAside()
            await refresh(userInitiated: true)
        } catch { failure = "Could not move history aside. " + readable(error) }
    }

    private func maintain() async {
        // An unreadable pairing is not consent to expire synced items
        // under the local-only policy. Retry once the binding is known.
        guard sync.loaded, !maintaining, sync.unreadable == nil, sync.pending == nil, !configuring else { return }
        maintaining = true
        defer { maintaining = false }
        do {
            while !Task.isCancelled && services.system.protectedDataAvailable {
                let revision = deletionRevision
                let reply = try await core.maintain(syncEnabled: sync.enabled)
                // Maintenance reports the current removal queue. A newer
                // deletion may have completed while this batch was running.
                if revision == deletionRevision { problems.set(.deletion, [Problems.Entry]()) }
                problems.set(.maintenance, reply.problems)
                if reply.more { continue }
                nextMaintenance = services.clock.now.addingTimeInterval(3600)
                if active { await load() }
                return
            }
        } catch where SyncSchedule.code(of: error) == .busy {
            // Another maintenance call is still running; it ends soon.
            nextMaintenance = services.clock.now.addingTimeInterval(SyncSchedule.busy)
        } catch {
            problems.set(.maintenance, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                 message: "Expiry and cleanup failed. " + readable(error))])
            nextMaintenance = services.clock.now.addingTimeInterval(60)
        }
    }

    // MARK: History

    /// Reload keeps as many clips as are shown, so earlier "Load more" pages
    /// survive syncs and edits. `more` appends the next keyset page.
    func load(more: Bool = false) async {
        guard ready, let visit = gate.current, valid(visit) else { return }
        await loadPage(visit, more: more)
    }

    private func loadPage(_ visit: UUID, more: Bool = false) async {
        generation += 1
        let request = generation
        // Only the latest request owns the first page. A cancelled or
        // superseded read must leave either a replacement or a retry.
        defer {
            if request == generation && phase == .loading { phase = .loadFailed }
        }
        if !listVisible { phase = .loading }
        guard valid(visit) else { return }
        let search = query
        let filter = board
        let continuing = shown?.query == search && shown?.board == filter
        func current() -> Bool { valid(visit) && request == generation && query == search && board == filter }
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
            phase = .visible
        } catch {
            if current() { failure = "History could not be read. " + readable(error) }
        }
    }

    func paste(_ providers: [NSItemProvider]) async {
        do {
            let outbox = try await core.openOutbox()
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
        do { await record(try await work()) }
        catch is CancellationError { return }
        catch { reportImportFailure(error) }
    }

    private func reportImportFailure(_ error: Error) {
        if let missing = error as? OutboxKeyMissing {
            waiting = ImportReport()
            problems.set(.imports, [Problems.Entry(code: "outbox_key_missing",
                message: "The key for the encrypted sharing queue is missing. Retry before discarding unreadable shares.",
                actions: [.retryImports, .resetSharing(missing)])])
        } else {
            problems.set(.imports, [Problems.Entry(code: SyncSchedule.code(of: error).rawValue,
                                                   message: "Shares could not be imported. " + readable(error),
                                                   actions: [.retryImports])])
        }
    }

    private func record(_ report: ImportReport) async {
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
            await coordinator.changed()
        }
    }

    func resetSharing(_ confirmed: OutboxKeyMissing) async {
        guard active && services.system.protectedDataAvailable else { return }
        do { try await core.resetSharing(confirmed) }
        catch { failure = "Could not reset sharing. " + readable(error) }
        await retryImports()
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
        } catch { failure = readable(error) }
        await importShares()
    }

    func edit(_ item: Clip, pinned: Bool, label: String) async {
        do {
            try await core.edit(item.id, pinned: pinned, label: label)
            await coordinator.changed()
            await load()
        } catch { failure = readable(error) }
    }

    func delete(_ item: Clip) async {
        do {
            let remaining = try await core.delete(item.id)
            deletionRevision += 1
            problems.set(.deletion, remaining)
            await coordinator.changed()
        } catch let error as CoreError where error.code == .notFound {
            // A peer or expiry already removed this row. Reload without
            // clearing any cleanup problems from a previous deletion.
            await load()
            return
        } catch { failure = readable(error); return }
        await load()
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
        guard let visit = gate.current, detail == nil, !inspecting else { return }
        inspecting = true
        defer { inspecting = false }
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
        } catch { failure = readable(error) }
    }

    func closeDetail() { detail = nil }

    func declassify(_ opened: Detail) async {
        guard opened.item.isPrivate, detail?.id == opened.id, valid(opened.visit) else { return }
        detail = nil
        do {
            try await core.declassify(opened.item.id)
            message = "Moved to ordinary history. Eligible items can sync with their account."
            await coordinator.changed()
            await load()
        } catch { failure = readable(error) }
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
        } catch { failure = readable(error) }
    }

    // MARK: Sync

    enum Change {
        case join(Pairing), enable, disable, revoke(Device), forget
    }

    var account: Account? { sync.account }

    /// Where the list shows that older synced clips are still arriving: the
    /// index in `clips` of the clip the row precedes, `clips.count` after the
    /// last one, or nil for no row. Private clips never sync.
    var loadingRow: Int? {
        guard sync.enabled, board != .private, let loading = sync.loading else { return nil }
        return loading.row(in: clips, more: hasMore)
    }

    private func syncTime(_ date: Date) -> String {
        let today = Calendar.current.isDate(date, inSameDayAs: services.clock.now)
        return date.formatted(date: today ? .omitted : .abbreviated, time: .shortened)
    }

    /// What the history screen says about sync.
    var syncState: String {
        if sync.pending != nil { return "Pairing change not finished" }
        guard sync.account != nil, sync.enabled else { return "Local history" }
        let now = services.clock.now
        if sync.stop != nil { return "Sync stopped" }
        if syncing { return "Syncing…" }
        if let wait = sync.notBefore, wait > now { return "The relay asked to wait until \(syncTime(wait))" }
        if sync.failure != nil, let retry = sync.retryAt { return "Sync failed. Retrying at \(syncTime(retry))" }
        if sync.more { return "Receiving more history…" }
        if let last = sync.lastSynced { return "Synced at \(syncTime(last))" }
        return "Waiting to sync"
    }

    func configure(_ change: Change) async {
        guard ready, !configuring else { return }
        configuring = true
        defer { configuring = false }
        do {
            switch change {
            case .join(let code):
                try await coordinator.join(code)
                message = "Paired. Sync is on."
            case .enable: await coordinator.setEnabled(true)
            case .disable: await coordinator.setEnabled(false)
            case .revoke(let device):
                try await coordinator.revoke(device)
                message = device.current ? "This device was revoked and its pairing forgotten" : "Device revoked"
            case .forget:
                try await coordinator.forget(expected: sync.access)
                message = "Pairing forgotten on this device"
            }
        } catch { failure = SyncSchedule.message(for: error) }
        show(await coordinator.current())
    }

    /// List the paired devices: automatically while sync is on, or when the
    /// person asks (`explicit`), also while sync is off.
    func loadDevices(explicit: Bool = false) async {
        guard ready, !loadingDevices, !configuring else { return }
        loadingDevices = true
        defer { loadingDevices = false }
        show(await coordinator.refreshDevices(explicit: explicit))
    }

    /// Sync now: at once, also after a stop, but never before the relay allows.
    func syncNow() async {
        guard active && !configuring else { return }
        let outcome = await synchronize(.user)
        if outcome == .skipped, let wait = sync.notBefore, wait > services.clock.now {
            message = "The relay asked Draupnir to wait. Sync continues at "
                + syncTime(wait) + "."
        }
    }

    /// The person saw the notice of an interrupted pairing change.
    func acknowledge() async {
        await coordinator.acknowledge()
        show(await coordinator.current())
    }

    private func synchronize(_ trigger: SyncCoordinator.Trigger) async -> SyncCoordinator.Outcome {
        guard !syncing else { return .skipped }
        syncing = true
        defer { syncing = false }
        let outcome = await coordinator.sync(trigger)
        show(await coordinator.current())
        if outcome == .succeeded && active { await load() }
        return outcome
    }

    /// Publish a sync status, and list what needs attention. The report of
    /// the last successful sync and the last failure are kept apart, so a
    /// failed call does not hide what the relay reported.
    private func show(_ status: SyncCoordinator.Status) {
        sync = status
        var pairing: [Problems.Entry] = []
        let forget: [Problems.Action] = status.canForget ? [.forgetPairing] : []
        if let unreadable = status.unreadable {
            pairing.append(Problems.Entry(code: "pairing_unreadable", message: unreadable, actions: forget))
        }
        if status.pending != nil {
            pairing.append(Problems.Entry(code: "pairing_unfinished",
                                          message: status.pendingFailure ?? "A pairing change has not finished.",
                                          actions: forget))
        }
        if let notice = status.notice {
            pairing.append(Problems.Entry(code: "pairing_interrupted", message: notice, actions: [.acknowledge]))
        }
        problems.set(.pairing, pairing)
        problems.set(.sync, status.health)
        var failures: [Problems.Entry] = []
        let retry: [Problems.Action] = status.enabled ? [.syncNow] : []
        if let stop = status.stop {
            let recoverable: [CoreError.Code] = [.unauthorized, .accountMismatch, .accountKeyMismatch]
            let actions = recoverable.contains(CoreError.Code(rawValue: stop.code) ?? .error)
                ? retry + forget : retry
            failures.append(Problems.Entry(code: stop.code, message: stop.message, actions: actions))
        }
        if let failure = status.failure {
            failures.append(Problems.Entry(code: failure.code, message: failure.message, actions: retry))
        }
        problems.set(.syncFailure, failures)
    }
}
