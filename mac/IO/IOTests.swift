#if DRAUPNIR_IO_TESTS
import AppKit
import Carbon
import zlib

/// Pasteboard, paste, image and IPC tests. They use uniquely named pasteboards
/// and helper processes started from this binary only; never the general
/// pasteboard, real apps or the app's data.
@main
struct IOTests {
    private struct Check: Error, CustomStringConvertible {
        let line: Int
        var description: String { "check failed at IOTests.swift:\(line)" }
    }
    private struct Failure: Error, CustomStringConvertible {
        let description: String
        init(_ description: String) { self.description = description }
    }
    private static func check(_ condition: Bool, line: Int = #line) throws {
        if !condition { throw Check(line: line) }
    }
    private static func expect(_ code: Paste.Abort.Code, line: Int = #line, _ work: () throws -> Any) throws {
        do {
            _ = try work()
            throw Check(line: line)
        } catch let abort as Paste.Abort {
            try check(abort.code == code, line: line)
        }
    }

    // MARK: Fixtures

    private static func board() -> NSPasteboard {
        let board = NSPasteboard.withUniqueName()
        boards.append(board)
        return board
    }
    private static var boards: [NSPasteboard] = []

    private typealias Item = [(String, Data)]
    private static func write(_ board: NSPasteboard, _ items: [Item]) throws {
        let count = board.prepareForNewContents(with: [])
        let objects = items.map { flavors -> NSPasteboardItem in
            let item = NSPasteboardItem()
            for (type, data) in flavors { item.setData(data, forType: .init(type)) }
            return item
        }
        try check(board.writeObjects(objects) && board.changeCount == count)
    }
    private static func text(_ value: String) -> Data { Data(value.utf8) }
    private static let chromium: Item = [
        ("public.utf8-plain-text", text("chromium text")), ("public.html", text("<b>chromium text</b>")),
        ("org.chromium.source-url", text("https://example.org/")),
        ("org.chromium.internal.source-rfh-token", Data([1, 2, 3, 4]))
    ]

    /// An app's lazy provider: supplies its data, or never does (the app quit).
    private final class Provider: NSObject, NSPasteboardItemDataProvider {
        let value: String?
        let delay: TimeInterval
        /// Answers only through the main thread, as AppKit serves other processes' requests.
        let needsMain: Bool
        private(set) var requests = 0
        var onRequest: (() -> Void)?
        private let lock = NSLock()
        private var done = false
        var finished: Bool { lock.withLock { done } }
        init(_ value: String?, delay: TimeInterval = 0, needsMain: Bool = false) {
            self.value = value
            self.delay = delay
            self.needsMain = needsMain
        }
        func pasteboard(_ pasteboard: NSPasteboard?, item: NSPasteboardItem, provideDataForType type: NSPasteboard.PasteboardType) {
            defer { lock.withLock { done = true } }
            requests += 1
            onRequest?()
            if needsMain && !Thread.isMainThread { DispatchQueue.main.sync {} }
            if delay > 0 { Thread.sleep(forTimeInterval: delay) }
            if let value { item.setString(value, forType: type) }
        }
    }

    /// Carbon protection on the text itself or on a concealed marker.
    private static func notSaved(_ board: NSPasteboard, concealed: Bool = true) throws {
        let before = board.changeCount
        var reference: Pasteboard?
        try check(PasteboardCreate(board.name.rawValue as CFString, &reference) == noErr)
        guard let reference, let item = PasteboardItemID(bitPattern: 1) else { throw Check(line: #line) }
        try check(PasteboardClear(reference) == noErr)
        try check(PasteboardPutItemFlavor(reference, item, "public.utf8-plain-text" as CFString, text("hunter2") as CFData,
                                          concealed ? [] : .notSaved) == noErr)
        if concealed {
            try check(PasteboardPutItemFlavor(reference, item, NSPasteboard.PasteboardType.transaction.rawValue as CFString,
                                              text("synthetic transaction") as CFData, []) == noErr)
            try check(PasteboardPutItemFlavor(reference, item, "org.nspasteboard.ConcealedType" as CFString, Data() as CFData,
                                              .notSaved) == noErr)
        }
        // Carbon can return before NSPasteboard reports the change.
        let until = Date.now + 5
        while board.changeCount == before, Date.now < until { usleep(500) }
        try check(board.changeCount != before)
    }
    private static func lazy(_ board: NSPasteboard, _ provider: Provider) throws {
        let item = NSPasteboardItem()
        try check(item.setDataProvider(provider, forTypes: [.string]))
        board.clearContents()
        try check(board.writeObjects([item]))
    }

    private final class Promise: NSObject, NSFilePromiseProviderDelegate {
        func filePromiseProvider(_ provider: NSFilePromiseProvider, fileNameForType fileType: String) -> String { "note.txt" }
        func filePromiseProvider(_ provider: NSFilePromiseProvider, writePromiseTo url: URL,
                                 completionHandler: @escaping (Error?) -> Void) {
            fatalError("A snapshot must never make the source write a promised file.")
        }
    }

    private static func contents(_ board: NSPasteboard) -> [[String: Data]] {
        (board.pasteboardItems ?? []).map { item in
            Dictionary(uniqueKeysWithValues: item.types.compactMap { type in item.data(forType: type).map { (type.rawValue, $0) } })
        }
    }

    /// The flavours a reader of the restored clipboard sees, minus the ones macOS translates.
    private static func restored(_ snapshot: ClipboardSnapshot) throws -> [[String: Data]] {
        guard case .success(let items) = snapshot.contents else { throw Check(line: #line) }
        let copy = board()
        try check(ClipboardSnapshot.write(items, to: copy, over: copy.changeCount) { _ in } == .written(copy.changeCount))
        return contents(copy)
    }

    // MARK: Snapshots

    private static func snapshotGeneration() throws {
        let board = board()
        let provider = Provider("first")
        provider.onRequest = { board.clearContents() }
        try lazy(board, provider)
        let generation = board.changeCount
        let result = try snapshot(board, access: .allowed)
        try check(board.changeCount != generation)
        try check(result.unrestorable == .changed && result.changeCount == board.changeCount)
    }

    private static func snapshotTests() throws {
        let board = board()
        // Real-world shapes that the old type allowlist refused: all restorable, verbatim.
        let fixtures: [[Item]] = [
            [chromium],
            [[("public.rtf", text("{\\rtf1 rich}")), ("com.apple.flat-rtfd", Data([0, 1, 2])),
              ("public.utf8-plain-text", text("rich"))]],
            [[("public.utf8-plain-text", text("from the phone")), ("com.apple.is-remote-clipboard", Data())]],
            [[("public.utf8-plain-text", text("first"))], [("public.utf8-plain-text", text("second"))]]
        ]
        for fixture in fixtures {
            try write(board, fixture)
            let snapshot = try snapshot(board, access: .allowed)
            try check(snapshot.unrestorable == nil && snapshot.changeCount == board.changeCount)
            let copy = try restored(snapshot)
            try check(copy.count == fixture.count)
            for (item, flavors) in zip(copy, fixture) {
                for (type, data) in flavors { try check(item[type] == data) }
            }
        }

        // Draupnir's own explicit copy is a real copy and can be put back.
        let copied = try Paste.copy(PasteContent(["kind": "text", "text": "explicit copy"]), concealed: false, to: board)
        try check(board.changeCount == copied.generation && board.string(forType: .string) == "explicit copy")
        try check(board.string(forType: .transaction) == copied.transaction)
        let types = Set(board.types ?? [])
        try check(types.contains(.transaction) && !types.contains(.transient) && !types.contains(.injected)
                  && !types.contains(.concealed))
        try check(try restored(try snapshot(board, access: .allowed))[0]["public.utf8-plain-text"] == text("explicit copy"))
        _ = try Paste.copy(PasteContent(["kind": "text", "text": "password"]), concealed: true, to: board)
        try check(board.types?.contains(.concealed) == true)
        let concealed = board.changeCount
        try write(board, [[("public.utf8-plain-text", text("newer"))]])
        try check(Paste.clear(board, ifStill: concealed) == nil && board.string(forType: .string) == "newer")
        try check(Paste.clear(board, ifStill: board.changeCount) != nil && board.string(forType: .string) == nil)

        // Another app's concealed, transient or not-to-be-saved copy is refused
        // before any of its data is read: its owner's cleanup cannot be recreated.
        for marker in ["org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType", "com.agilebits.onepassword",
                       "de.petermaurer.TransientPasteboardType", "net.antelle.keeweb"] {
            let provider = Provider("hunter2")
            let item = NSPasteboardItem()
            try check(item.setDataProvider(provider, forTypes: [.string]) && item.setData(Data(), forType: .init(marker)))
            board.clearContents()
            try check(board.writeObjects([item]))
            try check(try snapshot(board, access: .allowed).unrestorable == .protected && provider.requests == 0)
        }
        try notSaved(board)
        try check(try snapshot(board, access: .allowed).unrestorable == .protected)

        // Even a matching transaction cannot override an explicit Carbon not-saved flag.
        let protected = ConcealedCopy(transaction: "synthetic transaction", generation: board.changeCount, expires: .now + 60)
        try check(try snapshot(board, access: .allowed, own: protected).unrestorable == .protected)

        // Draupnir's own concealed copy is restorable while it is current and tracked.
        let secret = try Paste.copy(PasteContent(["kind": "text", "text": "password"]), concealed: true, to: board)
        let own = ConcealedCopy(transaction: secret.transaction, generation: secret.generation, expires: .now + 60)
        let ownSnapshot = try snapshot(board, access: .allowed, own: own)
        try check(ownSnapshot.unrestorable == nil && ownSnapshot.concealedCopy == own)
        try check(try snapshot(board, access: .allowed).unrestorable == .protected)
        let stale = ConcealedCopy(transaction: UUID().uuidString, generation: secret.generation, expires: .now + 60)
        try check(try snapshot(board, access: .allowed, own: stale).unrestorable == .protected)

        // An app's lazy provider counts only by whether it still answers.
        let answering = Provider("lazy text")
        try lazy(board, answering)
        try check(try restored(try snapshot(board, access: .allowed))[0]["public.utf8-plain-text"] == text("lazy text"))
        let gone = Provider(nil)
        try lazy(board, gone)
        try check(try snapshot(board, access: .allowed).unrestorable == .providerGone)

        // A provider that stalls is cut off after the time budget, not when it finally answers.
        let stalled = Provider("slow", delay: 1.25)
        try lazy(board, stalled)
        let timed = try offMain { () -> (ClipboardSnapshot.Unrestorable?, TimeInterval) in
            let started = Date.now
            let reason = ClipboardSnapshot.take(board, access: .allowed, timeBudget: 0.2).unrestorable
            return (reason, Date.now.timeIntervalSince(started))
        }
        try check(timed.0 == .tooSlow && timed.1 < 0.8)
        // Until the stalled read returns, later snapshots are too slow at once; then they work again.
        let settled = Date.now + 5
        try write(board, [[("public.utf8-plain-text", text("after the stall"))]])
        while try snapshot(board, access: .allowed).unrestorable == .tooSlow, Date.now < settled {
            RunLoop.main.run(until: .now + 0.05)
        }
        try check(try snapshot(board, access: .allowed).unrestorable == nil)

        let promise = Promise()
        board.clearContents()
        try check(board.writeObjects([NSFilePromiseProvider(fileType: "public.plain-text", delegate: promise)]))
        try check(try snapshot(board, access: .allowed).unrestorable == .promise)

        try write(board, [[("public.utf8-plain-text", Data(count: 4096))]])
        try check(try snapshot(board, access: .allowed, byteBudget: 1024).unrestorable == .tooLarge)
        try check(try snapshot(board, access: .ask).unrestorable == .noAccess)
        try check(try snapshot(board, access: .denied).unrestorable == .noAccess)
        try check(try snapshot(board, access: .allowed).unrestorable == nil)
    }

    // MARK: Paste transactions

    /// No reader is coming: give up quickly.
    private static let unread = PasteDelivery.Timing(request: .milliseconds(300), quiet: .milliseconds(50), reading: .milliseconds(500))
    /// A reader process is starting: allow for its launch.
    private static let read = PasteDelivery.Timing(request: .seconds(10), quiet: .milliseconds(150), reading: .seconds(1))

    /// Run `work` off the main thread while the main run loop serves pasteboard providers.
    private static func offMain<T>(_ work: @escaping () throws -> T) throws -> T {
        var result: Result<T, Error>?
        DispatchQueue.global().async {
            let outcome = Result { try work() }
            DispatchQueue.main.async { result = outcome }
        }
        while result == nil { RunLoop.main.run(mode: .default, before: .now + 0.01) }
        guard let result else { throw Check(line: #line) }
        return try result.get()
    }

    /// A snapshot taken off the main thread, as the pasteboard queue takes it.
    /// AppKit answers this process's own providers on the reading thread (and
    /// warns that it does), so the main run loop is kept free for the rest.
    private static func snapshot(_ board: NSPasteboard, access: ClipboardAccess? = nil, own: ConcealedCopy? = nil,
                                 byteBudget: Int = ClipboardSnapshot.byteBudget,
                                 timeBudget: TimeInterval = ClipboardSnapshot.timeBudget) throws -> ClipboardSnapshot {
        try offMain {
            ClipboardSnapshot.take(board, access: access, own: own, byteBudget: byteBudget, timeBudget: timeBudget)
        }
    }

    /// Another process reading the board, as a paste target does on ⌘V.
    private final class Reader {
        private let process = Process()
        private let output = Pipe()
        init(_ board: NSPasteboard) throws {
            process.executableURL = Bundle.main.executableURL
            process.arguments = [IOTests.readerArgument, board.name.rawValue]
            process.standardOutput = output
            try process.run()
        }
        func text() throws -> String {
            process.waitUntilExit()
            return String(data: try output.fileHandleForReading.readToEnd() ?? Data(), encoding: .utf8) ?? ""
        }
    }
    fileprivate static let readerArgument = "--draupnir-test-read-pasteboard"

    fileprivate static let writerArgument = "--draupnir-test-write-pasteboard"

    private static func readerIfNeeded() {
        let arguments = CommandLine.arguments
        if arguments.count == 3, arguments[1] == readerArgument {
            let board = NSPasteboard(name: .init(arguments[2]))
            FileHandle.standardOutput.write(Data((board.string(forType: .string) ?? "<nothing>").utf8))
            exit(0)
        }
        if arguments.count == 4, arguments[1] == writerArgument {
            let board = NSPasteboard(name: .init(arguments[2]))
            board.clearContents()
            exit(board.setString(arguments[3], forType: .string) ? 0 : 1)
        }
    }

    /// A copy made by another process, as a user's copy in another app is.
    private static func copyElsewhere(_ board: NSPasteboard, _ text: String) {
        let process = Process()
        process.executableURL = Bundle.main.executableURL
        process.arguments = [writerArgument, board.name.rawValue, text]
        do { try process.run() } catch { fatalError("Could not start the writer process: \(error)") }
        process.waitUntilExit()
        precondition(process.terminationStatus == 0, "The writer process could not copy.")
    }

    private static func transaction(_ board: NSPasteboard, text: String = "pasted", protection: Paste.Protection = .ordinary,
                                    prepared: ClipboardSnapshot? = nil, own: ConcealedCopy? = nil, allowUnrestorable: Bool = false,
                                    timing: PasteDelivery.Timing = unread,
                                    deadline: DispatchTime = .now() + 5, connected: @escaping () -> Bool = { true },
                                    verify: @escaping () throws(Paste.Abort) -> Bool = { true },
                                    changed: @escaping (Paste.Change) -> Void = { _ in },
                                    send: @escaping () -> Void) throws -> Paste.Outcome {
        try offMain {
            try Paste.transaction(board, content: PasteContent(["kind": "text", "text": text]), protection: protection,
                                  prepared: prepared, own: own, allowUnrestorable: allowUnrestorable, deadline: deadline,
                                  timing: timing, connected: connected, verify: verify, send: send, changed: changed)
        }
    }

    /// The refusal `work` throws.
    private static func abort(line: Int = #line, _ work: () throws -> Any) throws -> Paste.Abort {
        do {
            _ = try work()
        } catch let abort as Paste.Abort {
            return abort
        }
        throw Check(line: line)
    }

    private static func pasteTests() throws {
        let board = board()
        let original: [Item] = [chromium]
        func intact() throws {
            try check(board.string(forType: .string) == "chromium text"
                      && board.data(forType: .init("org.chromium.source-url")) == text("https://example.org/"))
        }

        // The target's request is the delivery signal; the old clipboard comes back after it.
        try write(board, original)
        var reader: Reader?
        var outcome = try transaction(board, timing: read) { reader = try? Reader(board) }
        try check(outcome == Paste.Outcome(status: .restored, delivered: true))
        try check(try reader?.text() == "pasted")
        try intact()
        try check(!(board.types ?? []).contains(.transient))

        // No request: restored after the wait, reported as not requested.
        outcome = try transaction(board) {}
        try check(outcome == Paste.Outcome(status: .restored, delivered: false))
        try intact()

        // A copy made meanwhile is left alone.
        outcome = try transaction(board) {
            board.clearContents()
            board.setString("new copy", forType: .string)
        }
        try check(outcome.status == .superseded && board.string(forType: .string) == "new copy")

        // A copy made during the last target check is never pasted: ownership
        // is checked after it, immediately before the keystroke.
        try write(board, original)
        var checks = 0
        try expect(.clipboardChanged) {
            try transaction(board, verify: {
                checks += 1
                if checks == 2 { copyElsewhere(board, "unrelated") }
                return true
            }) { fatalError("Sent with an unrelated copy on the clipboard.") }
        }
        try check(board.string(forType: .string) == "unrelated")

        // A copy made while the clipboard is put back wins: no retry, no clear,
        // and only Draupnir's own generations are reported.
        try write(board, original)
        var changes: [Paste.Change] = []
        outcome = try transaction(board, changed: { change in
            changes.append(change)
            if changes.count == 2 { copyElsewhere(board, "new user copy") } // The restore's own clear.
        }) {}
        try check(outcome.status == .superseded && board.string(forType: .string) == "new user copy")
        try check(changes.count == 2 && changes.allSatisfy { if case .own(let count) = $0 { return count < board.changeCount }; return false })

        // A concealed paste is marked concealed while it is on the clipboard.
        try write(board, original)
        var marked = false
        outcome = try transaction(board, protection: .secret, timing: read) {
            marked = board.types?.contains(.concealed) == true && board.types?.contains(.transient) == true
            reader = try? Reader(board)
        }
        try check(marked && outcome == Paste.Outcome(status: .restored, delivered: true))
        try check(try reader?.text() == "pasted")
        try intact()
        // Every agent paste is concealed, ordinary text included.
        outcome = try transaction(board, protection: .concealed) { marked = board.types?.contains(.concealed) == true }
        try check(marked && outcome == Paste.Outcome(status: .restored, delivered: false))
        try intact()

        // The provider is a timing hint: a request before the keystroke is not a delivery.
        // A secret read before then is withdrawn and the paste undone.
        checks = 0
        var early: String?
        let withdrawn = try abort {
            try transaction(board, protection: .secret, verify: {
                checks += 1
                if checks == 2 { early = try? Reader(board).text() }
                return true
            }) { fatalError("Sent a secret another app had already read.") }
        }
        try check(withdrawn.code == .error && !withdrawn.previousLost && early == "<nothing>")
        try intact()
        // Ordinary agent text read early is served, but only a later request counts.
        checks = 0
        outcome = try transaction(board, protection: .concealed, verify: {
            checks += 1
            if checks == 2 { early = try? Reader(board).text() }
            return true
        }) {}
        try check(early == "pasted" && outcome == Paste.Outcome(status: .restored, delivered: false))
        try intact()

        // Refusals before anything is sent leave the clipboard as it was.
        try expect(.targetMismatch) { try transaction(board, verify: { false }) { fatalError("Sent to a changed target.") } }
        try intact()
        checks = 0
        try expect(.targetMismatch) {
            try transaction(board, verify: { checks += 1; return checks == 1 }) { fatalError("Sent after the target changed.") }
        }
        try intact()
        // macOS can take the permission back between the two checks.
        checks = 0
        try expect(.permissionRequired) {
            try transaction(board, verify: { () throws(Paste.Abort) in
                checks += 1
                guard checks == 1 else { throw PasteAccess.refusal }
                return true
            }) { fatalError("Sent without permission.") }
        }
        try check(checks == 2)
        try intact()
        try expect(.expired) { try transaction(board, deadline: .now() - .seconds(1)) { fatalError("Sent after the deadline.") } }
        try expect(.disconnected) { try transaction(board, connected: { false }) { fatalError("Sent to a departed agent.") } }
        try expect(.clipboardChanged) {
            try transaction(board, verify: {
                if board.string(forType: .string) == "chromium text" {
                    board.clearContents()
                    board.setString("racing copy", forType: .string)
                }
                return true
            }) { fatalError("Sent over a newer copy.") }
        }
        try write(board, original)

        // An unrestorable clipboard: agents are refused, a confirmed human paste goes ahead.
        // Snapshots of this process's own provider are taken here on the main
        // thread, as the drawer's preflight does.
        let gone = Provider(nil)
        try lazy(board, gone)
        var snapshot = try IOTests.snapshot(board, access: .allowed)
        try check(snapshot.unrestorable == .providerGone)
        try expect(.unrestorable) { try transaction(board, prepared: snapshot) { fatalError("Sent over an unrestorable clipboard.") } }
        outcome = try transaction(board, prepared: snapshot, allowUnrestorable: true) {}
        try check(outcome == Paste.Outcome(status: .kept, delivered: nil))
        try check(board.string(forType: .string) == "pasted" && board.types?.contains(.transient) == false)
        // The confirmed fallback checks the target again after writing, and sees a copy made meanwhile.
        for (race, code) in [(false, Paste.Abort.Code.targetMismatch), (true, .clipboardChanged)] {
            try lazy(board, gone)
            snapshot = try IOTests.snapshot(board, access: .allowed)
            checks = 0
            let refused = try abort {
                try transaction(board, prepared: snapshot, allowUnrestorable: true, verify: {
                    checks += 1
                    if checks == 2 && race { copyElsewhere(board, "racing copy") }
                    return checks == 1 || race
                }) { fatalError("Sent without checking the target again.") }
            }
            try check(refused.code == code && refused.previousLost == !race)
        }
        try lazy(board, gone)
        snapshot = try IOTests.snapshot(board, access: .allowed)
        outcome = try transaction(board, protection: .secret, prepared: snapshot, allowUnrestorable: true, timing: read) {
            reader = try? Reader(board)
        }
        try check(outcome == Paste.Outcome(status: .cleared, delivered: true))
        try check(try reader?.text() == "pasted" && board.pasteboardItems?.isEmpty == true)
        try expect(.permissionRequired) {
            try transaction(board, prepared: try IOTests.snapshot(board, access: .denied)) { fatalError("Sent without access.") }
        }

        // Concealed content whose marker cannot be recreated is never put back as plain text.
        try notSaved(board)
        try expect(.unrestorable) { try transaction(board) { fatalError("Sent over another app's secret.") } }
        try check(board.string(forType: .string) == "hunter2" && board.types?.contains(.concealed) == true)
        let staleConsent = try IOTests.snapshot(board, access: .allowed)
        try notSaved(board)
        try expect(.clipboardChanged) {
            try transaction(board, prepared: staleConsent, allowUnrestorable: true) { }
        }
        outcome = try transaction(board, prepared: try IOTests.snapshot(board, access: .allowed), allowUnrestorable: true) {}
        try check(outcome.status == .kept && board.string(forType: .string) == "pasted")

        // Draupnir's own concealed copy comes back concealed with its remaining
        // lifetime, and never after it expired.
        for expired in [false, true] {
            let copied = try Paste.copy(PasteContent(["kind": "text", "text": "password"]), concealed: true, to: board)
            let own = ConcealedCopy(transaction: copied.transaction, generation: copied.generation,
                                    expires: expired ? .now + 0.2 : .now + 60)
            var transferred: Int?
            outcome = try transaction(board, own: own, changed: { change in
                if case .restored(let count, from: copied.generation) = change { transferred = count }
            }) { if expired { Thread.sleep(forTimeInterval: 0.3) } }
            try check(outcome.status == .restored)
            if expired {
                try check(transferred == nil && board.pasteboardItems?.isEmpty == true)
            } else {
                try check(transferred == board.changeCount && board.string(forType: .string) == "password"
                          && board.string(forType: .transaction) == copied.transaction && board.types?.contains(.concealed) == true)
            }
        }

        // A failed restore after sending is reported, never as a refusal, and a
        // concealed paste is not left behind.
        let broken = { ClipboardSnapshot(changeCount: board.changeCount,
                                         contents: .success([[.init(type: .init(""), data: Data([1]))]])) }
        try write(board, original)
        outcome = try transaction(board, prepared: broken(), timing: read) { reader = try? Reader(board) }
        try check(outcome == Paste.Outcome(status: .restoreFailed, delivered: true) && (try reader?.text()) == "pasted")
        try check(board.pasteboardItems?.isEmpty == true) // The paste is never left behind.
        try write(board, original)
        outcome = try transaction(board, protection: .secret, prepared: broken()) {}
        try check(outcome.status == .restoreFailed && board.pasteboardItems?.isEmpty == true)
        // A failed undo before sending is reported with the refusal.
        try write(board, original)
        checks = 0
        let undone = try abort {
            try transaction(board, prepared: broken(), verify: { checks += 1; return checks == 1 }) {
                fatalError("Sent after the target changed.")
            }
        }
        try check(undone.code == .targetMismatch && undone.previousLost && board.pasteboardItems?.isEmpty == true)
        try check(undone.refusal["clipboard"] as? String == "restore_failed")
        // A writer can win even after the clear but before publication.
        try expect(.clipboardChanged) {
            try transaction(board, changed: { if case .own = $0 { copyElsewhere(board, "wins") } }) {}
        }
        try check(board.string(forType: .string) == "wins")
    }

    // MARK: Concealed copies

    private static func concealedCopyTests() throws {
        let board = board()
        let io = MacIO(board: board, agent: { $0 }, capture: { _ in }, agentProblem: { fatalError($0) }, audit: { _ in fatalError("Unexpected audit") },
                       concealedLifetime: 0.3)
        func copy(_ text: String) throws {
            var result: Result<Void, Error>?
            io.copy(item: ["kind": "text", "text": text], concealed: true) { result = $0 }
            while result == nil { RunLoop.main.run(until: .now + 0.01) }
            try result?.get()
            try check(board.string(forType: .string) == text && board.types?.contains(.concealed) == true)
        }
        // Model a remote overlay with a second private pasteboard. On return
        // the transaction, not just its generation number, must still match.
        let overlay = Self.board()
        let hidden = try Paste.copy(PasteContent(["kind": "text", "text": "hidden"]), concealed: true, to: board)
        var tracked: ConcealedCopy? = .init(transaction: hidden.transaction, generation: hidden.generation, expires: .now + 60)
        if overlay.changeCount == hidden.generation { overlay.clearContents() }
        try check(try Paste.withdraw(&tracked, from: overlay) == nil)
        try check(tracked?.expires == .distantPast)
        try check(try Paste.withdraw(&tracked, from: board) != nil)
        try check(tracked == nil && board.pasteboardItems?.isEmpty == true)
        let reused = try Paste.copy(PasteContent(["kind": "text", "text": "different"]), concealed: true, to: board)
        tracked = .init(transaction: hidden.transaction, generation: reused.generation, expires: .distantPast)
        try check(try Paste.withdraw(&tracked, from: board) == nil)
        try check(tracked == nil && board.string(forType: .string) == "different")

        // Cleared when its time is up.
        try copy("expires")
        let until = Date.now + 5
        while board.pasteboardItems?.isEmpty == false, Date.now < until { RunLoop.main.run(until: .now + 0.02) }
        try check(board.pasteboardItems?.isEmpty == true)
        // Lock, sleep and quit clear it at once; a newer copy is left alone.
        try copy("locked")
        io.clearConcealed()
        try check(board.pasteboardItems?.isEmpty == true)
        try copy("replaced")
        copyElsewhere(board, "newer")
        io.clearConcealed()
        try check(board.string(forType: .string) == "newer")
        try copy("quitting")
        io.stop()
        try check(board.pasteboardItems?.isEmpty == true)

        // Quitting never waits without limit on pasteboard work that needs the
        // main thread (here: a snapshot of this process's own provider).
        let other = MacIO(board: board, agent: { $0 }, capture: { _ in }, agentProblem: { fatalError($0) }, audit: { _ in fatalError("Unexpected audit") })
        let slow = Provider("main thread content", needsMain: true)
        try lazy(board, slow)
        var preflighted: ClipboardSnapshot?
        other.preflight { preflighted = $0 }
        let started = Date.now
        other.stop()
        try check(Date.now.timeIntervalSince(started) < 4)
        while preflighted == nil { RunLoop.main.run(until: .now + 0.01) }
        try check(preflighted?.unrestorable == .tooSlow)
    }

    // MARK: Content, keys and targets

    private static func picture(width: Int = 256, height: Int = 256, words: String = "HELLO") -> Data {
        let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height,
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB,
            bytesPerRow: 0, bitsPerPixel: 0)!
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
        NSColor.white.setFill()
        NSRect(x: 0, y: 0, width: width, height: height).fill()
        (words as NSString).draw(at: NSPoint(x: 20, y: height / 2 - 30), withAttributes: [
            .font: NSFont.systemFont(ofSize: 54), .foregroundColor: NSColor.black
        ])
        NSGraphicsContext.restoreGraphicsState()
        return bitmap.representation(using: .png, properties: [:])!
    }

    /// A 1×1 lossless WebP. ImageIO reads WebP but cannot write it.
    private static let webp = Data(base64Encoded: "UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==")!

    private static func contentTests() throws {
        let png = picture()
        func content(_ kind: String, _ data: Data) throws -> PasteContent {
            try PasteContent(["kind": kind, "data": data.base64EncodedString()])
        }
        func types(_ item: [String: Any]) throws -> [String] { try PasteContent(item).flavors.map(\.type.rawValue) }
        try check(try content("png", png).flavors.map(\.type.rawValue) == ["public.png", "public.tiff"])
        try check(try types(["kind": "url", "text": "https://example.org"]) == ["public.url", "public.utf8-plain-text"])
        try check(try types(["kind": "html", "text": "a", "data": Data("<b>a</b>".utf8).base64EncodedString()])
                  == ["public.html", "public.utf8-plain-text"])
        try expect(.invalid) { try PasteContent(["kind": "text", "text": ""]) }
        try expect(.invalid) { try PasteContent(["kind": "gif", "data": png.base64EncodedString()]) }
        // Conversions run before anything is written, so one that fails refuses the paste up front.
        try expect(.invalid) { try content("webp", Data([1])) }
        // Apps that cannot read the original get a readable picture of the same size.
        let tiff = try content("png", png).flavors[1]
        try check(tiff.type == .tiff)
        let (_, tiffWidth, tiffHeight) = try Images.source(tiff.data)
        try check(tiffWidth == 256 && tiffHeight == 256)
        let fromWebP = try content("webp", webp)
        try check(fromWebP.flavors.map(\.type.rawValue) == ["org.webmproject.webp", "public.png", "public.tiff"])
        let converted = fromWebP.flavors[1].data
        try check(converted.starts(with: [137, 80, 78, 71]) && (try Images.source(converted).1) == 1)
        // Only a successful request that began after arming is a delivery.
        let text = try PasteContent(["kind": "text", "text": "served"])
        let early = NSPasteboardItem(), late = NSPasteboardItem()
        let ordinary = PasteDelivery(text, secret: false)
        ordinary.pasteboard(nil, item: early, provideDataForType: .string)
        try check(early.string(forType: .string) == "served" && ordinary.arm() && !ordinary.waitForDelivery(unread))
        let next = PasteDelivery(text, secret: false)
        try check(next.arm())
        next.pasteboard(nil, item: late, provideDataForType: .string)
        try check(late.string(forType: .string) == "served" && next.waitForDelivery(unread))
        let secret = PasteDelivery(text, secret: true), declined = NSPasteboardItem()
        secret.pasteboard(nil, item: declined, provideDataForType: .string)
        try check(declined.types.isEmpty && !secret.arm())
        secret.pasteboard(nil, item: declined, provideDataForType: .string)
        try check(declined.types.isEmpty && !secret.waitForDelivery(unread))

        // A request first arriving during restoration cannot receive the secret.
        let timedOut = PasteDelivery(text, secret: true)
        try check(timedOut.arm() && !timedOut.waitForDelivery(.init(request: .milliseconds(0))))
        let afterTimeout = NSPasteboardItem()
        timedOut.pasteboard(nil, item: afterTimeout, provideDataForType: .string)
        try check(afterTimeout.types.isEmpty && !timedOut.arm())

        for quit in [false, true] {
            let io = MacIO(board: Self.board(), agent: { $0 }, capture: { _ in }, agentProblem: { fatalError($0) }, audit: { _ in })
            let active = PasteDelivery(text, secret: true)
            io.track(active)
            try check(active.arm())
            if quit { io.stop() } else { try check(io.clearConcealed()) }
            let afterLock = NSPasteboardItem()
            active.pasteboard(nil, item: afterLock, provideDataForType: .string)
            try check(afterLock.types.isEmpty && !active.waitForDelivery(unread))
        }

        // Copy writes every flavour at once; nothing lazy outlives Draupnir.
        let board = board()
        _ = try Paste.copy(content("webp", webp), concealed: false, to: board)
        try check(board.data(forType: .png).map { (try? Images.source($0).1) == 1 } == true)
    }

    private static func keyTests() throws {
        func layout(_ id: String) throws -> TISInputSource {
            let filter = [kTISPropertyInputSourceID as String: id] as CFDictionary
            guard let list = TISCreateInputSourceList(filter, true)?.takeRetainedValue() as? [TISInputSource],
                  let source = list.first else { throw Check(line: #line) }
            return source
        }
        try check(KeyLayout.keyCode(typing: "v", in: try layout("com.apple.keylayout.US")) == CGKeyCode(kVK_ANSI_V))
        // Dvorak types "v" on the ANSI "." key; "Dvorak – QWERTY ⌘" keeps ⌘V on the QWERTY key.
        try check(KeyLayout.keyCode(typing: "v", in: try layout("com.apple.keylayout.Dvorak")) == CGKeyCode(kVK_ANSI_Period))
        try check(KeyLayout.keyCode(typing: "v", in: try layout("com.apple.keylayout.DVORAK-QWERTYCMD")) == CGKeyCode(kVK_ANSI_V))
        // A shortcut shows what its key types without modifiers.
        try check(KeyLayout.character(of: CGKeyCode(kVK_ANSI_Period), in: try layout("com.apple.keylayout.Dvorak"), command: false) == "v")
        try check(KeyLayout.character(of: CGKeyCode(kVK_ANSI_C), in: try layout("com.apple.keylayout.French"), command: false) == "c")
        try check(KeyLayout.keyCode(typing: "c", in: try layout("com.apple.keylayout.French")) == CGKeyCode(kVK_ANSI_C))
    }

    private static func targetTests() throws {
        typealias Window = PasteTarget.Window
        let panel = Window(id: 7, bounds: CGRect(x: 100, y: 80, width: 300, height: 200), layer: 3)
        let main = Window(id: 3, bounds: CGRect(x: 0, y: 25, width: 1200, height: 800), layer: 0)
        let twin = Window(id: 4, bounds: main.bounds, layer: 0)
        // The focused panel wins over the app's normal window.
        try check(PasteTarget.choose(focused: CGRect(x: 100, y: 80.4, width: 300, height: 200), among: [main, panel]) == panel)
        // Identical frames are ambiguous: no target rather than a guess.
        try check(PasteTarget.choose(focused: main.bounds, among: [twin, main]) == nil)
        // A focused window the window list does not show is no target.
        try check(PasteTarget.choose(focused: CGRect(x: 5, y: 5, width: 10, height: 10), among: [main]) == nil)

        // Positive, current evidence only: Accessibility must name the focused
        // window, and the front app must be the same after the queries.
        var front: [pid_t] = []
        var focused: CGRect? = panel.bounds
        var allowed = true
        var listed = [main, panel]
        let system = PasteTarget.System(frontmost: {
            front.isEmpty ? nil : (front.removeFirst(), "com.example.editor")
        }, focusedFrame: { _ throws(Paste.Abort) in
            guard allowed else { throw PasteAccess.refusal }
            return focused
        }, windows: { _ in listed })
        front = [42, 42]
        try check(PasteTarget.current(system) == PasteTarget(pid: 42, bundle: "com.example.editor", window: panel.id))
        front = [42, 43]
        try check(PasteTarget.current(system) == nil) // Another app came to the front during the queries.
        front = [42, 42]
        focused = nil
        try check(PasteTarget.current(system) == nil) // No Accessibility answer, or it timed out.
        front = [42, 42]
        focused = main.bounds
        listed = [twin, main]
        try check(PasteTarget.current(system) == nil)
        // macOS may allow other apps only: a refusal, not a missing window.
        front = [42, 42]
        allowed = false
        try expect(.permissionRequired) { try PasteTarget.current(system) as Any }
        // Another app, or another process of the same app, is never asked.
        front = [42]
        try check(PasteTarget.current(system, named: "com.example.other#7") == nil)
        front = [42]
        try check(PasteTarget.current(system, named: "com.example.editor#7", pid: 43) == nil)
        allowed = true
        focused = panel.bounds
        listed = [main, panel]
        front = [42, 42]
        try check(PasteTarget.current(system, named: "com.example.editor#7", pid: 42)?.window == panel.id)
        front = [42, 42]
        try check(PasteTarget.current(system, named: "com.example.editor#3", pid: 42) == nil)

        // macOS can take the permission back before any single read.
        func read(denying denied: String?) -> FocusedWindow.Read {
            { element, name in
                guard name != denied else { return (.apiDisabled, nil) }
                var origin = panel.bounds.origin, size = panel.bounds.size
                switch name {
                case kAXFocusedWindowAttribute: return (.success, element)
                case kAXPositionAttribute: return (.success, AXValueCreate(.cgPoint, &origin))
                case kAXSizeAttribute: return (.success, AXValueCreate(.cgSize, &size))
                case "AXFullScreen": return (.success, true as CFBoolean)
                default: return (.attributeUnsupported, nil)
                }
            }
        }
        let window = try FocusedWindow(getpid(), read: read(denying: nil))
        try check(window?.frame() == panel.bounds && window?.fullscreen() == true)
        for name in [kAXFocusedWindowAttribute, kAXPositionAttribute, kAXSizeAttribute] {
            try expect(.permissionRequired) { try FocusedWindow(getpid(), read: read(denying: name))?.frame() as Any }
        }
        try expect(.permissionRequired) { try FocusedWindow(getpid(), read: read(denying: "AXFullScreen"))?.fullscreen() as Any }
        try check(FocusedWindow(getpid(), read: { _, _ in (.cannotComplete, nil) }) == nil) // Timed out: unknown, not refused.

        // The `target` operation checks the agent request fields before the
        // query and the deadline again after it.
        var clock: Int64 = 1_000_000
        var asked = 0
        let request: [String: Any] = ["op": "target", "agent": "dev", "requestId": UUID().uuidString,
                                      "deadline": NSNumber(value: clock + 5_000)]
        func answer(_ request: [String: Any], slow: Int64 = 0, window: String? = "editor#1", allowed: Bool = true) -> [String: Any] {
            MacIO.answerTarget(request, now: { clock }, query: {
                asked += 1
                clock += slow
                guard allowed else { throw PasteAccess.refusal }
                return window
            })
        }
        func code(_ reply: [String: Any]) -> String? { reply["ok"] as? Bool == false ? reply["code"] as? String : nil }
        let good = answer(request)
        try check(good["ok"] as? Bool == true && good["target"] as? String == "editor#1" && asked == 1)
        try check(code(answer(request, window: nil)) == "not_found")
        let refused = answer(request, allowed: false)
        try check(code(refused) == "permission_required" && refused["error"] as? String == PasteAccess.refusal.message)
        asked = 0
        let malformed: [(String, Any?)] = [
            ("agent", nil), ("agent", "has space"), ("agent", ""), ("agent", String(repeating: "a", count: 65)),
            ("agent", 7), ("requestId", nil), ("requestId", "not-a-uuid"), ("deadline", nil),
            ("deadline", "soon"), ("deadline", NSNumber(value: 1_005_000.5)), ("deadline", NSNumber(value: true)),
            ("deadline", NSNumber(value: clock + 60_001)), ("deadline", NSNumber(value: UInt64.max)),
        ]
        for (key, value) in malformed {
            var bad = request
            bad[key] = value
            try check(code(answer(bad)) == "invalid")
        }
        var late = request
        late["deadline"] = NSNumber(value: clock - 1)
        try check(code(answer(late)) == "expired")
        try check(asked == 0) // No malformed or expired request reaches the system.
        // A query that outlasts the deadline answers nothing about a past moment.
        let stale = answer(request, slow: 5_001)
        try check(code(stale) == "expired" && stale["target"] == nil && asked == 1)
    }

    // MARK: Images

    /// An RGBA picture of random pixels: the worst case for compression.
    private static func noise(side: Int) -> Data {
        var generator = SystemRandomNumberGenerator()
        var pixels = [UInt8](repeating: 0, count: side * side * 4)
        for index in pixels.indices { pixels[index] = UInt8.random(in: 0...255, using: &generator) }
        let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: side, pixelsHigh: side,
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB,
            bytesPerRow: side * 4, bitsPerPixel: 32)!
        pixels.withUnsafeBufferPointer { bitmap.bitmapData!.update(from: $0.baseAddress!, count: $0.count) }
        return bitmap.representation(using: .png, properties: [:])!
    }

    /// A PNG claiming other dimensions, with a valid header checksum. Nothing is decoded.
    private static func claiming(_ png: Data, width: UInt32, height: UInt32) -> Data {
        var header = Data("IHDR".utf8)
        for value in [width, height] { withUnsafeBytes(of: value.bigEndian) { header.append(contentsOf: $0) } }
        header.append(png[24..<29])
        var data = png
        data.replaceSubrange(12..<29, with: header)
        let crc = header.withUnsafeBytes { UInt32(crc32(0, $0.bindMemory(to: Bytef.self).baseAddress, uInt($0.count))) }
        withUnsafeBytes(of: crc.bigEndian) { data.replaceSubrange(29..<33, with: $0) }
        return data
    }

    private static func imageTests() throws {
        let png = picture()
        func archive(_ values: [Data]) throws -> Data {
            try PropertyListSerialization.data(fromPropertyList: ["$archiver": "NSKeyedArchiver", "$objects": values],
                                               format: .binary, options: 0)
        }
        try check(try Images.archivedPNG(archive([png])) == png)
        do {
            _ = try Images.archivedPNG(archive([png, png]))
            throw Check(line: #line)
        } catch Images.Failure.unreadable { /* Ambiguous payload. */ }
        try check(try OCR.text(in: png).uppercased().contains("HELLO"))
        do {
            _ = try OCR.text(in: Data("not an image".utf8))
            throw Check(line: #line)
        } catch is OCR.Failed { /* Malformed image. */ }

        // A single-frame PNG with both GPS and unstructured text. Confirm the
        // source really carries both, then check the exact bytes sent to OCR.
        let location: [CFString: Any] = [kCGImagePropertyGPSLatitude: 12.5, kCGImagePropertyGPSLatitudeRef: "N",
            kCGImagePropertyGPSLongitude: 34.5, kCGImagePropertyGPSLongitudeRef: "E"]
        let tagged = NSMutableData()
        let encoder = CGImageDestinationCreateWithData(tagged, "public.png" as CFString, 1, nil)!
        CGImageDestinationAddImage(encoder, NSBitmapImageRep(data: png)!.cgImage!,
                                   [kCGImagePropertyGPSDictionary: location] as CFDictionary)
        try check(CGImageDestinationFinalize(encoder))
        let text = Data("tEXtComment\0Synthetic private note".utf8)
        var chunk = Data()
        withUnsafeBytes(of: UInt32(text.count - 4).bigEndian) { chunk.append(contentsOf: $0) }
        chunk.append(text)
        let crc = text.withUnsafeBytes { UInt32(crc32(0, $0.bindMemory(to: Bytef.self).baseAddress, uInt($0.count))) }
        withUnsafeBytes(of: crc.bigEndian) { chunk.append(contentsOf: $0) }
        var original = tagged as Data
        original.insert(contentsOf: chunk, at: 33)
        func located(_ data: Data) throws -> Bool {
            let source = try Images.source(data).0
            let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any]
            let gps = CGImageSourceCopyMetadataAtIndex(source, 0, nil).flatMap {
                CGImageMetadataCopyTagMatchingImageProperty($0, kCGImagePropertyGPSDictionary, kCGImagePropertyGPSLatitude)
            }
            return props?[kCGImagePropertyGPSDictionary] != nil || gps != nil
        }
        try check(try located(original) && original.range(of: text) != nil)
        let cleaned = try Images.prepare(original, kind: "png")
        try check(try !located(cleaned.data) && cleaned.data.range(of: text) == nil)
        try check(try Images.prepare(original, kind: "png").data == cleaned.data)
        var checked = Data()
        let captured = try Clipboard.Clip("png", "", data: original).request(source: "Test", remote: false, created: 1) {
            checked = $0
            return ""
        }
        try check(captured["data"] as? String == cleaned.data.base64EncodedString() && checked == cleaned.data)
        try check(try Images.prepare(webp, kind: "webp").kind == "png")
        let tiff = try Images.convert(png, to: "public.tiff")
        let fromTIFF = try Images.prepare(tiff, kind: "tiff")
        try check(fromTIFF.kind == "png" && (try Images.source(fromTIFF.data).1) == 256)
        let heic = try Images.convert(png, to: "public.heic")
        let fromHEIC = try Images.prepare(heic, kind: "heic")
        try check(fromHEIC.kind == "jpeg" && fromHEIC.data.starts(with: [0xFF, 0xD8]))
        let jpeg = try Images.convert(png, to: "public.jpeg")
        try check(try Images.prepare(jpeg, kind: "jpeg").kind == "jpeg")

        // Checks see the primary frame alone, so an animation is never kept as
        // it is: only the still that was checked is stored.
        let frames = NSMutableData()
        let writer = CGImageDestinationCreateWithData(frames, "public.png" as CFString, 2, nil)!
        for words in ["HELLO", "SECRET"] {
            let frame = NSBitmapImageRep(data: picture(words: words))!.cgImage!
            CGImageDestinationAddImage(writer, frame, [kCGImagePropertyPNGDictionary: [
                kCGImagePropertyAPNGDelayTime: 0.5]] as CFDictionary)
        }
        try check(CGImageDestinationFinalize(writer))
        let animation = frames as Data
        try check(CGImageSourceGetCount(try Images.source(animation).0) == 2)
        let still = try Images.prepare(animation, kind: "png")
        try check(still.kind == "png" && still.data != animation)
        let (stillSource, stillWidth, _) = try Images.source(still.data)
        try check(CGImageSourceGetCount(stillSource) == 1 && stillWidth == 256)
        try check(try OCR.text(in: still.data).uppercased().contains("HELLO"))

        // Above 24 MP: downscaled to fit.
        let stored = try Images.prepare(picture(width: 6000, height: 4100, words: ""), kind: "png")
        let (_, width, height) = try Images.source(stored.data)
        try check(stored.kind == "png" && width * height <= Images.maxPixels && width >= 5900 && height >= 4000)

        // Dimensions come from the header; an oversized claim is refused before decoding.
        do {
            _ = try Images.prepare(claiming(png, width: 40_000, height: 100), kind: "png")
            throw Check(line: #line)
        } catch Images.Failure.tooLarge {}
        try check(try Images.source(claiming(png, width: 300, height: 200)).1 == 300)

        // Thumbnails fit what the core accepts, even for the hardest pictures.
        for picture in [png, noise(side: 1500)] {
            let thumbnail = try Images.thumbnail(picture)
            let (_, width, height) = try Images.source(thumbnail)
            try check(thumbnail.count <= Images.thumbnailBytes && max(width, height) <= Images.thumbnailSide)
        }
        try check(try Images.thumbnail(png).starts(with: [137, 80, 78, 71]))

        // Previews decode only what could be a thumbnail.
        try check(try Images.preview(Images.thumbnail(png), side: 128).width == 128)
        do {
            _ = try Images.preview(claiming(png, width: 600, height: 100), side: 128)
            throw Check(line: #line)
        } catch Images.Failure.tooLarge {}
    }

    // MARK: Capture

    private static func watcherProtection() throws {
        let board = board(), queue = DispatchQueue(label: "test.notSaved")
        var captures = 0
        let watcher = ClipboardWatcher(board: board, queue: queue, origin: { .init(bundle: "test", name: nil) },
                                       fullscreen: { false }, secureInput: { false }, access: { _ in .allowed }, ocr: { _ in "" }) {
            if case .captured = $0 { captures += 1 }
        }
        queue.sync { watcher.options.paused = false; watcher.poll() }
        try notSaved(board, concealed: false)
        try check(try snapshot(board, access: .allowed).unrestorable == .protected)
        queue.sync { watcher.poll() }
        try check(watcher.drain(within: .seconds(2)) && captures == 0)
    }

    private static func watcherTests() throws {
        let board = board()
        let queue = DispatchQueue(label: "test.pasteboard")
        let lock = NSLock()
        var events: [ClipboardWatcher.Event] = []
        var front = ClipboardWatcher.Origin(bundle: "com.example.editor", name: "Editor")
        var access = ClipboardAccess.allowed
        var ocrFails = false
        let ocrStarted = DispatchSemaphore(value: 0), ocrGate = DispatchSemaphore(value: 0)
        var holdOCR = false
        var secure = false, fullscreen = false
        let png = picture()
        let formats: [(type: String, data: Data, kind: String)] = [
            ("public.png", png, "png"), ("public.jpeg", try Images.convert(png, to: "public.jpeg"), "jpeg"),
            ("public.tiff", try Images.convert(png, to: "public.tiff"), "png"),
            ("public.heic", try Images.convert(png, to: "public.heic"), "jpeg")
        ]
        // Room for the largest image and 100 bytes more.
        guard let largest = formats.max(by: { $0.data.count < $1.data.count }) else { throw Check(line: #line) }
        let watcher = ClipboardWatcher(board: board, queue: queue, origin: { front }, fullscreen: { fullscreen },
                                       secureInput: { secure }, access: { _ in access }, ocr: { _ in
            if lock.withLock({ holdOCR }) { ocrStarted.signal(); ocrGate.wait() }
            if ocrFails { throw OCR.Failed() }
            return "recognised"
        }, budget: largest.data.count + 100, remoteDelay: .milliseconds(150)) { event in
            lock.withLock { events.append(event) }
        }
        queue.sync {
            watcher.options = .init(paused: false, ignoreRemote: false, denied: ["com.example.vault"], suspendFullscreen: false)
            watcher.poll()
        }
        func copy(_ items: [Item]) throws {
            try write(board, items)
            queue.sync { watcher.poll() }
        }
        func text(_ value: String, _ extra: Item = []) -> [Item] { [[("public.utf8-plain-text", Data(value.utf8))] + extra] }
        /// Wait until `count` events arrived, then take them.
        func take(_ count: Int, line: Int = #line) throws -> [ClipboardWatcher.Event] {
            let deadline = Date.now + 20
            while lock.withLock({ events.count }) < count, Date.now < deadline { usleep(5000) }
            usleep(200_000) // Nothing more may arrive.
            return try lock.withLock {
                defer { events = [] }
                try check(events.count == count, line: line)
                return events
            }
        }
        func requests(_ count: Int, line: Int = #line) throws -> [[String: Any]] {
            try take(count, line: line).map {
                guard case .captured(let request, _) = $0 else { throw Check(line: line) }
                return request
            }
        }

        // The first copy reports the access state. Copies reach history in
        // order, dated when they were copied.
        let before = Int(Date().timeIntervalSince1970)
        for word in ["one", "two", "three"] { try copy(text(word)) }
        let first = try take(4)
        guard case .access(.allowed) = first[0] else { throw Check(line: #line) }
        let ordered = try first.dropFirst().map { event -> [String: Any] in
            guard case .captured(let request, _) = event else { throw Check(line: #line) }
            return request
        }
        try check(ordered.map { $0["text"] as? String } == ["one", "two", "three"])
        try check(ordered.allSatisfy { ($0["created"] as? Int ?? 0) >= before && $0["source"] as? String == "Editor" })

        // Marked, excluded and own copies are skipped quietly. Both the front
        // app and the source marker are checked; an empty marker names nobody.
        let editor = front, vault = ClipboardWatcher.Origin(bundle: "com.example.vault", name: "Vault")
        try copy(text("secret", [("org.nspasteboard.ConcealedType", Data())]))
        try copy(text("transient", [("de.petermaurer.TransientPasteboardType", Data())]))
        try copy(text("from a helper", [("org.nspasteboard.source", Data("com.example.vault".utf8))]))
        try copy(text("permitted first marker", [("org.nspasteboard.source", Data("com.example.editor".utf8))])
            + text("excluded second", [("org.nspasteboard.source", Data("com.example.vault".utf8))]))
        front = vault
        let excluded = Provider("com.example.editor"), source = NSPasteboardItem()
        try check(source.setDataProvider(excluded, forTypes: [.source]))
        board.clearContents()
        try check(board.writeObjects([source]))
        try offMain { queue.sync { watcher.poll() } }
        try check(excluded.requests == 0)
        try copy(text("from the vault app"))
        try copy(text("with an empty marker", [("org.nspasteboard.source", Data())]))
        try copy(text("naming an allowed helper", [("org.nspasteboard.source", Data("com.example.editor".utf8))]))
        let own = board.prepareForNewContents(with: [])
        board.setString("Draupnir's own write", forType: .string)
        queue.sync {
            watcher.own(own)
            watcher.poll()
        }
        _ = try take(0)
        // A marked copy is rejected before any of its data is read, the source marker included.
        front = editor
        let marked = Provider("com.example.editor"), item = NSPasteboardItem()
        try check(item.setDataProvider(marked, forTypes: [.string, .source]) && item.setData(Data(), forType: .concealed))
        board.clearContents()
        try check(board.writeObjects([item]))
        try offMain { queue.sync { watcher.poll() } }
        try check(marked.requests == 0)
        // With exclusions set, a copy no app can be named for is not kept, and that is reported.
        front = .init(bundle: nil, name: nil)
        try copy(text("unknown app"))
        guard case .skipped(.unknownOrigin, nil) = try take(1)[0] else { throw Check(line: #line) }
        try copy(text("named by its marker", [("org.nspasteboard.source", Data("com.example.helper".utf8))]))
        try check(try requests(1)[0]["text"] as? String == "named by its marker")
        front = editor

        // Nothing is kept while secure input is on (a password field, Secure Keyboard Entry).
        secure = true
        try copy(text("typed securely"))
        _ = try take(0)
        secure = false
        // The full-screen pause also applies to Universal Clipboard copies, when
        // they are noticed and again when they are read.
        queue.sync { watcher.options.suspendFullscreen = true }
        fullscreen = true
        try copy(text("phone in full screen", [("com.apple.is-remote-clipboard", Data())]))
        fullscreen = false
        try copy(text("phone, then full screen", [("com.apple.is-remote-clipboard", Data())]))
        fullscreen = true
        let paused = try take(2)
        guard case .pending(let interrupted) = paused[0], case .interrupted(interrupted) = paused[1]
        else { throw Check(line: #line) }
        fullscreen = false
        queue.sync { watcher.options.suspendFullscreen = false }

        // Universal Clipboard: two quick copies keep the latest.
        try copy(text("phone one", [("com.apple.is-remote-clipboard", Data())]))
        try copy(text("phone two", [("com.apple.is-remote-clipboard", Data())]))
        let burst = try take(4)
        guard case .pending(let first) = burst[0], case .cancelled(first) = burst[1],
              case .pending(let second) = burst[2], case .captured(let remote, second) = burst[3],
              first != second else { throw Check(line: #line) }
        try check(remote["text"] as? String == "phone two" && remote["remote"] as? Bool == true
                  && remote["source"] as? String == "Universal Clipboard")

        // A local lazy provider may need the main thread too. Block it until
        // poll returns and require a reported skip instead of a hung paste.
        let local = Provider("local late", needsMain: true)
        try lazy(board, local)
        queue.sync { watcher.poll() }
        guard case .skipped(.localTimeout, nil) = try lock.withLock({ () throws -> ClipboardWatcher.Event in
            guard events.count == 1 else { throw Check(line: #line) }
            return events.removeFirst()
        }) else { throw Check(line: #line) }
        let limit = Date.now + 3
        while !local.finished && Date.now < limit { _ = RunLoop.main.run(mode: .default, before: limit) }
        try check(local.finished)

        // A delayed provider must not lose a still-current copy after three seconds.
        let phone = Provider("phone, late", needsMain: true), remoteItem = NSPasteboardItem()
        try check(remoteItem.setDataProvider(phone, forTypes: [.string]) && remoteItem.setData(Data(), forType: .remote))
        board.clearContents()
        try check(board.writeObjects([remoteItem]))
        queue.sync { watcher.poll() }
        guard case .pending(let delayed) = try take(1)[0] else { throw Check(line: #line) }
        Thread.sleep(forTimeInterval: 3.2)
        RunLoop.main.run(until: .now + 0.5)
        guard case .captured(let late, delayed) = try take(1)[0] else { throw Check(line: #line) }
        try check(phone.requests > 0 && late["text"] as? String == "phone, late")

        // A real promise is blocked waiting for the main thread. The local
        // reader must deliver a newer local write before we unblock it.
        let waiting = Provider("stale", needsMain: true), promised = NSPasteboardItem()
        let started = DispatchSemaphore(value: 0)
        waiting.onRequest = { started.signal() }
        try check(promised.setDataProvider(waiting, forTypes: [.string]) && promised.setData(Data(), forType: .remote))
        board.clearContents()
        try check(board.writeObjects([promised]))
        queue.sync { watcher.poll() }
        try check(started.wait(timeout: .now() + 3) == .success)
        try copy(text("wins during read"))
        let concurrent = try take(3)
        guard case .pending(let blocked) = concurrent[0], case .cancelled(blocked) = concurrent[1],
              case .captured(let winner, nil) = concurrent[2] else { throw Check(line: #line) }
        try check(!waiting.finished && winner["text"] as? String == "wins during read")
        RunLoop.main.run(until: .now + 0.5)
        try check(waiting.finished)
        _ = try take(0)

        // Empty data for an advertised image is different from an unknown type.
        try copy([[("public.png", Data()), ("com.apple.is-remote-clipboard", Data())]])
        let failed = try take(2)
        guard case .pending(let missing) = failed[0], case .skipped(.remoteUnavailable, missing) = failed[1]
        else { throw Check(line: #line) }
        try copy([[("public.png", Data())]])
        guard case .skipped(.unreadable, nil) = try take(1)[0] else { throw Check(line: #line) }
        try copy(text("local meanwhile"))
        try check(try requests(1)[0]["text"] as? String == "local meanwhile")

        // A remote generation can roll back to the exact previous copy.
        let previous = board.changeCount
        try copy(text("remote", [("com.apple.is-remote-clipboard", Data())]))
        queue.sync { watcher.poll(previous) }
        let rollback = try take(2)
        guard case .pending(let lost) = rollback[0], case .skipped(.remoteUnavailable, lost) = rollback[1]
        else { throw Check(line: #line) }

        // Even a generation only seen during Secure Input must not make
        // the previous excluded copy look new. A fresh local write still wins.
        front = vault
        try copy(text("excluded"))
        front = editor
        secure = true
        queue.sync { watcher.poll(board.changeCount + 10) }
        secure = false
        queue.sync { watcher.poll() }
        _ = try take(0)
        queue.sync { watcher.options.paused = true; watcher.poll(board.changeCount + 10); watcher.options.paused = false }
        try copy(text("new local"))
        try check(try requests(1)[0]["text"] as? String == "new local")

        // A copy seen during a locked session is never read, even after
        // unlock. The drawer gets a notice without a history entry.
        let locked = Provider("locked")
        try lazy(board, locked)
        queue.sync {
            watcher.options.sessionPaused = true
            watcher.poll()
            watcher.options.sessionPaused = false
            watcher.poll()
        }
        guard case .missedDuringLock = try take(1)[0] else { throw Check(line: #line) }
        try check(locked.requests == 0)

        // A paste never hides a copy the watcher had not seen yet: it is captured
        // before the paste replaces it, and once only.
        func paste() throws {
            _ = try queue.sync {
                try watcher.pasting { changed in
                    try Paste.transaction(board, content: PasteContent(["kind": "text", "text": "pasted"]),
                                          protection: .concealed, allowUnrestorable: false, deadline: .now() + 5,
                                          timing: unread, connected: { true }, verify: { true }, send: {}, changed: changed)
                }
            }
        }
        copyElsewhere(board, "unpolled")
        try paste()
        queue.sync { watcher.poll() }
        try check(board.string(forType: .string) == "unpolled")
        try check(try requests(1)[0]["text"] as? String == "unpolled")
        // A Universal Clipboard copy waiting to be read follows the clipboard to its restored generation.
        try write(board, text("phone, pasted over", [("com.apple.is-remote-clipboard", Data())]))
        queue.sync { watcher.poll() }
        try paste()
        let restored = try take(2)
        guard case .pending(let original) = restored[0], case .captured(let request, original) = restored[1]
        else { throw Check(line: #line) }
        try check(request["text"] as? String == "phone, pasted over")

        // Images: stored formats, a preview, OCR, and Private when OCR fails.
        for format in formats {
            try copy([[(format.type, format.data)]])
            let image = try requests(1)[0]
            try check(image["kind"] as? String == format.kind && image["thumb"] is String
                      && image["ocr"] as? String == "recognised" && image["private"] == nil)
        }
        ocrFails = true
        try copy([[("public.png", png)]])
        let unchecked = try requests(1)[0]
        try check(unchecked["private"] as? Bool == true && unchecked["ocr"] == nil)
        ocrFails = false

        // A full queue skips images, keeps rich text as plain text and never drops text.
        lock.withLock { holdOCR = true }
        try copy([[(largest.type, largest.data)]])
        try check(ocrStarted.wait(timeout: .now() + 10) == .success)
        try copy([[(largest.type, largest.data)]])
        try copy(text("rich", [("public.html", Data(repeating: 0x20, count: 200))]))
        try copy(text("plain"))
        lock.withLock { holdOCR = false }
        ocrGate.signal()
        let queued = try take(4)
        guard case .skipped(.backlog, nil) = queued[0] else { throw Check(line: #line) }
        let saved = try queued.dropFirst().map { event -> [String: Any] in
            guard case .captured(let request, _) = event else { throw Check(line: #line) }
            return request
        }
        try check(saved.map { $0["kind"] as? String } == [largest.kind, "text", "text"])
        try check(saved.map { $0["text"] as? String } == ["", "rich", "plain"])

        // Text waiting to be saved counts against the budget too (it is never dropped).
        lock.withLock { holdOCR = true }
        try copy([[(largest.type, largest.data)]])
        try check(ocrStarted.wait(timeout: .now() + 10) == .success)
        try copy(text(String(repeating: "t", count: 150)))
        try copy(text("rich", [("public.html", Data(repeating: 0x20, count: 50))]))
        lock.withLock { holdOCR = false }
        ocrGate.signal()
        try check(try requests(3).map { $0["kind"] as? String } == [largest.kind, "text", "text"])

        // Rich text too large to keep is kept as its plain text.
        try copy(text("huge", [("public.html", Data(count: Images.maxBytes + 1))]))
        let huge = try requests(1)[0]
        try check(huge["kind"] as? String == "text" && huge["data"] == nil)

        // Content Draupnir does not read is reported; an empty clipboard is not.
        try copy([[("com.example.private-format", Data([1, 2, 3]))]])
        guard case .skipped(.unsupported, nil) = try take(1)[0] else { throw Check(line: #line) }
        board.clearContents()
        queue.sync { watcher.poll() }
        _ = try take(0)

        // Without access nothing is read, and the state is reported once per change.
        access = .ask
        try copy(text("not read"))
        try copy(text("not read either"))
        guard case .access(.ask) = try take(1)[0] else { throw Check(line: #line) }
        access = .allowed
        try copy(text("read again"))
        let resumed = try take(2)
        guard case .access(.allowed) = resumed[0], case .captured = resumed[1] else { throw Check(line: #line) }

        queue.sync { watcher.options.paused = true }
        try copy(text("paused"))
        _ = try take(0)

        // At quit, images still waiting skip OCR and are kept as private, and
        // the queue is drained within a limit.
        queue.sync { watcher.options.paused = false }
        lock.withLock { holdOCR = true }
        try copy([[("public.png", png)]])
        try copy([[("public.png", picture(width: 16, height: 16, words: ""))]]) // Fits the small budget alongside.
        try check(ocrStarted.wait(timeout: .now() + 10) == .success)
        // The first OCR is running, the next is queued. Mark the queue as
        // finishing before allowing the first one to return.
        try check(!watcher.drain(within: .milliseconds(0)))
        lock.withLock { holdOCR = false }
        ocrGate.signal()
        let last = try requests(2)
        try check(last[0]["ocr"] as? String == "recognised" && last[1]["private"] as? Bool == true && last[1]["ocr"] == nil)
        try check(watcher.drain(within: .seconds(10)))
    }

    // MARK: IPC

    /// The socket lives in `<root>/data`, and Darwin limits a socket path to
    /// 104 bytes including the terminator: use the root that leaves the shortest path.
    static func socketDirectory(among roots: [String]) throws -> URL {
        let limit = MemoryLayout.size(ofValue: sockaddr_un().sun_path)
        let candidates = roots.map { URL(fileURLWithPath: $0).appendingPathComponent("data") }
        func bytes(_ url: URL) -> Int { url.appendingPathComponent("agent.sock").path.utf8.count + 1 }
        guard let shortest = candidates.min(by: { bytes($0) < bytes($1) }), bytes(shortest) <= limit else {
            throw Failure("Every fixture root makes the agent socket path longer than Darwin's \(limit)-byte limit "
                          + "(shortest: \(candidates.map(bytes).min() ?? 0) bytes). Run from a shorter checkout or TMPDIR.")
        }
        return shortest
    }

    private static func connectClient(_ socketURL: URL) throws -> FileHandle {
        let client = socket(AF_UNIX, SOCK_STREAM, 0)
        try check(client >= 0)
        var address = sockaddr_un()
        address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        address.sun_family = sa_family_t(AF_UNIX)
        withUnsafeMutableBytes(of: &address.sun_path) { $0.copyBytes(from: socketURL.path.utf8) }
        let connected = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                connect(client, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        try check(connected == 0)
        return FileHandle(fileDescriptor: client, closeOnDealloc: true)
    }

    /// Send only the end of a request after the session changes. Waiting for
    /// accept makes this independent of listener scheduling and the backlog.
    private static func heldConnections(_ directory: URL) throws {
        let lock = try InstanceLock(directory: directory)
        let socketURL = directory.appendingPathComponent("agent.sock")
        let accepted = DispatchSemaphore(value: 0)
        let pasteboard = board()
        let generation = pasteboard.changeCount
        let mutex = NSLock()
        var dispatched = 0
        let io = MacIO(board: pasteboard, agent: { _ in
            mutex.withLock { dispatched += 1 }
            return Data(#"{"ok":true}"#.utf8)
        }, capture: { _ in }, agentProblem: { fatalError($0) }, audit: { _ in
            fatalError("A request refused before dispatch has no approval to audit")
        })
        try io.listen(lock) { accepted.signal() }
        func request(_ op: String, duringRead: () -> Void) throws -> String {
            let client = try connectClient(socketURL)
            let fields: [String: Any] = ["op": op, "agent": "fixture", "purpose": "check",
                                         "requestId": UUID().uuidString, "text": "test", "target": "Test#1",
                                         "deadline": Int64(Date().timeIntervalSince1970 * 1000) + 5000]
            try client.write(contentsOf: JSONSerialization.data(withJSONObject: fields))
            try check(accepted.wait(timeout: .now() + 2) == .success)
            duringRead()
            try client.write(contentsOf: Data([10]))
            guard let data = try client.readToEnd(), !data.isEmpty,
                  let reply = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw Check(line: #line) }
            return reply["ok"] as? Bool == true ? "ok" : reply["code"] as? String ?? "invalid"
        }
        let locked = try request("paste-once") { io.clearConcealed() }
        let whileLocked = try request("history") {}
        let resumed = try request("stage") { io.resume(newSession: true) }
        let fresh = try request("history") { io.resume(newSession: false) }
        let stopped = try request("stage") { io.stop() }
        guard locked == "refused", whileLocked == "ok", resumed == "refused", fresh == "ok", stopped == "refused" else {
            throw Failure("Across lock: \(locked), while locked: \(whileLocked), across resume: \(resumed), "
                          + "during retry: \(fresh), across stop: \(stopped)")
        }
        try check(mutex.withLock { dispatched } == 2 && pasteboard.changeCount == generation)
    }

    private static func socketTests(_ directory: URL) throws {
        let lock = try InstanceLock(directory: directory)
        do {
            _ = try InstanceLock(directory: directory)
            throw Check(line: #line)
        } catch InstanceLock.Failure.running { /* A second instance must not take over. */ }
        let socketURL = directory.appendingPathComponent("agent.sock")
        let swapped = DispatchSemaphore(value: 0)
        let disconnected = DispatchSemaphore(value: 0)
        let aborted = DispatchSemaphore(value: 0)
        let echo: AgentSocket.Handler = { request, deadline, connected in
            if request == Data("expire".utf8) {
                // Refuse only after the actual request deadline.
                try check(DispatchSemaphore(value: 0).wait(timeout: deadline) == .timedOut)
                return try JSONSerialization.data(withJSONObject: Paste.Abort(.expired, "Expired").refusal)
            }
            if request == Data("cancel".utf8) {
                let board = NSPasteboard.withUniqueName()
                defer { board.releaseGlobally() }
                board.clearContents()
                board.setString("original", forType: .string)
                do {
                    _ = try Paste.transaction(board, content: PasteContent(["text": "test"]), protection: .secret,
                                              allowUnrestorable: false, deadline: deadline, connected: connected, verify: {
                        if board.types?.contains(.injected) == true {
                            swapped.signal()
                            precondition(disconnected.wait(timeout: deadline) == .success)
                        }
                        return true
                    }, send: { fatalError("Disconnected peer triggered a paste.") }, changed: { _ in })
                } catch let abort as Paste.Abort where abort.code == .disconnected {
                    try check(board.string(forType: .string) == "original")
                    aborted.signal()
                }
            }
            return request
        }
        let service = try AgentSocket(lock: lock, requestBudget: .seconds(1), handler: { echo }, report: { fatalError($0) })
        defer { withExtendedLifetime(service) {} }
        for (url, expected) in [(directory, 0o700), (socketURL, 0o600)] {
            let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
            try check(attributes[.posixPermissions] as? Int == expected)
        }
        let request = Data("{\"op\":\"target\"}\n".utf8)
        let handle = try connectClient(socketURL)
        try handle.write(contentsOf: request)
        try check(try handle.readToEnd() == request)
        let late = try connectClient(socketURL)
        try late.write(contentsOf: Data("expire\n".utf8))
        guard let data = try late.readToEnd(), !data.isEmpty,
              let reply = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw Check(line: #line) }
        try check(reply["code"] as? String == "expired" && reply["status"] as? String == "aborted")
        let peer = try connectClient(socketURL)
        try peer.write(contentsOf: Data("cancel\n".utf8))
        try check(swapped.wait(timeout: .now() + 5) == .success)
        try peer.close()
        disconnected.signal()
        try check(aborted.wait(timeout: .now() + 5) == .success)
    }

    private static func remoteInterleavings() throws {
        let board = board(), queue = DispatchQueue(label: "test.remote")
        var secure = false, tasks: [() -> Void] = [], timers: [() -> Void] = []
        let lock = NSLock()
        var delivered = 0, cancellations = 0, interruptions = 0, unknown = 0
        let watcher = ClipboardWatcher(board: board, queue: queue, origin: { .init(bundle: nil, name: nil) },
            fullscreen: { false }, secureInput: { secure }, access: { _ in .allowed }, ocr: { _ in "" },
            schedule: { _, task in timers.append(task) }, transferRead: { tasks.append($0) }) { event in
            lock.withLock {
                if case .captured = event { delivered += 1 }
                if case .cancelled = event { cancellations += 1 }
                if case .interrupted = event { interruptions += 1 }
                if case .skipped(.unknownOrigin, nil) = event { unknown += 1 }
            }
        }
        queue.sync { watcher.options.paused = false; watcher.poll() }
        func remote(_ value: String) throws {
            try write(board, [[("public.utf8-plain-text", text(value)), ("com.apple.is-remote-clipboard", Data())]])
            queue.sync { watcher.poll(); timers.removeLast()() }
        }
        try remote("first")
        // A decision made before the remote read does not survive Secure Input.
        queue.sync { secure = true }
        tasks.removeFirst()()
        queue.sync {}
        queue.sync { secure = false }
        try remote("temporary pause")
        queue.sync { secure = true; watcher.poll(); secure = false }
        tasks.removeFirst()()
        queue.sync {}
        try remote("second")
        // A newer local provider must not be touched by an old remote read.
        let newer = Provider("local")
        try lazy(board, newer)
        tasks.removeFirst()()
        queue.sync {}
        try check(newer.requests == 0)
        // Stalled work cannot queue unlimited readers or hold up a local copy.
        try remote("stalled")
        try remote("also waiting")
        try check(tasks.count == 1 && timers.isEmpty)
        try write(board, [[("public.utf8-plain-text", text("local"))]])
        queue.sync { watcher.poll() }
        try remote("superseded by copy")
        queue.sync { watcher.own(board.clearContents()) }
        try remote("superseded by paste")
        queue.sync { watcher.pasting { change in change(.own(board.clearContents())) } }
        try remote("keep newest")
        tasks.removeFirst()()
        queue.sync {}
        try check(tasks.count == 1)
        tasks.removeFirst()()
        queue.sync {}
        try remote("paused")
        queue.sync { watcher.options.paused = true; watcher.options.paused = false }
        tasks.removeFirst()()
        queue.sync {
            watcher.options.denied = ["test.denied"]
            board.clearContents()
            watcher.poll()
        }
        try check(tasks.isEmpty && timers.isEmpty)
        try check(watcher.drain(within: .seconds(2)))
        try check(lock.withLock { unknown == 0 && delivered == 3 && cancellations == 6 && interruptions == 1 })
    }

    private static func auditTests() throws {
        let board = board()
        var reports = [[String: Any]](), problems = [String](), attempts = 0
        let io = MacIO(board: board, agent: { $0 }, capture: { _ in }, agentProblem: { problems.append($0) },
                       audit: { reports.append($0); if reports.count == 2 { throw Check(line: #line) } })
        let id = UUID().uuidString
        for read in [true, false] {
            let client = try io.attempt(auditID: id) {
                attempts += 1
                return Paste.Outcome(status: .restored, delivered: read)
            }
            try check(client["auditId"] == nil && reports.last?["auditId"] as? String == id)
            try check(reports.last?["outcome"] as? String == (read ? "delivered" : "not_requested"))
        }
        let refused = try io.attempt(auditID: id) { throw Paste.Abort(.targetMismatch, "not for audit") }
        try check(refused["status"] as? String == "aborted" && reports.last?["code"] as? String == "target_mismatch")
        do {
            _ = try io.attempt(auditID: id) { throw Paste.Abort(.disconnected, "disconnected") }
            throw Check(line: #line)
        } catch AgentSocket.Failure.connection {}
        try check(attempts == 2 && problems.count == 1 && reports.count == 4 && reports.last?.count == 4)
    }

    static func main() {
        OCR.runHelperIfNeeded()
        readerIfNeeded()
        defer { boards.forEach { $0.releaseGlobally() } }
        do {
            let directory = try socketDirectory(among: Array(CommandLine.arguments.dropFirst()))
            try heldConnections(directory.deletingLastPathComponent().appendingPathComponent("held"))
            try auditTests()
            try snapshotGeneration()
            try snapshotTests()
            try remoteInterleavings()
            try pasteTests()
            try concealedCopyTests()
            try contentTests()
            try keyTests()
            try targetTests()
            try imageTests()
            try watcherProtection()
            try watcherTests()
            try socketTests(directory)
            print("Snapshots, paste delivery and restore, content formats, paste keys, targets, images, OCR helper, capture and IPC passed.")
        } catch {
            print("IO test failed:", error)
            exit(1)
        }
    }
}
#endif
