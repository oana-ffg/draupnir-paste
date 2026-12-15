import AppKit
import LocalAuthentication

final class Drawer: NSPanel, NSSearchFieldDelegate, NSWindowDelegate {
    private unowned let app: App
    private let search = NSSearchField()
    private let strip = row([])
    private let tabs = row([], spacing: 6)
    private let scroller = NSScrollView()
    private let footer = label("", 12, .muted)
    private let length = NSPopUpButton()
    private let passwordBar = row([])
    private var targetWindow: String?
    private var board = "all"
    private var clips: [JSON] = []
    private var cards: [Card] { strip.arrangedSubviews.compactMap { $0 as? Card } }
    private var selected = 0, generation = 0
    private let pageSize = 40
    /// `before` anchors of the pages above the current one (keyset paging).
    private var anchors: [JSON] = []
    private var canAdvance = false
    private var vaultContext: LAContext?
    private var modal = false
    /// The clip the user was told cannot be pasted without losing the clipboard.
    private var unrestorableConfirmed: String?
    private var timeout: Timer?
    private var searchTask: DispatchWorkItem?
    private lazy var pause = ActionButton("Pause") { [weak self] in self?.app.togglePause() }
    private var protected: Bool { board == "vault" }
    private var activity: Bool { board == "activity" || board == "slots" }
    override var canBecomeKey: Bool { true }

    init(_ app: App) {
        self.app = app
        super.init(contentRect: NSRect(x: 0, y: 0, width: 1100, height: 324),
                   styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        isReleasedWhenClosed = false
        delegate = self
        level = .floating
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
        hidesOnDeactivate = false
        isOpaque = false
        hasShadow = true
        backgroundColor = .clear
        appearance = NSAppearance(named: .darkAqua)
        sharingType = .none
        let box = NSView()
        contentView = box
        box.wantsLayer = true
        box.layer?.cornerRadius = 18
        box.layer?.backgroundColor = NSColor.midnight.cgColor
        search.placeholderString = "Search clipboard and image text"
        search.delegate = self
        search.controlSize = .large
        search.sendsSearchStringImmediately = true
        search.setContentHuggingPriority(.defaultLow, for: .horizontal)
        let settings = ActionButton("Settings", symbol: "gearshape") { [weak self] in
            guard let self else { return }; self.hide(); self.app.showSettings()
        }
        let header = row([label("◎  Draupnir", 20, .gold, .bold), search, pause, settings])
        length.addItems(withTitles: ["16", "20", "24", "32", "48", "64"])
        length.selectItem(withTitle: "24")
        let generate = ActionButton("Generate password", symbol: "key") { [weak self] in self?.generate() }
        [length, generate, label("Local only • expires after 30 days", 12, .muted)].forEach(passwordBar.addArrangedSubview)
        passwordBar.isHidden = true
        header.insertArrangedSubview(passwordBar, at: 1)
        let tabScroller = NSScrollView()
        for (scroll, stack) in [(tabScroller, tabs), (scroller, strip)] {
            scroll.drawsBackground = false
            scroll.documentView = stack
            scroll.hasHorizontalScroller = true
            scroll.autohidesScrollers = true
            scroll.scrollerStyle = .overlay
            stack.translatesAutoresizingMaskIntoConstraints = false
            stack.leadingAnchor.constraint(equalTo: scroll.contentView.leadingAnchor).isActive = true
            stack.topAnchor.constraint(equalTo: scroll.contentView.topAnchor).isActive = true
        }
        scroller.contentView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(self, selector: #selector(loadImages),
            name: NSView.boundsDidChangeNotification, object: scroller.contentView)
        let previous = ActionButton("‹") { [weak self] in self?.turn(-1) }
        let next = ActionButton("›") { [weak self] in self?.turn(1) }
        let bottom = row([footer, NSView(), previous, next])
        let content = column([header, tabScroller, scroller, bottom], spacing: 9)
        content.translatesAutoresizingMaskIntoConstraints = false
        box.addSubview(content)
        NSLayoutConstraint.activate([
            content.leadingAnchor.constraint(equalTo: box.leadingAnchor, constant: 18),
            content.trailingAnchor.constraint(equalTo: box.trailingAnchor, constant: -18),
            content.centerYAnchor.constraint(equalTo: box.centerYAnchor),
            scroller.heightAnchor.constraint(equalToConstant: 170),
            tabScroller.heightAnchor.constraint(equalToConstant: 32)
        ] + content.arrangedSubviews.map { $0.widthAnchor.constraint(equalTo: content.widthAnchor) })
    }

    func toggle() {
        if isVisible { hide(); return }
        targetWindow = app.io.target()
        let screen = NSScreen.screens.first { $0.frame.contains(NSEvent.mouseLocation) } ?? NSScreen.main
        guard let bounds = screen?.visibleFrame else { return }
        let width = min(bounds.width * 0.94, 1320)
        setFrame(NSRect(x: bounds.midX - width/2, y: bounds.minY + 14, width: width, height: 324), display: false)
        makeKeyAndOrderFront(nil)
        selectBoard("all")
        makeFirstResponder(search)
    }

    func windowDidResignKey(_ notification: Notification) {
        if !modal && isVisible { hide() }
    }

    func hide() {
        generation += 1
        searchTask?.cancel()
        resetVault()
        modal = true
        orderOut(nil)
        clips = []
        strip.arrangedSubviews.forEach { $0.removeFromSuperview() }
        tabs.arrangedSubviews.forEach { $0.removeFromSuperview() }
        search.stringValue = ""
        app.releaseDrawer(self)
    }

    private func resetVault() {
        timeout?.invalidate()
        vaultContext?.invalidate()
        vaultContext = nil
    }

    func updatePause() { pause.title = app.paused ? "Resume" : "Pause" }

    private func selectBoard(_ choice: String) {
        resetVault()
        searchTask?.cancel()
        search.stringValue = ""
        board = choice
        anchors = []
        search.isHidden = protected || activity
        passwordBar.isHidden = !protected
        if protected {
            let context = LAContext()
            context.localizedReason = "Open the Sensitive Vault"
            vaultContext = context
            timeout = Timer.scheduledTimer(withTimeInterval: 60, repeats: false) { [weak self] _ in self?.hide() }
        }
        refresh()
    }

    private func turn(_ step: Int) {
        if step > 0 {
            guard canAdvance, let last = clips.last else { return }
            anchors.append(["created": last["created"] ?? 0, "id": last.string("id")])
        } else {
            guard !anchors.isEmpty else { return }
            anchors.removeLast()
        }
        refresh()
    }

    private func updateTabs(_ labels: [String]) {
        tabs.arrangedSubviews.forEach { $0.removeFromSuperview() }
        let fixed = [("all", "History"), ("pinned", "Pinned"), ("staged", "Staged")]
        let choices = fixed + labels.map { ($0, $0) } + [("vault", "Vault"), ("activity", "Activity"), ("slots", "Slots")]
        for (choice, title) in choices {
            let button = ActionButton(title) { [weak self] in self?.selectBoard(choice) }
            button.isBordered = choice == board
            button.contentTintColor = choice == board ? .gold : .muted
            tabs.addArrangedSubview(button)
        }
    }

    func refresh() {
        guard isVisible else { return }
        generation += 1
        let version = generation, before = anchors.last, limit = pageSize
        let board = board, query = search.stringValue, context = vaultContext
        updatePause()
        footer.stringValue = "Loading…"
        clips = []
        canAdvance = false
        strip.arrangedSubviews.forEach { $0.removeFromSuperview() }
        if context != nil { modal = true }
        Core.background({
            let labels = try Core.call(["op": "boards"])["labels"] as? [String] ?? []
            let reply: JSON
            if let context { reply = try Core.vault("vault", context: context) }
            else if board == "activity" || board == "slots" { reply = try Core.call(["op": board == "activity" ? "audit" : "slots"]) }
            else {
                var request: JSON = ["op": "list", "board": board, "query": query, "limit": limit + 1]
                if let before { request["before"] = before }
                reply = try Core.call(request)
            }
            guard let items = reply["items"] as? [JSON] else { throw Failure("Invalid item list") }
            return (labels, items)
        }) { [weak self] result in
            guard let self, self.generation == version, self.isVisible else { return }
            self.modal = false
            self.makeKeyAndOrderFront(nil)
            do {
                let (labels, items) = try result.get()
                // Vault, audit and slot lists are short and arrive whole.
                let paged = context == nil && !self.activity
                self.canAdvance = paged && items.count > limit
                self.show(paged ? Array(items.prefix(limit)) : items, labels: labels)
            } catch {
                if self.protected { self.resetVault(); self.passwordBar.isHidden = true }
                self.footer.stringValue = error.localizedDescription
            }
        }
    }

    func show(_ items: [JSON], labels: [String]) {
        updateTabs(labels)
        clips = items
        if items.isEmpty {
            strip.addArrangedSubview(label("No items here", 16, .muted))
        }
        for (index, item) in items.enumerated() {
            let card = Card(item, index: index, locked: protected) { [weak self] in
                self?.select(index)
                self?.paste(item)
            }
            if !activity { card.menu = menu(for: item, index: index) }
            strip.addArrangedSubview(card)
        }
        contentView?.layoutSubtreeIfNeeded()
        select(0)
        loadImages()
        let hint: String
        if activity { hint = "Read-only" }
        else if !AXIsProcessTrusted() {
            hint = protected ? "Enable Accessibility in Settings to paste secrets" : "⌘C  Copy     Enable Accessibility in Settings for direct paste"
        } else { hint = "← →  Select     ↩  Paste     ⌘1–9  Quick paste     Right-click for actions" }
        let recent = app.recentStatus.map { "\($0)     " } ?? ""
        footer.stringValue = "\(recent)Page \(anchors.count + 1)     \(hint)     esc  Close"
    }

    @objc private func loadImages() { cards.forEach { $0.updateImage() } }
    private func select(_ index: Int) {
        guard clips.indices.contains(index) else { return }
        selected = index
        let views = cards
        for (i, card) in views.enumerated() { card.selected = i == index }
        if views.indices.contains(index) { strip.scrollToVisible(views[index].frame) }
    }

    /// Fetch a clip's content: the vault entry for the Vault tab, otherwise the history item.
    private func content(of clip: JSON, mode: String, then: @escaping (JSON) -> Void) {
        let id = clip.string("id"), context = vaultContext, version = generation
        // A Secure Enclave prompt may temporarily take focus from the drawer.
        if context != nil { modal = true }
        Core.background({
            if let context { return try Core.vault("reveal", id: id, context: context).item() }
            return try Core.call(["op": "get", "id": id, "mode": mode]).item()
        }) { [weak self] result in
            guard let self, version == self.generation, self.isVisible else { return }
            self.modal = false
            do { then(try result.get()) } catch { self.footer.stringValue = error.localizedDescription }
        }
    }

    /// Vault entries and possible secrets are copied concealed and cleared after a minute.
    private func concealed(_ clip: JSON) -> Bool { protected || clip["private"] as? Bool == true }

    private func copy(_ clip: JSON) {
        guard !activity, !modal, !protected || vaultContext != nil else { return }
        let concealed = concealed(clip)
        content(of: clip, mode: "original") { [weak self] item in
            self?.app.io.copy(item: item, concealed: concealed) { [weak self] copied in
                switch copied {
                case .success:
                    if concealed { self?.app.status("Copied. The clipboard clears in a minute.") }
                    self?.hide()
                case .failure(let error): self?.footer.stringValue = error.localizedDescription
                }
            }
        }
    }

    /// Paste into the window that was in front when the drawer opened. The
    /// clipboard is checked first, while the drawer is still up: when it holds
    /// something that cannot be put back, the drawer says so and a second ↩
    /// pastes anyway. Nothing in this path is modal, because a modal window
    /// would take the focus from the target.
    private func paste(_ clip: JSON, mode: String = "original") {
        guard !activity, !modal, !protected || vaultContext != nil else { return }
        guard let destination = targetWindow else {
            footer.stringValue = "No target window. Focus a text field and reopen Draupnir."
            return
        }
        let id = clip.string("id"), version = generation, concealed = concealed(clip)
        let confirmed = unrestorableConfirmed == id
        app.io.preflight { [weak self] snapshot in
            guard let self, version == self.generation, self.isVisible else { return }
            if let reason = snapshot.unrestorable, !confirmed {
                self.unrestorableConfirmed = id
                self.footer.stringValue = "The clipboard holds \(reason.explanation), which cannot be put back. "
                    + (concealed ? "Press ↩ again to paste; the clipboard is cleared afterwards."
                                 : "Press ↩ again to paste and keep this clip on the clipboard.")
                return
            }
            self.unrestorableConfirmed = nil
            self.content(of: clip, mode: mode) { [weak self] item in
                guard let self else { return }
                self.hide()
                self.app.io.paste(item: item, target: destination, concealed: concealed, prepared: snapshot,
                                  allowUnrestorable: snapshot.unrestorable != nil) { [weak app = self.app] result in
                    app?.pasted(result)
                }
            }
        }
    }

    private func generate() {
        guard vaultContext != nil else { return }
        app.change(["op": "generate", "length": Int(length.titleOfSelectedItem ?? "") ?? 24])
    }

    private func menu(for item: JSON, index: Int) -> NSMenu {
        let menu = NSMenu(), id = item.string("id")
        menu.addItem(ActionItem(protected ? "Paste here" : "Paste original") { [weak self] in self?.paste(item) })
        if protected {
            menu.addItem(ActionItem("Copy, clear after a minute    ⌘C") { [weak self] in self?.copy(item) })
            if item.string("kind") != "password" {
                menu.addItem(ActionItem("Not a secret → Move to history…") { [weak self] in
                    guard let self, let context = self.vaultContext else { return }
                    self.modal = true
                    guard confirm("Move this to regular history?", "It may become available to agents, sync and archives.", action: "Move") else {
                        self.modal = false
                        return
                    }
                    Core.background({ try Core.vault("rescue", id: id, context: context) }) { [weak self, weak app = self.app] result in
                        if self?.vaultContext === context { self?.modal = false }
                        app?.changed(result)
                    }
                })
            }
        } else {
            menu.addItem(ActionItem("Copy to this Mac    ⌘C") { [weak self] in self?.copy(item) })
            menu.addItem(ActionItem("Paste literal plain text") { [weak self] in self?.paste(item, mode: "plain") })
            menu.addItem(ActionItem("Strip Markdown / HTML") { [weak self] in self?.paste(item, mode: "strip") })
            menu.addItem(.separator())
            menu.addItem(ActionItem("Pin or label…") { [weak self] in self?.edit(item) })
            menu.addItem(ActionItem("Send to agent for 15 minutes") { [weak self] in
                self?.app.change(["op": "grant", "id": id])
            })
        }
        menu.addItem(ActionItem("Delete…") { [weak self] in self?.delete(item) })
        return menu
    }

    private func edit(_ item: JSON) {
        modal = true
        defer { modal = false }
        let field = NSTextField(string: item.string("label"))
        field.placeholderString = "Pinboard label"
        field.widthAnchor.constraint(equalToConstant: 280).isActive = true
        let pinned = NSButton(checkboxWithTitle: "Pin indefinitely", target: nil, action: nil)
        pinned.state = item["pinned"] as? Bool == true ? .on : .off
        let accessory = column([field, pinned])
        accessory.setFrameSize(accessory.fittingSize)
        guard confirm("Pin or label", "Labeled clips are retained indefinitely.", action: "Save", accessory: accessory) else { return }
        let value = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !["all", "pinned", "staged", "vault", "activity", "slots"].contains(value.lowercased()) else {
            footer.stringValue = "That label is reserved. Choose another."
            return
        }
        let request: JSON = ["op": "edit", "id": item.string("id"), "pinned": pinned.state == .on, "label": value]
        hide()
        authenticate("Edit this pinboard") { [weak app] _ in app?.change(request) }
    }

    private func delete(_ item: JSON) {
        modal = true
        defer { modal = false }
        guard confirm("Delete this item?", "Manual deletion bypasses archival.", action: "Delete") else { return }
        app.change(["op": protected ? "forget" : "delete", "id": item.string("id")])
    }

    func controlTextDidChange(_ obj: Notification) {
        searchTask?.cancel()
        anchors = []
        let task = DispatchWorkItem { [weak self] in self?.refresh() }
        searchTask = task
        DispatchQueue.main.asyncAfter(deadline: .now()+0.12, execute: task)
    }

    override func sendEvent(_ event: NSEvent) {
        if event.type == .keyDown {
            let command = event.modifierFlags.contains(.command)
            if command, event.keyCode == 8, !activity {
                if let editor = search.currentEditor() as? NSTextView, editor.selectedRange.length > 0 {
                    // Through Draupnir's own copy, so the watcher does not capture the search term.
                    let text = (editor.string as NSString).substring(with: editor.selectedRange)
                    app.io.copy(item: ["kind": "text", "text": text], concealed: false) { [weak self] result in
                        if case .failure(let error) = result { self?.footer.stringValue = error.localizedDescription }
                    }
                } else if clips.indices.contains(selected) { copy(clips[selected]) }
                return
            }
            if command, let digit = Int(event.charactersIgnoringModifiers ?? ""), digit > 0 {
                if clips.indices.contains(digit - 1) { paste(clips[digit - 1]) }
                return
            }
            switch event.keyCode {
            case 53: hide(); return
            case 36, 76:
                if clips.indices.contains(selected) { paste(clips[selected]) }
                return
            case 123: select(selected-1); return
            case 124: select(selected+1); return
            case 51 where command && clips.indices.contains(selected) && !activity: delete(clips[selected]); return
            default: break
            }
        }
        super.sendEvent(event)
    }
}
