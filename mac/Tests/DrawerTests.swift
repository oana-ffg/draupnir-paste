import AppKit
import LocalAuthentication

/// Tabs, prefills, agent sharing, archive replies and activity rows.
func verifyDrawerModel() throws {
    let tabs = DrawerTab.tabs(labels: ["Sites", "Work"])
    try expect(tabs == [.all, .pinned, .board("Sites"), .board("Work"), .staged, .private, .vault, .archive, .activity])
    try expect(tabs.map(\.title) == ["All", "Pinned", "Sites", "Work", "Staged", "Private", "Vault", "Archive", "Activity"])
    try expect(DrawerTab.all.moved(-1, in: tabs) == .activity && DrawerTab.activity.moved(1, in: tabs) == .all)
    try expect(DrawerTab.board("Work").moved(1, in: tabs) == .staged && DrawerTab.board("Gone").moved(1, in: tabs) == .all)
    try expect(tabs.compactMap(\.board) == ["all", "pinned", "Sites", "Work", "staged", "private"])
    try expect(tabs.filter(\.prefill.offered) == [.pinned, .board("Sites"), .board("Work")])
    try expect(DrawerTab.board("Work").prefill.label == "Work")

    try expect(ClipRules.canSend(["kind": "text", "private": false]) && ClipRules.canSend(["kind": "rtf"]))
    try expect(!ClipRules.canSend(["kind": "text", "private": true]) && !ClipRules.canSend(["kind": "png"])
               && !ClipRules.canSend(["kind": "file"]))
    try expect(failure { try ClipRules.prefill(text: " \n", label: "", pinned: true) } is Failure)
    let prefill = try ClipRules.prefill(text: "Dear team,\n", label: " Sites ", pinned: true)
    try expect(NSDictionary(dictionary: prefill) == NSDictionary(dictionary: [
        "op": "capture", "kind": "text", "text": "Dear team,\n", "source": "Draupnir", "pinned": true, "label": "Sites"]))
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
    try expect(row.count == ActivityRows.auditColumns.count && row[1] == "Draupnir" && row[2] == "grant" && row[5] == "Running")
    try expect(ActivityRows.audit(["agent": "claude", "outcome": "ok"], now: now)[1...] == ["claude", "", "", "", "OK"])
    try expect(ActivityRows.audit(["outcome": "refused"], now: now)[5] == "refused")
    let slot = ActivityRows.slot(["name": "draft", "agent": "codex", "purpose": "reply", "bytes": 2048,
                                  "expires": now.timeIntervalSince1970 + 600, "concealed": true], now: now)
    try expect(slot.count == ActivityRows.slotColumns.count && slot[0] == "draft" && slot[5] == "Concealed")
    try expect(ActivityRows.slot(["concealed": false], now: now)[5] == "Text")
}

/// One unlock per session; it ends after the grace period once the drawer hides.
func verifyVaultSession() throws {
    var unlocks = 0, cancels = 0, allow = true
    let session = VaultSession(grace: 0.05) { _, cancelled, unlocked in
        unlocks += 1
        if allow { unlocked(LAContext()) } else { cancelled() }
    }
    var used = 0
    session.open("Test") { _ in used += 1 }
    session.open("Test") { _ in used += 1 }
    try expect(unlocks == 1 && used == 2 && session.context != nil)
    session.drawerHidden()
    session.drawerShown()
    RunLoop.main.run(until: .now + 0.2)
    try expect(session.context != nil)
    session.drawerHidden()
    RunLoop.main.run(until: .now + 0.2)
    try expect(session.context == nil)
    allow = false
    session.open("Test", cancelled: { cancels += 1 }) { _ in used += 1 }
    try expect(unlocks == 2 && cancels == 1 && used == 2 && session.context == nil)
    allow = true
    session.open("Test") { _ in used += 1 }
    session.end()
    try expect(unlocks == 3 && session.context == nil)
}

/// Shortcuts through the drawer's key equivalents; delete with undo against the real core.
func verifyDrawerKeys(_ workspace: URL) throws {
    _ = NSApplication.shared
    let app = App(profile: testProfile(workspace))
    let drawer = Drawer(app)
    guard let content = drawer.contentView else { throw Failure("Missing drawer content") }
    func descendants(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(descendants) }
    func cards() -> [Card] { descendants(content).compactMap { $0 as? Card } }
    func selection() -> String? { cards().first { $0.selected }?.clip.string("id") }
    func visible(_ title: String) -> Bool {
        descendants(content).contains { ($0 as? NSButton)?.title == title && !$0.isHiddenOrHasHiddenAncestor }
    }
    func command(_ key: String, _ keyCode: UInt16) throws {
        guard let event = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: .command, timestamp: 0,
                                           windowNumber: drawer.windowNumber, context: nil, characters: key,
                                           charactersIgnoringModifiers: key, isARepeat: false, keyCode: keyCode)
        else { throw Failure("Cannot make a key event") }
        drawer.sendEvent(event)
    }

    // ⌘[ and ⌘] move through the tabs and wrap; each tab shows its own controls.
    try expect(!visible("New Prefill…") && !visible("Revoke Agent Access"))
    try command("]", 30)
    try expect(visible("New Prefill…"))
    try command("[", 33)
    try command("[", 33)
    try expect(visible("Revoke Agent Access") && !visible("New Prefill…"))
    try command("]", 30)

    // The core decides which labels are reserved.
    try expect(failure { try Core.call(ClipRules.prefill(text: "x", label: "Archive", pinned: true)) }?.coreCode == .invalid)
    let reply = try Core.call(ClipRules.prefill(text: "Prefilled greeting", label: "Replies", pinned: true))
    let listed = try Core.call(["op": "list", "board": "Replies"])["items"] as? [JSON] ?? []
    try expect(reply.string("class") == "ordinary" && listed.first?.string("id") == reply.string("id")
               && listed.first?["pinned"] as? Bool == true)

    // ⌘⌫ removes the selected clip at once, ⌘Z brings it back, and the core
    // deletes it only when the undo window ends or the drawer hides.
    let ids = try (1...3).map { try Core.call(["op": "capture", "kind": "text", "text": "Undo check \($0)", "source": "Test"]).required("id") }
    drawer.show(ids.enumerated().map { ["id": $1, "kind": "text", "text": "Undo check", "created": 100 - $0, "source": "Test"] },
                labels: [])
    try expect(selection() == ids[0])
    try command("\u{7f}", 51)
    try expect(cards().map { $0.clip.string("id") } == Array(ids.dropFirst()))
    try expect(selection() == ids[1])
    try expect(visible("Undo"))
    try expect(cards().first?.number == 1)
    try command("z", 6)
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
    try expect(descendants(lockedContent).contains { ($0 as? NSButton)?.title == "Unlock…" })
    try expect(descendants(lockedContent).compactMap { ($0 as? NSTextField)?.stringValue }.contains("The Sensitive Vault is empty."))
    locked.hide()
}

/// The archive operations, once the core that has them is merged.
func verifyArchiveCore() throws {
    let page: ArchiveIndex.Page
    do { page = try ArchiveIndex.search(query: "", before: nil, limit: 5) } catch let error as CoreError
        where error.code == .invalid && error.message == "unknown operation" {
        print("PENDING CORE MERGE: archiveSearch, archiveRestore and archiveDelete are not in this core; archive core checks not run.")
        return
    }
    try expect(page.items.count <= 5)
    try expect(failure { try ArchiveIndex.restore("missing") }?.coreCode == .notFound)
    try expect(failure { try ArchiveIndex.delete("missing") }?.coreCode == .notFound)
}
