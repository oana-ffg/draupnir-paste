import AppKit
import Carbon
import LocalAuthentication

/// Tabs, prefills, agent sharing, archive replies and activity rows.
func verifyDrawerModel() throws {
    let action = PasteIntent(id: "other", mode: "strip", target: "Editor#1", concealed: true)
    let warned = PasteWarning(intent: action, generation: 1, reason: .protected)
    try expect(warned.accepts(action, ClipboardSnapshot(changeCount: 1, contents: .failure(.protected))))
    try expect(!warned.accepts(action, ClipboardSnapshot(changeCount: 2, contents: .failure(.protected))))
    try expect(!warned.accepts(action, ClipboardSnapshot(changeCount: 1, contents: .failure(.promise))))
    for different in [PasteIntent(id: "other", mode: "plain", target: "Editor#1", concealed: true),
                      PasteIntent(id: "other", mode: "strip", target: "Editor#2", concealed: true),
                      PasteIntent(id: "current", mode: "strip", target: "Editor#1", concealed: true)] {
        try expect(!warned.accepts(different, ClipboardSnapshot(changeCount: 1, contents: .failure(.protected))))
    }
    let tabs = DrawerTab.tabs(labels: ["Sites", "Work"])
    try expect(tabs == [.all, .pinned, .board("Sites"), .board("Work"), .staged, .private, .vault, .archive, .activity])
    try expect(tabs.map(\.title) == ["All", "Pinned", "• Sites", "• Work", "Staged", "Private", "Vault", "Archive", "Activity"])
    try expect(DrawerTab.all.moved(-1, in: tabs) == .activity && DrawerTab.activity.moved(1, in: tabs) == .all)
    try expect(DrawerTab.board("Work").moved(1, in: tabs) == .staged && DrawerTab.board("Gone").moved(1, in: tabs) == .all)
    try expect(tabs.compactMap(\.board) == ["all", "pinned", "all", "all", "staged", "private"])
    try expect(tabs.filter(\.prefill.offered) == [.pinned, .board("Sites"), .board("Work")])
    try expect(DrawerTab.board("Work").prefill.label == "Work")

    // The loading row of a sync catch-up: before the first clip it may still bring, in the tabs sync fills (not Private).
    let day: [JSON] = [["id": "a", "created": 300], ["id": "b", "created": 200], ["id": "c", "created": 200], ["id": "d", "created": 100]]
    let started = SyncReport.Loading(until: nil), filling = SyncReport.Loading(until: 200)
    try expect(tabs.map { LoadingRow.position(started, tab: $0, items: day, more: true) } == [0, 0, 0, 0, 0, nil, nil, nil, nil])
    try expect(LoadingRow.position(nil, tab: .all, items: day, more: false) == nil)
    try expect(LoadingRow.position(started, tab: .all, items: [], more: false) == 0)
    try expect(LoadingRow.position(filling, tab: .staged, items: day, more: true) == 1)
    try expect(LoadingRow.position(SyncReport.Loading(until: 50), tab: .all, items: day, more: false) == 4)
    try expect(LoadingRow.position(SyncReport.Loading(until: 50), tab: .all, items: day, more: true) == nil)
    try expect(LoadingRow.position(SyncReport.Loading(until: 50), tab: .all, items: [], more: false) == 0)

    // A page loaded again keeps the cards above the row as shown and fills in below the lowest of them.
    func ids(_ items: [JSON]) -> [String] { items.map { $0.string("id") } }
    let below: JSON = ["id": "below", "created": 150], top: JSON = ["id": "top", "created": 400]
    let late: JSON = ["id": "late", "created": 250]
    // Arrivals below the row fill in.
    try expect(ids(LoadingRow.splice([day[0], below] + day[1...], into: day, kept: 1)) == ["a", "below", "b", "c", "d"])
    // Top arrivals and late items between kept cards wait; what lies below still fills in.
    try expect(ids(LoadingRow.splice([top, day[0], late, day[1], below, day[2], day[3]], into: day, kept: 2))
               == ["a", "b", "below", "c", "d"])
    // A kept card that is gone stays as shown; the lowest kept card still listed places the rest.
    try expect(ids(LoadingRow.splice([top, day[0], below, day[2], day[3]], into: day, kept: 2)) == ["a", "b", "below", "c", "d"])
    // With the row first, nothing is kept and the whole page fills in.
    try expect(ids(LoadingRow.splice([top] + day, into: day, kept: 0)) == ["top", "a", "b", "c", "d"])
    // When the page holds none of the kept cards, everything it lists comes below them.
    try expect(ids(LoadingRow.splice([below], into: day, kept: 2)) == ["a", "b", "below"])
    // Nothing changed: the same page.
    try expect((LoadingRow.splice(day, into: day, kept: 2) as NSArray).isEqual(to: day))
    // A kept card listed again lower down never shows twice.
    try expect(ids(LoadingRow.splice([day[1], day[0], below], into: day, kept: 2)) == ["a", "b", "below"])
    // A kept card copied again moves to the top: what arrived above the lowest kept card waits with it.
    try expect(ids(LoadingRow.splice([day[1], top, day[0], below], into: day, kept: 2)) == ["a", "b", "below"])

    for pinned in [false, true] {
        let clip: JSON = ["id": "clip-1", "label": "Sites", "pinned": pinned, "text": "synthetic", "data": "bytes"]
        let sources = tabs.filter { LabelDrag(clip, from: $0) != nil }
        try expect(sources == [.all, .pinned, .board("Sites"), .board("Work"), .staged])
        guard let drag = LabelDrag(clip, from: .all) else { throw Failure("Missing drag") }
        let fields = Mirror(reflecting: drag).children
        try expect(fields.count == 1 && fields.first?.value as? String == "clip-1")
        try expect(tabs.filter { drag.request(for: clip, onto: $0) != nil } == [.board("Work")])
        let edit = drag.request(for: clip, onto: .board("Work")) ?? [:]
        try expect(NSDictionary(dictionary: edit) == NSDictionary(dictionary: [
            "op": "edit", "id": "clip-1", "label": "Work", "pinned": pinned]))
        try expect(drag.request(for: ["id": "other"], onto: .board("Work")) == nil)
        try expect(drag.request(for: clip, onto: .board("Pinned"))?.string("label") == "Pinned")
    }
    try expect(LabelDrag(["id": "masked", "private": true], from: .all) == nil)
    try expect(LabelDrag([:], from: .all) == nil)

    try expect(ClipRules.canSend(["grantable": true]) && !ClipRules.canSend(["kind": "text", "grantable": false]))
    try expect(!ClipRules.canSend(["kind": "text", "private": true]) && !ClipRules.canSend(["kind": "png"])
               && !ClipRules.canSend(["kind": "file"]))
    try expect(failure { try ClipRules.prefill(text: " \n", label: "", pinned: true) } is Failure)
    let prefill = try ClipRules.prefill(text: "Dear team,\n", label: " Sites ", pinned: true)
    try expect(NSDictionary(dictionary: prefill) == NSDictionary(dictionary: [
        "op": "capture", "kind": "text", "text": "Dear team,\n", "source": "Draupnir", "pinned": true, "label": "Sites"]))
    try expect(!ClipRules.canSend(["kind": "text"]))
    try expect(try ClipRules.prefill(text: "x", label: "", pinned: false)["label"] == nil)

    let page = try ArchiveIndex.page(["items": [["id": "a"], ["id": "b"], ["id": "c"]],
                                      "problems": [["code": "storage_unavailable", "message": "core text"],
                                                   ["code": "archive_indexing", "message": "Indexing older files."]]], limit: 2)
    try expect(page.items.map { $0.string("id") } == ["a", "b"] && page.more)
    try expect(page.notes == ["Archive storage is not connected. Restoring waits until it is.", "Indexing older files."])
    try expect(try !ArchiveIndex.page(["items": [], "problems": []], limit: 2).more)
    for broken: JSON in [["items": []], ["problems": []], ["items": [["kind": "text"]], "problems": []]] {
        try expect(failure { try ArchiveIndex.page(broken, limit: 2) }?.localizedDescription == "Invalid archive reply")
    }

    let now = Date(timeIntervalSince1970: 1_800_000_000)
    let row = ActivityRows.audit(["created": now.timeIntervalSince1970 - 120, "op": "grant", "agent": "",
                                  "purpose": "", "item": "abc", "outcome": ""], now: now)
    let denied = ActivityRows.audit(["op": "paste-once", "outcome": "ok", "delivery": "refused", "code": "expired"], now: now)
    try expect(denied.last?.contains("expired") == true)
    try expect(row.count == ActivityRows.auditColumns.count && row[1] == "Draupnir" && row[2] == "grant" && row[5] == "Running")
    try expect(ActivityRows.audit(["agent": "claude", "outcome": "ok"], now: now)[1...] == ["claude", "", "", "", "OK"])
    try expect(ActivityRows.audit(["outcome": "refused"], now: now)[5] == "refused")
    let slot = ActivityRows.slot(["name": "draft", "agent": "codex", "purpose": "reply", "bytes": 2048,
                                  "expires": now.timeIntervalSince1970 + 600], now: now)
    try expect(slot.count == ActivityRows.slotColumns.count && slot[0] == "draft" && slot.count == 5 && !slot[4].isEmpty)
}

/// One unlock per session. Only using the vault renews it; it ends after the
/// grace period once the drawer hides, after its lifetime, or when ended, and
/// a late reply to a prompt never opens it again.
func verifyVaultSession() throws {
    var clock = Date(timeIntervalSince1970: 1_800_000_000)
    var replies: [(Bool) -> Void] = [], contexts: [LAContext] = []
    let session = VaultSession(grace: 60, lifetime: 600, now: { clock }) { context, _, done in
        contexts.append(context)
        replies.append(done)
    }
    var used = 0, cancels = 0
    func open() { session.open("Test", cancelled: { cancels += 1 }) { _ in used += 1 } }
    func answer(_ success: Bool) { replies.removeFirst()(success) }

    open()
    try expect(replies.count == 1 && session.context == nil && used == 0)
    answer(true)
    try expect(used == 1 && session.context === contexts[0])
    open()
    try expect(replies.isEmpty && used == 2)

    // Reopening the drawer does not renew the session; using the vault does.
    session.drawerHidden()
    clock += 50
    try expect(session.context != nil)
    open()
    clock += 50
    try expect(session.context != nil && used == 3)
    session.drawerHidden()
    clock += 61
    try expect(session.context == nil)

    // The lifetime bounds a session that is used all the time.
    open()
    answer(true)
    for _ in 0..<10 {
        clock += 59
        open()
    }
    try expect(used == 14 && replies.isEmpty)
    clock += 11
    try expect(session.context == nil)
    open()
    try expect(replies.count == 1)
    answer(true)
    try expect(used == 15 && session.context === contexts.last)

    // A reply that arrives after the session ended, or after the drawer hid, is discarded.
    session.end()
    open()
    session.end()
    answer(true)
    try expect(session.context == nil && used == 15)
    open()
    session.drawerHidden()
    answer(true)
    try expect(session.context == nil && used == 15)
    // Only the latest prompt counts.
    open()
    open()
    answer(true)
    try expect(session.context == nil && used == 15)
    answer(false)
    try expect(cancels == 1 && session.context == nil)
    open()
    answer(true)
    try expect(session.context === contexts.last && used == 16)
    session.end()
    try expect(session.context == nil)
}

/// Shortcuts through the drawer's key equivalents; delete with undo against the real core.
func verifyDrawerKeys(_ workspace: URL) throws {
    _ = NSApplication.shared
    let app = App(profile: testProfile(workspace))
    let oldMenu = NSApp.mainMenu
    app.installEditMenu()
    defer { NSApp.mainMenu = oldMenu }
    let drawer = Drawer(app)
    guard let content = drawer.contentView else { throw Failure("Missing drawer content") }
    func descendants(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(descendants) }
    func cards() -> [Card] { descendants(content).compactMap { $0 as? Card } }
    func selection() -> String? { cards().first { $0.selected }?.clip.string("id") }
    func visible(_ title: String) -> Bool {
        descendants(content).contains { ($0 as? NSButton)?.title == title && !$0.isHiddenOrHasHiddenAncestor }
    }
    func command(_ key: String, _ keyCode: UInt16, repeated: Bool = false, shift: Bool = false) throws {
        guard let event = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: shift ? [.command, .shift] : .command, timestamp: 0,
                                           windowNumber: drawer.windowNumber, context: nil, characters: key,
                                           charactersIgnoringModifiers: key, isARepeat: repeated, keyCode: keyCode)
        else { throw Failure("Cannot make a key event") }
        drawer.sendEvent(event)
    }

    guard let search = descendants(content).compactMap({ $0 as? NSSearchField }).first,
          drawer.makeFirstResponder(search), let editor = search.currentEditor() as? SearchEditor else {
        throw Failure("Missing search field editor")
    }
    var sent: [String?] = [], completed: ((Bool) -> Void)?
    editor.copying = { sent.append($0); completed = $1 }
    editor.string = "swift"
    editor.setSelectedRange(NSRange(location: 1, length: 0))
    editor.cut(nil)
    try expect(sent.isEmpty && editor.string == "swift")
    editor.copy(nil)
    try expect(sent.count == 1 && sent[0] == nil)
    let selected = NSRange(location: 1, length: 2)
    editor.setSelectedRange(selected)
    editor.cut(nil)
    try expect(sent.last == "wi" && editor.string == "swift")
    completed?(false)
    try expect(editor.string == "swift")
    editor.cut(nil)
    editor.insertText("WI", replacementRange: selected)
    editor.insertText("wi", replacementRange: selected)
    editor.setSelectedRange(selected)
    completed?(true)
    try expect(editor.string == "swift")
    editor.cut(nil)
    completed?(true)
    try expect(editor.string == "sft")
    try command("\u{7f}", 51)
    try expect(app.deletions.pending == nil)
    drawer.makeFirstResponder(nil)

    // ⌘[ and ⌘] move through the tabs and wrap; each tab shows its own controls.
    try expect(!visible("New Prefill…") && !visible("Revoke Agent Access"))
    try command("]", 30)
    try expect(visible("New Prefill…"))
    try command("[", 33)
    try command("[", 33)
    try expect(visible("Revoke Agent Access") && !visible("New Prefill…"))
    try command("[", 33)
    // An archive result became stale while the user confirmed deletion.
    // Bind this offscreen drawer to the same change callback as a visible one.
    let change = app.deletions.changed
    var completion: Result<JSON, Error>?
    app.deletions.changed = { [weak drawer] answer in
        if let answer { completion = answer }
        drawer?.deletionsChanged()
    }
    let missing = UUID().uuidString
    drawer.show([["id": missing, "kind": "text", "text": "Stale archive result"]], labels: [])
    try expect(selection() == missing && cards().first?.number == nil)
    drawer.deleteConfirmedArchive(missing)
    try expect(cards().isEmpty && app.deletions.hidden.contains(missing))
    app.deletions.finish()
    try expect(app.problems.entries[.archive]?.first?.code == "not_found" && app.deletions.hidden.isEmpty)
    try expect(failure { try completion?.get() }?.coreCode == .notFound && selection() == missing)
    try command("]", 30)
    try command("]", 30)

    // A peer or retention can remove a history row during Undo. Only a
    // reload is due, with no error or new deletion to sync.
    completion = nil
    let expiring = try Core.call(["op": "capture", "kind": "text", "text": "Expiring row", "source": "Test"]).required("id")
    let remove: JSON = ["op": "delete", "id": expiring]
    app.deletions.delete(id: expiring, request: remove)
    try Core.call(remove)
    app.deletions.finish()
    try expect(try completion?.get().isEmpty == true && app.deletions.hidden.isEmpty)
    try expect(app.problems.entries[.deletion] == nil)
    app.deletions.changed = change

    for name in ["Archive", "private", "Vault", "All", "all", " All "] {
        let added = try Core.call(["op": "capture", "kind": "text", "text": "Board test", "label": name, "source": "Test"])
        let request = DrawerTab.board(name).list(query: "Board", before: nil, limit: 5)
        let found = try Core.call(request)["items"] as? [JSON]
        try expect(found?.map { $0.string("id") } == [added.string("id")])
    }
    let reply = try Core.call(ClipRules.prefill(text: "Prefilled greeting", label: "Replies", pinned: true))
    let listed = try Core.call(["op": "list", "label": "Replies"])["items"] as? [JSON] ?? []
    try expect(listed.first.map(ClipRules.canSend) == true)
    try expect(reply.string("class") == "ordinary" && listed.first?.string("id") == reply.string("id")
               && listed.first?["pinned"] as? Bool == true)

    // Exercise AppKit routing in the offscreen drawer, without a paste target.
    drawer.show(listed, labels: ["Replies", "All"])
    guard let source = cards().first,
          let board = descendants(content).compactMap({ $0 as? NSButton }).first(where: { $0.title == "• All" }),
          let builtin = descendants(content).compactMap({ $0 as? NSButton }).first(where: { $0.title == "All" })
    else { throw Failure("Missing drag source or target") }
    func center(_ view: NSView) -> NSPoint {
        view.convert(NSPoint(x: view.bounds.midX, y: view.bounds.midY), to: content)
    }
    try expect(source.gestureRecognizers.contains { $0 is NSPanGestureRecognizer && $0.delaysPrimaryMouseButtonEvents })
    drawer.dragCard(source, state: .began, at: center(source))
    drawer.dragCard(source, state: .changed, at: center(board))
    try expect(board.layer?.borderWidth == 2 && builtin.layer?.borderWidth != 2)
    drawer.dragCard(source, state: .changed, at: center(builtin))
    try expect(board.layer?.borderWidth == 0 && builtin.layer?.borderWidth != 2)
    drawer.dragCard(source, state: .cancelled, at: center(board))
    drawer.dragCard(source, state: .changed, at: center(board))
    try expect(board.layer?.borderWidth == 0)

    // ⌘⌫ removes the selected clip at once, ⌘Z brings it back, and the core
    // deletes it when the undo window ends, also after the drawer hides.
    let ids = try (1...3).map { try Core.call(["op": "capture", "kind": "text", "text": "Undo check \($0)", "source": "Test"]).required("id") }
    let rows: [JSON] = ids.enumerated().map { ["id": $1, "kind": "text", "text": "Undo check", "created": 100 - $0, "source": "Test"] }
    drawer.show(rows, labels: [])
    try expect(selection() == ids[0])
    search.stringValue = ""
    try expect(drawer.makeFirstResponder(search))
    editor.undoManager?.removeAllActions()
    editor.insertText("hi", replacementRange: NSRange(location: 0, length: 0))
    editor.breakUndoCoalescing()
    try expect(editor.undoManager?.canUndo == true)
    let undoKey = KeyLayout.code(typing: "z", fallback: kVK_ANSI_Z)
    try command("z", undoKey)
    try expect(editor.string.isEmpty)
    try command("Z", undoKey, shift: true)
    try expect(editor.string == "hi")
    editor.insertText("", replacementRange: NSRange(location: 0, length: 2))
    editor.breakUndoCoalescing()
    try expect(editor.string.isEmpty && editor.undoManager?.canUndo == true)
    drawer.show(rows, labels: []) // Results for the cleared search have arrived.
    try command("\u{7f}", 51, repeated: true)
    try expect(app.deletions.pending == nil)
    try command("\u{7f}", 51)
    try expect(cards().map { $0.clip.string("id") } == Array(ids.dropFirst()))
    try expect(selection() == ids[1])
    try expect(visible("Undo"))
    try expect(cards().first?.number == 1)
    // The more recent clip deletion can be undone without leaving the cleared field.
    try command("z", undoKey)
    try expect(app.deletions.pending == nil && editor.string.isEmpty)
    try command("\u{7f}", 51)
    try expect(app.deletions.pending?.id == ids[0])
    // On a Cyrillic layout the key for Command-Z can produce я. While
    // typing, undo and redo must leave the pending clip deletion alone.
    editor.undoManager?.removeAllActions()
    editor.insertText("query", replacementRange: NSRange(location: 0, length: 0))
    editor.breakUndoCoalescing()
    try expect(drawer.firstResponder === editor && editor.string == "query" && editor.undoManager?.canUndo == true)
    try command("я", undoKey)
    guard editor.string.isEmpty, app.deletions.pending?.id == ids[0] else {
        throw Failure("Cyrillic Undo cleared text: \(editor.string.isEmpty), kept deletion: \(app.deletions.pending != nil)")
    }
    try command("Я", undoKey, shift: true)
    try expect(editor.string == "query" && app.deletions.pending?.id == ids[0])
    try command("я", undoKey)
    try expect(editor.string.isEmpty && app.deletions.pending?.id == ids[0])
    try command("я", undoKey)
    try expect(app.deletions.pending == nil && editor.string.isEmpty)
    try expect(drawer.makeFirstResponder(nil))
    try expect(cards().count == 3 && selection() == ids[0] && !visible("Undo"))
    try expect(try Core.call(["op": "get", "id": ids[0]]).item().string("id") == ids[0])
    try command("\u{7f}", 51)
    drawer.hide()
    let deadline = Date.now + 10
    func gone() -> Bool { failure { try Core.call(["op": "get", "id": ids[0]]) }?.coreCode == .notFound }
    while !gone() && Date.now < deadline { RunLoop.main.run(until: .now + 0.05) }
    try expect(gone() && failure { try Core.call(["op": "get", "id": ids[1]]) } == nil)

    // The vault without a session shows how many entries it holds and offers to unlock.
    let locked = Drawer(app)
    locked.show([], labels: [], locked: true)
    guard let lockedContent = locked.contentView else { throw Failure("Missing drawer content") }
    let lengths = descendants(lockedContent).compactMap { $0 as? NSPopUpButton }.first { $0.titleOfSelectedItem == "24" }
    try expect(lengths?.itemTitles == (12...128).map(String.init))
    try expect(descendants(lockedContent).contains { ($0 as? NSButton)?.title == "Unlock…" })
    try expect(descendants(lockedContent).compactMap { ($0 as? NSTextField)?.stringValue }.contains("The Sensitive Vault is empty."))
    locked.hide()
}

func verifyArchiveCore() throws {
    let page = try ArchiveIndex.search(query: "", before: nil, limit: 5)
    try expect(page.items.count <= 5)
    try expect(failure { try ArchiveIndex.restore("missing") }?.coreCode == .notFound)
    try expect(failure { try Core.call(ArchiveIndex.deleteRequest("missing")) }?.coreCode == .notFound)
}

/// Deletions stay hidden until the core answers, survive the drawer, come
/// back when they fail, and are all done before Draupnir quits (AR-M12).
func verifyDeletions() throws {
    var queued: [(JSON, (Result<JSON, Error>) -> Void)] = []
    var changes = 0
    let deletions = Deletions(undoWindow: 3600, perform: { queued.append(($0, $1)) }, drain: {
        for (request, done) in queued { done(request.string("id") == "b" ? .failure(Failure("Synthetic failure")) : .success(["problems": [["code": "storage_unavailable", "message": "Cleanup pending"]]])) }
        queued = []
    })
    deletions.changed = { _ in changes += 1 }
    deletions.delete(id: "a", request: ["op": "delete", "id": "a"])
    try expect(deletions.hidden == ["a"] && deletions.pending?.id == "a" && queued.isEmpty)
    deletions.undo()
    try expect(deletions.hidden.isEmpty && deletions.pending == nil)
    // A second deletion sends the first; both stay hidden until the core answers.
    deletions.delete(id: "a", request: ["op": "delete", "id": "a"])
    deletions.delete(id: "b", request: ["op": "delete", "id": "b"])
    try expect(deletions.hidden == ["a", "b"] && queued.map { $0.0.string("id") } == ["a"])
    var answers: [Result<JSON, Error>] = []
    deletions.changed = { if let answer = $0 { answers.append(answer) } }
    // Quitting consumes each result once, including cleanup reports.
    deletions.finish()
    try expect(answers.count == 2 && deletions.hidden.isEmpty && queued.isEmpty && changes >= 4)
    try expect(try Problems.parse(answers[0].get()).first?.code == "storage_unavailable")
    try expect(failure { try answers[1].get() }?.localizedDescription == "Synthetic failure")
    deletions.finish()
    try expect(answers.count == 2)

    let now = Date(timeIntervalSince1970: 1_800_000_000)
    var pages = 0
    let item = try LatestItem.first(excluding: ["hidden"], limit: 2) { request in
        pages += 1
        if let before = request["before"] as? JSON {
            try expect(before.string("id") == "hidden")
            return ["items": [["id": "safe", "private": false]]]
        }
        return ["items": [["id": "private", "private": true], ["id": "hidden", "private": false, "created": 3]]]
    }
    try expect(item?.string("id") == "safe" && pages == 2)
    try expect(LatestItem.describe(["kind": "png", "created": now.timeIntervalSince1970], now: now).hasPrefix("Image, copied "))
}

func verifyLock(_ workspace: URL) throws {
    let app = App(profile: testProfile(workspace))
    let board = app.profile.pasteboard
    var result: Result<Void, Error>?
    app.io.copy(item: ["kind": "text", "text": "synthetic"], concealed: true) { result = $0 }
    try waitFor { result != nil }
    try result?.get()
    try expect(board.types?.contains(.concealed) == true)
    func archiveSearch(after approve: (LAContext) -> Void) throws -> JSON {
        approve(LAContext())
        var finished = false
        Core.background({ () }, then: { _ in finished = true })
        try waitFor { finished }
        let query: JSON = ["op": "archive.search", "agent": "test", "query": "synthetic",
                           "requestId": UUID().uuidString, "deadline": Int((Date.now.timeIntervalSince1970 + 5) * 1000)]
        let data = Core.agent(try JSONSerialization.data(withJSONObject: query))
        guard let reply = try JSONSerialization.jsonObject(with: data) as? JSON else { throw Failure("Invalid agent reply") }
        return reply
    }
    let pending = app.archiveApproval()
    app.lock()
    try expect(app.paused && !app.profile.preferences.bool(.paused))
    app.lock(Notification(name: NSWorkspace.willSleepNotification))
    app.resume(Notification(name: NSWorkspace.didWakeNotification))
    try expect(app.paused)
    app.resume(Notification(name: Notification.Name("com.apple.screenIsUnlocked")))
    try expect(!app.paused)
    app.lock()
    app.togglePause()
    try expect(!app.paused && !app.profile.preferences.bool(.paused))
    try expect(board.pasteboardItems?.isEmpty == true)
    try expect(try archiveSearch(after: pending).string("code") == "refused")
    try expect(try archiveSearch(after: app.archiveApproval())["ok"] as? Bool == true)
    try Core.call(["op": "revokeGrants"])
    result = nil
    app.io.copy(item: ["kind": "text", "text": "expired"], concealed: true, expires: .distantPast) { result = $0 }
    try waitFor { result != nil }
    guard case .failure = result else { throw Failure("Copied an expired code") }
    try expect(board.pasteboardItems?.isEmpty == true)
    try expect(App.captureStatus(paused: false, secureInput: true) != App.captureStatus(paused: false, secureInput: false))
}
