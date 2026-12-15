import Combine
import Foundation

extension Tests {
    @MainActor
    static func privacy(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let (phone, calls) = (rig.phone, rig.calls)
        let model = rig.model()
        let row = try ModelRig.clip()
        let ordinary = try ModelRig.clip(hidden: false)
        let full = String(repeating: "A long note\n", count: 60) + "last line"
        func next(_ id: String = "clip", hidden: Bool = true) throws {
            try calls.reply("get", ["item": ModelRig.row(id: id, text: full, hidden: hidden)])
        }
        await model.activate()
        model.query = "guess"
        model.board = .private
        expect(model.query.isEmpty)
        model.board = .label("private")
        model.query = "still searchable"
        await model.load()
        expect(!model.query.isEmpty)

        // Late authentication must neither reveal nor unlock the next visit.
        phone.suspendPrompt = true
        let late = Task { await model.inspect(row) }
        while phone.answer == nil { await Task.yield() }
        model.endVisit()
        expect(phone.invalidations == 1)
        await model.activate()
        phone.answer?.resume(returning: true)
        await late.value
        expect(model.detail == nil && !calls.operations.contains("get"))

        // Face ID itself can make a scene inactive. Wait for active before
        // releasing content, without prompting twice.
        try next()
        let copy = Task { await model.copy(ordinary) }
        while phone.answer == nil { await Task.yield() }
        model.becameInactive()
        phone.answer?.resume(returning: true)
        while phone.answer != nil { await Task.yield() }
        expect(phone.publications.isEmpty)
        await model.activate()
        await copy.value
        expect(phone.prompts == 2 && phone.publications.count == 1)
        expect(phone.publications[0].text == full && phone.publications[0].expires == rig.clock.now.addingTimeInterval(60))
        phone.suspendPrompt = false
        try next(hidden: false)
        await model.copy(row)
        expect(phone.prompts == 2 && phone.publications.last?.expires != nil)
        try next("another")
        await model.copy(row)
        expect(phone.publications.count == 2)

        try next()
        await model.inspect(row)
        guard let detail = model.detail else { fatalError("Missing authenticated detail") }
        expect(detail.item.text == full)
        model.closeDetail()
        await model.declassify(detail)
        expect(!calls.operations.contains("declassify"))
        try next()
        await model.inspect(row)
        guard let previous = model.detail else { fatalError("Missing second detail") }
        model.protectedDataLost()
        expect(model.detail == nil)
        await model.activate()
        await model.declassify(previous)
        expect(!calls.operations.contains("declassify"))
        try next()
        await model.inspect(row)
        guard let current = model.detail else { fatalError("Missing current detail") }
        await model.declassify(current)
        expect(model.detail == nil && calls.operations.filter { $0 == "declassify" }.count == 1)

        // The entire fetch must belong to this visit, even for an ordinary row.
        let barrier = calls.hold("get")
        try next(hidden: false)
        let stale = Task { await model.copy(ordinary) }
        await barrier.entered()
        model.endVisit()
        barrier.release()
        await stale.value
        await model.activate()
        expect(phone.publications.count == 2)
        phone.suspendPrompt = true
        let interrupted = Task { await model.copy(row) }
        while phone.answer == nil { await Task.yield() }
        model.protectedDataLost()
        phone.answer?.resume(returning: true)
        await interrupted.value
        await model.activate()
        let cancelled = Task { await model.inspect(row) }
        while phone.answer == nil { await Task.yield() }
        phone.answer?.resume(returning: false)
        await cancelled.value
        expect(model.detail == nil)
        phone.protectedDataAvailable = false
        await model.copy(row)
        expect(phone.publications.count == 2)
    }
}

extension Tests {
    @MainActor
    static func clearHistoryOnLock(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        let ordinary = ModelRig.row(text: "Ordinary before reclassification", hidden: false)
        try rig.calls.reply("list", ["items": [ordinary]])
        await model.activate()
        expect(model.clips.count == 1)
        model.endVisit()
        expect(!model.listVisible && model.clips.isEmpty && model.labels.isEmpty && !model.hasMore)
        expect(await model.backgroundRefresh())
        await model.load()
        expect(model.clips.isEmpty)
        let held = rig.calls.hold("list")
        try rig.calls.reply("list", ["items": [ModelRig.row()]])
        let visit = Task { await model.activate() }
        await held.entered()
        expect(model.clips.isEmpty)
        held.release()
        await visit.value
        expect(model.listVisible && model.clips.first?.isPrivate == true)
        let pending = rig.calls.hold("list")
        try rig.calls.reply("list", ["items": [ordinary]])
        let load = Task { await model.load() }
        await pending.entered()
        model.protectedDataLost()
        pending.release()
        await load.value
        expect(model.clips.isEmpty && model.labels.isEmpty)
    }
}

extension Tests {
    @MainActor
    static func scannerDelivery(_ root: URL) async throws {
        var delivered = 0
        let results = AsyncStream<Result<String, Problem>>.makeStream()
        let scanner = ScannerSession {
            delivered += 1
            results.continuation.yield($0)
        }
        scanner.start { throw Problem("Camera busy") }
        expect(delivered == 0, "Scanner changed the sheet during the view update")
        scanner.start { fatalError("Started twice") }
        var events = results.stream.makeAsyncIterator()
        guard case .failure = await events.next() else { fatalError("Expected scanner failure") }
        scanner.finish(.success("late"))
        let dismissed = ScannerSession { _ in fatalError("Delivered after dismissal") }
        dismissed.start { throw Problem("Camera busy") }
        dismissed.cancel()
        let next = ScannerSession { results.continuation.yield($0) }
        next.finish(.success("next"))
        guard case .success("next") = await events.next() else { fatalError("Duplicate scanner reply") }
        expect(delivered == 1)
    }
}

extension Tests {
    @MainActor
    static func unlockWhileActive(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        rig.phone.protectedDataAvailable = false
        await model.run()
        expect(!model.ready && rig.calls.operations.isEmpty)
        let initial = model.unlockRevision
        model.protectedDataBecameAvailable()
        expect(model.unlockRevision == initial)
        rig.phone.protectedDataAvailable = true
        model.protectedDataBecameAvailable()
        // The active view runs its task again only if the task ID changed.
        if model.unlockRevision != initial { await model.activate() }
        expect(model.ready && model.listVisible, "Active scene did not resume after protected data became available")
        let resumed = model.unlockRevision
        model.protectedDataBecameAvailable()
        expect(model.unlockRevision == resumed)
        model.protectedDataLost()
        model.protectedDataBecameAvailable()
        expect(model.unlockRevision != resumed && !model.listVisible)
    }
}

extension Tests {
    @MainActor
    static func supersededFirstLoad(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        let boards = rig.calls.hold("boards")
        let startup = Task { await model.activate() }
        await boards.entered()
        let list = rig.calls.hold("list")
        model.query = "filter"
        let search = Task {
            // Start the replacement read on this main-actor turn, before
            // the suspended startup can publish its results.
            boards.release()
            await model.load()
        }
        await list.entered()
        await startup.value
        expect(!model.listVisible && model.clips.isEmpty)
        model.becameInactive()
        list.release()
        await search.value
        await model.activate()
        expect(model.listVisible, "Superseded startup did not resume")
        let calls = rig.calls.operations
        model.becameInactive()
        await model.activate()
        expect(rig.calls.operations == calls, "A completed visit restarted on a transient interruption")
    }
}

extension Tests {
    @MainActor
    static func dismissedFirstLoad(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        rig.calls.fail("list", .storageUnavailable)
        await model.activate()
        expect(model.failure != nil)
        model.failure = nil // Dismissed in History or Settings
        expect(model.phase == .loadFailed, "Dismissing the banner hid Retry history")
        let retry = rig.calls.hold("list")
        let task = Task { await model.load() }
        await retry.entered()
        expect(model.phase == .loading)
        retry.release()
        await task.value
        expect(model.listVisible)
        rig.calls.fail("boards", .storageUnavailable)
        await model.load()
        expect(model.listVisible && model.failure != nil, "A later failure must keep the previous page")
    }
}

extension Tests {
    @MainActor
    static func cancelAtFirstPage(_ root: URL) async throws {
        for lock in [false, true] {
            let rig = try ModelRig(root)
            let model = rig.model()
            let startup = Task { await model.activate() }
            // Cancellation and the system protection flag can change without
            // another MainActor turn. Inject each at the first .loading.
            let observation = model.$phase.first(where: { $0 == .loading }).sink { _ in
                if lock { rig.phone.protectedDataAvailable = false }
                else { startup.cancel() }
            }
            await startup.value
            observation.cancel()
            expect(model.phase == .loadFailed, "Startup left a loading phase with no owner")
            expect(!model.listVisible && model.clips.isEmpty && !rig.calls.operations.contains("list"))
            rig.phone.protectedDataAvailable = true
            await model.activate()
            expect(model.listVisible && rig.calls.operations.filter { $0 == "open" }.count == 1)
        }
    }
}
