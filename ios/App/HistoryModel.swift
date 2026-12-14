import SwiftUI
import UniformTypeIdentifiers

@MainActor
final class HistoryModel: ObservableObject {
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
    @Published private(set) var syncWarning: String?
    @Published private(set) var retentionWarning: String?
    @Published private(set) var imports = ImportReport()
    @Published var message: String?
    @Published var failure: String?

    private let core = Core()
    private var generation = 0
    private var nextSync = Date.distantFuture
    private var nextMaintenance = Date.distantPast
    private var retry = 30
    private var active = false
    private var copying = false

    func run() async {
        active = true
        await refresh()
        while !Task.isCancelled {
            if ready && Date.now >= nextMaintenance {
                do {
                    retentionWarning = try await core.maintain()
                    nextMaintenance = .now.addingTimeInterval(3600)
                    await load()
                } catch {
                    failure = error.localizedDescription
                    nextMaintenance = .now.addingTimeInterval(60)
                }
            }
            if Date.now >= nextSync { await sync() }
            do { try await Task.sleep(for: .seconds(1)) }
            catch is CancellationError { return }
            catch { failure = error.localizedDescription; return }
        }
    }

    func pause() { active = false }

    func scheduleIfEnabled() async {
        if Core.syncEnabled { await scheduleRefresh() }
    }

    private func scheduleRefresh() async {
        do { try await RefreshRequest.submit(after: 15 * 60) }
        catch { failure = "Background refresh unavailable. Open Draupnir to import and sync." }
    }

    func backgroundRefresh() async -> Bool {
        do {
            try await RefreshCycle.run(
                available: { !active && UIApplication.shared.isProtectedDataAvailable },
                optedIn: { Core.syncEnabled },
                reschedule: { await scheduleRefresh() },
                drain: {
                    try await core.open()
                    try Task.checkCancellation()
                    guard UIApplication.shared.isProtectedDataAvailable else { return }
                    imports = try await core.drain()
                },
                sync: {
                    guard !syncing, !configuring, Date.now >= nextSync || retry == 30 else { return }
                    syncing = true
                    defer { syncing = false }
                    let result = try await core.sync()
                    try Task.checkCancellation()
                    syncWarning = result.warning
                    if active { await load() }
                })
            return imports.failed.isEmpty
        } catch is CancellationError { return false }
        catch {
            failure = "Background import or sync failed. Open Draupnir to retry."
            return false
        }
    }

    func refresh() async {
        do {
            try await core.open()
            ready = true
        } catch {
            failure = error.localizedDescription
            return
        }
        do { account = try await core.account() }
        catch {
            account = nil
            failure = error.localizedDescription
        }
        await importShares()
        await load()
        scheduleSync(in: 0)
    }

    func load(more: Bool = false) async {
        guard ready else { return }
        generation += 1
        let request = generation
        let search = query
        let filter = board
        do {
            let (page, boards) = try await core.list(query: search, board: filter, offset: more ? clips.count : 0)
            guard request == generation, query == search, filter == board else { return }
            labels = boards
            clips = more ? clips + page : page
            hasMore = page.count == 50
            if !["all", "pinned", "staged"].contains(board) && !boards.contains(board) { board = "all" }
        } catch { failure = error.localizedDescription }
    }

    func paste(_ providers: [NSItemProvider]) async {
        do {
            let outbox = try Storage.outbox(initialize: true)
            guard (1...10).contains(providers.count) else { throw Problem("Paste up to ten items at once.") }
            for provider in providers {
                try await Input.enqueue(provider, outbox: outbox, source: .paste)
            }
        } catch { failure = error.localizedDescription }
        await importShares()
        await load()
    }

    private func importShares() async {
        do {
            imports = try await core.drain()
            if imports.saved > 0 {
                message = "Saved \(imports.saved) to history"
                scheduleSync(in: 2)
            }
        } catch is CancellationError { return }
        catch { failure = error.localizedDescription }
    }

    func discard(_ selected: [URL]) async {
        do {
            try Storage.outbox(initialize: false).discard(selected)
            message = "Discarded encrypted shares"
        } catch { failure = error.localizedDescription }
        await importShares()
    }

    func edit(_ item: Clip, pinned: Bool, label: String) async {
        do {
            try await core.edit(item.id, pinned: pinned, label: label)
            scheduleSync(in: 2)
            await load()
        } catch { failure = error.localizedDescription }
    }

    func delete(_ item: Clip) async {
        do {
            try await core.delete(item.id)
            scheduleSync(in: 2)
            await load()
        } catch { failure = error.localizedDescription }
    }

    func thumbnail(_ id: String) async throws -> CGImage {
        try await core.thumbnail(id)
    }

    func copy(_ clip: Clip, mode: String = "original") async {
        guard !copying else { return }
        copying = true
        defer { copying = false }
        do {
            let item = try await core.item(clip.id, mode: mode)
            guard active else { throw Problem("Return to Draupnir to copy this item.") }
            var representations: [String: Any] = [:]
            if !item.text.isEmpty { representations[UTType.utf8PlainText.identifier] = item.text }
            if item.kind == "url", let url = URL(string: item.text), !url.isFileURL {
                representations[UTType.url.identifier] = url
            }
            let types: [String: UTType] = ["png": .png, "webp": .webP, "html": .html, "rtf": .rtf]
            if let data = item.data, let type = types[item.kind] {
                representations[type.identifier] = data
            }
            guard !representations.isEmpty else { throw Problem("No content in this format.") }
            UIPasteboard.general.setItems([representations], options: [.localOnly: true])
            message = "Copied on this device"
        } catch { failure = error.localizedDescription }
    }

    enum Change {
        case join(Pairing), enable, disable, revoke
    }

    func configure(_ change: Change) async {
        guard !configuring else { return }
        configuring = true
        defer { configuring = false }
        nextSync = .distantFuture
        do {
            switch change {
            case .join(let pairing): try await core.join(pairing)
            case .enable: await core.setEnabled(true)
            case .disable: await core.setEnabled(false)
            case .revoke: try await core.revoke()
            }
            syncState = ""
            syncWarning = nil
            retry = 30
        } catch { failure = error.localizedDescription }
        do {
            account = try await core.account()
            scheduleSync(in: 0)
        } catch {
            account = nil
            failure = error.localizedDescription
        }
    }

    private func scheduleSync(in seconds: TimeInterval) {
        guard account?.enabled == true, retry == 30 else { return }
        nextSync = min(nextSync, .now.addingTimeInterval(seconds))
    }

    func sync() async {
        guard account?.enabled == true, !syncing, !configuring, active else { return }
        syncing = true
        defer { syncing = false }
        nextSync = .distantFuture
        do {
            let result = try await core.sync()
            guard account?.enabled == true, !configuring else { return }
            syncWarning = result.warning
            syncState = result.more ? "Receiving more history…" : "Synced at \(Date.now.formatted(date: .omitted, time: .shortened))"
            retry = 30
            scheduleSync(in: result.more ? 2 : 60)
            await load()
        } catch {
            guard account?.enabled == true, !configuring else { return }
            syncState = "\(error.localizedDescription) Retrying in \(retry) seconds."
            nextSync = .now.addingTimeInterval(TimeInterval(retry))
            retry = min(900, retry * 2)
        }
    }
}
