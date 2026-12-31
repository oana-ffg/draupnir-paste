import AppKit
import Carbon
import LocalAuthentication

final class Drawer: NSPanel, NSSearchFieldDelegate, NSWindowDelegate {
    private unowned let app: App
    private let thumbnails = Thumbnails()
    private let search = NSSearchField()
    private let editor = SearchEditor()
    private let strip = row([])
    private let tabBar = row([], spacing: 6)
    private let scroller = NSScrollView()
    private let activity = ActivityView()
    private let transferText = label("", 13, .gold, .semibold)
    private lazy var dismissTransfer = ActionButton("Dismiss") { [weak self] in
        self?.app.dismissTransferFailure()
    }
    private lazy var transferBar = row([transferText, NSView(), dismissTransfer])
    private let footer = label("", 12, .muted)
    private let length = NSPopUpButton()
    private let passwordBar = row([])
    private var targetWindow: Result<String?, Error> = .success(nil)
    private var drag: LabelDrag?
    private let dragBadge = label("1 clip", 12, .midnight, .semibold)
    private weak var dropTarget: NSView? {
        didSet {
            oldValue?.layer?.borderWidth = 0
            dropTarget?.layer?.borderColor = NSColor.gold.cgColor
            dropTarget?.layer?.cornerRadius = 6
            dropTarget?.layer?.borderWidth = 2
        }
    }
    private var selectedTab = DrawerTab.all
    private var tabs = DrawerTab.tabs(labels: [])
    private var labels: [String] = []
    private var vaultCount = 0
    /// The Vault tab without an unlocked session: only the count shows.
    private var locked = false
    /// The items as loaded. `shown` leaves out the user's deletions until the core confirms them.
    private var clips: [JSON] = []
    private var shown: [JSON] {
        let hidden = app.deletions.hidden
        return clips.filter { !hidden.contains($0.string("id")) }
    }
    private var cards: [Card] { strip.arrangedSubviews.compactMap { $0 as? Card } }
    /// The selection is the clip's ID; the index is where it was, for when
    /// that clip goes away.
    private var selectedID: String?
    private var selected = 0, generation = 0, arrivalChecks = 0
    private let pageSize = 40
    /// The pages above the current one (keyset paging): where each next page
    /// starts, and the IDs shown on the page before it.
    private var anchors: [(before: JSON, above: Set<String>)] = []
    private var canAdvance = false
    /// Where the strip shows the loading row (`LoadingRow`), or nil.
    private var loadingRow: Int?
    /// The catch-up state when the read behind the shown page began. The row
    /// goes only with a read begun after the catch-up ended, which holds the
    /// last of its clips; an earlier read may lack them.
    private var loading: SyncReport.Loading?
    /// A reload is on its way. Its page brings what changed meanwhile, so
    /// nothing fills in the strip until it arrives.
    private var awaitingPage = false
    /// A check for arrivals came during a reload or a drag and runs after it.
    private var checkDeferred = false
    /// The first page as it was loaded, and how many items arrived above it since.
    private var loadedTop: PageTop?
    private var arrived = 0
    private var arrivalCheck: DispatchWorkItem?
    private lazy var arrivals = ActionButton("") { [weak self] in self?.loadArrivals() }
    private lazy var undo = ActionButton("Undo") { [weak self] in self?.undoDeletion() }
    private lazy var prefill = ActionButton("New Prefill…") { [weak self] in self?.newPrefill() }
    private lazy var revoke = ActionButton("Revoke Agent Access") { [weak self] in self?.revokeAgents() }
    private var modal = false
    /// The clip the user was told cannot be pasted without losing the clipboard.
    private var warning: PasteWarning?
    private var pasteAttempt = 0

    private func cancelPaste() {
        pasteAttempt += 1
        if warning != nil { footer.stringValue = footerText() }
        warning = nil
    }
    private var searchTask: DispatchWorkItem?
    private lazy var pause = ActionButton("Pause") { [weak self] in self?.app.togglePause() }
    override var canBecomeKey: Bool { true }

    /// Keyboard shortcuts as menu key equivalents, so they follow the keyboard
    /// layout (including a "… – QWERTY ⌘" layout) the way menu shortcuts do.
    private lazy var commands: NSMenu = {
        let menu = NSMenu()
        let items: [(String, String, Selector, Int)] = [
            ("Copy", "c", #selector(copySelection), 0),
            ("Delete", "\u{7f}", #selector(deleteSelection), 0),
            ("Undo Delete", "z", #selector(undoDeletion), 0),
            ("Show New Items", "r", #selector(loadArrivals), 0),
            ("Previous Tab", "[", #selector(previousTab), 0),
            ("Next Tab", "]", #selector(nextTab), 0),
            ("Show or Hide", "y", #selector(toggleReveal), 0),
            ("New Prefill…", "n", #selector(newPrefill), 0)
        ] + (1...9).map { ("Paste \($0)", "\($0)", #selector(pasteNumbered(_:)), $0) }
        for (title, key, action, tag) in items {
            let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
            item.target = self
            item.tag = tag
            menu.addItem(item)
        }
        return menu
    }()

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
        search.delegate = self
        search.controlSize = .large
        search.sendsSearchStringImmediately = true
        search.setContentHuggingPriority(.defaultLow, for: .horizontal)
        editor.isFieldEditor = true
        editor.allowsUndo = true
        editor.copying = { [weak self] text, done in
            guard let self else { return done(false) }
            guard let text else {
                if self.pastes, let current = self.current { self.copy(current) }
                return done(false)
            }
            self.app.io.copy(item: ["kind": "text", "text": text], concealed: false) { [weak self] result in
                switch result {
                case .success: done(true)
                case .failure(let error):
                    self?.footer.stringValue = error.localizedDescription
                    done(false)
                }
            }
        }
        let settings = ActionButton("Settings", symbol: "gearshape") { [weak self] in
            guard let self else { return }; self.hide(); self.app.showSettings()
        }
        let header = row([label("◎  Draupnir", 20, .gold, .bold), search, pause, settings])
        length.addItems(withTitles: (12...128).map(String.init))
        length.selectItem(withTitle: "24")
        let generate = ActionButton("Generate Password", symbol: "key") { [weak self] in self?.generate() }
        [length, generate, label("Local only • expires after 30 days", 12, .muted)].forEach(passwordBar.addArrangedSubview)
        passwordBar.isHidden = true
        header.insertArrangedSubview(passwordBar, at: 1)
        let tabScroller = NSScrollView()
        for (scroll, stack) in [(tabScroller, tabBar), (scroller, strip)] {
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
        NotificationCenter.default.addObserver(self, selector: #selector(loadPreviews),
            name: NSView.boundsDidChangeNotification, object: scroller.contentView)
        let previous = ActionButton("‹") { [weak self] in self?.turn(-1) }
        let next = ActionButton("›") { [weak self] in self?.turn(1) }
        arrivals.isHidden = true
        arrivals.contentTintColor = .gold
        arrivals.toolTip = "Show the new items (⌘R)"
        undo.isHidden = true
        undo.toolTip = "Bring the deleted item back (⌘Z)"
        let bottom = row([footer, NSView(), undo, arrivals, prefill, revoke, previous, next])
        activity.isHidden = true
        transferBar.isHidden = true
        let content = column([header, tabScroller, transferBar, scroller, activity, bottom], spacing: 9)
        content.translatesAutoresizingMaskIntoConstraints = false
        box.addSubview(content)
        NSLayoutConstraint.activate([
            content.leadingAnchor.constraint(equalTo: box.leadingAnchor, constant: 18),
            content.trailingAnchor.constraint(equalTo: box.trailingAnchor, constant: -18),
            content.centerYAnchor.constraint(equalTo: box.centerYAnchor),
            scroller.heightAnchor.constraint(equalToConstant: 170),
            activity.heightAnchor.constraint(equalToConstant: 170),
            tabScroller.heightAnchor.constraint(equalToConstant: 32)
        ] + content.arrangedSubviews.map { $0.widthAnchor.constraint(equalTo: content.widthAnchor) })
        configure(for: .all)
    }

    /// Separate from the selectable cards so the notice never becomes a paste target.
    func updateTransfer() {
        let notice = app.transferNotice
        transferText.stringValue = notice ?? ""
        transferText.toolTip = notice
        dismissTransfer.isHidden = app.transferPending
        transferBar.isHidden = notice == nil
        let height: CGFloat = notice == nil ? 324 : 362
        if frame.height != height {
            var resized = frame
            resized.size.height = height
            setFrame(resized, display: isVisible)
        }
    }

    func toggle() {
        if isVisible { hide(); return }
        targetWindow = Result { try app.io.target() }
        let screen = NSScreen.screens.first { $0.frame.contains(NSEvent.mouseLocation) } ?? NSScreen.main
        guard let bounds = screen?.visibleFrame else { return }
        let width = min(bounds.width * 0.94, 1320)
        setFrame(NSRect(x: bounds.midX - width/2, y: bounds.minY + 14, width: width, height: 324), display: false)
        updateTransfer()
        makeKeyAndOrderFront(nil)
        selectTab(.all)
        makeFirstResponder(search)
    }

    func windowDidResignKey(_ notification: Notification) {
        if !modal && isVisible { hide() }
    }

    func windowWillReturnFieldEditor(_ sender: NSWindow, to client: Any?) -> Any? {
        client as AnyObject? === search ? editor : nil
    }

    func hide() {
        endDrag()
        cancelPaste()
        generation += 1
        searchTask?.cancel()
        arrivalCheck?.cancel()
        loadedTop = nil
        showArrivals(0)
        thumbnails.purge()
        app.vault.drawerHidden()
        modal = true
        orderOut(nil)
        clips = []
        strip.arrangedSubviews.forEach { $0.removeFromSuperview() }
        tabBar.arrangedSubviews.forEach { $0.removeFromSuperview() }
        search.stringValue = ""
        app.releaseDrawer(self)
    }

    func updatePause() { pause.title = app.paused ? "Resume" : "Pause" }

    // MARK: Tabs and pages

    private func selectTab(_ choice: DrawerTab) {
        searchTask?.cancel()
        search.stringValue = ""
        startView()
        configure(for: choice)
        reload()
    }

    private func configure(for choice: DrawerTab) {
        selectedTab = choice
        search.isHidden = choice == .private || (choice.board == nil && choice != .archive)
        search.placeholderString = choice == .archive ? "Search the archive and image text" : "Search clipboard and image text"
        passwordBar.isHidden = choice != .vault
        prefill.isHidden = !choice.prefill.offered
        revoke.isHidden = choice != .activity
        scroller.isHidden = choice == .activity
        activity.isHidden = choice != .activity
    }

    @objc private func previousTab() { selectTab(selectedTab.moved(-1, in: tabs)) }
    @objc private func nextTab() { selectTab(selectedTab.moved(1, in: tabs)) }

    /// A new tab or search: its first page, with the newest item selected.
    private func startView() {
        cancelPaste()
        anchors = []
        selectedID = nil
        selected = 0
    }

    private func turn(_ step: Int) {
        if step > 0 {
            guard canAdvance, let last = clips.last else { return }
            anchors.append((["created": last["created"] ?? 0, "id": last.string("id")], Set(clips.map { $0.string("id") })))
        } else {
            guard !anchors.isEmpty else { return }
            anchors.removeLast()
        }
        selectedID = nil
        selected = 0
        reload()
    }

    private func updateTabs() {
        tabs = DrawerTab.tabs(labels: labels)
        tabBar.arrangedSubviews.forEach { $0.removeFromSuperview() }
        for choice in tabs {
            let title = choice == .vault && vaultCount > 0 ? "Vault · \(vaultCount)" : choice.title
            let button = ActionButton(title) { [weak self] in self?.selectTab(choice) }
            button.isBordered = choice == selectedTab
            if case .board = choice { button.wantsLayer = true }
            button.contentTintColor = choice == selectedTab ? .gold : .muted
            tabBar.addArrangedSubview(button)
        }
    }

    /// What a tab shows.
    private enum Content {
        case clips([JSON], more: Bool, notes: [String])
        case locked
        case activity(audit: [JSON], slots: [JSON])
    }

    /// A tab's content, on the core queue. History and the archive arrive a
    /// page at a time (one extra item tells whether another page follows);
    /// vault entries, the audit log and slots arrive whole.
    private static func content(_ tab: DrawerTab, query: String, before: JSON?, limit: Int,
                                keys: KeyStore, vault: VaultKeys?, session: LAContext?) throws -> Content {
        func items(_ reply: JSON) throws -> [JSON] {
            guard let items = reply["items"] as? [JSON] else { throw Failure("Invalid item list") }
            return items
        }
        switch tab {
        case .vault:
            guard let session else { return .locked }
            return .clips(try items(Core.vault("vault", keys: keys, vault: vault, context: session)), more: false, notes: [])
        case .activity:
            return .activity(audit: try items(Core.call(["op": "audit"])), slots: try items(Core.call(["op": "slots"])))
        case .archive:
            let page = try ArchiveIndex.search(query: query, before: before, limit: limit)
            return .clips(page.items, more: page.more, notes: page.notes)
        case .all, .pinned, .board, .staged, .private:
            let request = tab.list(query: query, before: before, limit: limit + 1)
            let found = try items(Core.call(request))
            return .clips(Array(found.prefix(limit)), more: found.count > limit, notes: [])
        }
    }

    /// Load the current page again, after the user changed something. The
    /// selected clip stays selected; when it is gone, the one now in its place is.
    func reload(notice: String? = nil) {
        endDrag()
        cancelPaste()
        guard isVisible else { return }
        generation += 1
        let version = generation, page = anchors.last, tab = selectedTab, query = search.stringValue, limit = pageSize
        let loading = app.cloud.loading
        let session = tab == .vault ? app.vault.context : nil, keys = app.profile.keys, vaultKeys = app.vaultKeys
        updatePause()
        footer.stringValue = "Loading…"
        clips = []
        canAdvance = false
        loadingRow = nil
        awaitingPage = true
        strip.arrangedSubviews.forEach { $0.removeFromSuperview() }
        // A Secure Enclave prompt may take the focus from the drawer.
        if session != nil { modal = true }
        Core.background({ () throws -> (labels: [String], vault: Int, content: Content) in
            let labels = try Core.call(["op": "boards"])["labels"] as? [String] ?? []
            let count = try Core.call(["op": "vaultSummary"])["count"] as? Int ?? 0
            return (labels, count, try Drawer.content(tab, query: query, before: page?.before, limit: limit, keys: keys,
                                                      vault: vaultKeys, session: session))
        }) { [weak self, weak app] result in
            app?.vaultResult(result, context: session)
            guard let self, self.generation == version, self.isVisible else { return }
            self.modal = false
            self.awaitingPage = false
            self.runDeferredCheck()
            if let session, self.app.vault.context !== session { self.reload(); return }
            self.makeKeyAndOrderFront(nil)
            do {
                let (labels, count, content) = try result.get()
                self.vaultCount = count
                switch content {
                case .clips(var items, let more, let notes):
                    self.canAdvance = more
                    // A page whose anchor was deleted starts with items the page before showed.
                    if let above = page?.above { items.removeAll { above.contains($0.string("id")) } }
                    if page == nil && tab != .archive {
                        self.loadedTop = PageTop(items)
                        self.showArrivals(0)
                    }
                    self.show(items, labels: labels, loading: loading, notes: notes + [notice].compactMap { $0 })
                case .locked:
                    self.show([], labels: labels, locked: true)
                case .activity(let audit, let slots):
                    self.labels = labels
                    self.activity.show(audit: audit, slots: slots)
                    self.updateTabs()
                    self.footer.stringValue = self.footerText()
                }
            } catch {
                self.updateTabs()
                self.footer.stringValue = error.localizedDescription
            }
        }
    }

    /// History changed elsewhere: a capture, a sync or an agent. Lists the
    /// user pastes from keep their order and offer what arrived instead, so
    /// nothing moves under the user; read-only lists load again in place.
    /// Below the loading row of a sync catch-up, arrivals fill in.
    func changed() {
        guard isVisible else { return }
        switch selectedTab {
        case .activity: return reload()
        case .vault where locked: return reload()
        case .archive: return
        default: break
        }
        arrivalCheck?.cancel()
        let check = DispatchWorkItem { [weak self] in self?.checkArrivals() }
        arrivalCheck = check
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.3, execute: check)
    }

    /// Count what arrived above the first page. While the loading row is on
    /// this page, load the page again too and fill in below the row; the
    /// cards above it stay as they are, so ⌘1–9 above it keep their clips.
    private func checkArrivals() {
        // A reload on its way may have read the history before this change.
        guard !awaitingPage else { checkDeferred = true; return }
        // Before the first page has loaded, that load brings the new items.
        guard isVisible, loadedTop != nil else { return }
        let version = generation, tab = selectedTab, query = search.stringValue, limit = pageSize
        let session = tab == .vault ? app.vault.context : nil, keys = app.profile.keys, vault = app.vaultKeys
        let page = anchors.last, refill = loadingRow != nil, loading = app.cloud.loading
        arrivalChecks += 1
        let check = arrivalChecks
        Core.background({ () throws -> (top: Content, page: Content?) in
            let top = try Drawer.content(tab, query: query, before: nil, limit: limit, keys: keys, vault: vault, session: session)
            guard refill else { return (top, nil) }
            guard let page else { return (top, top) }
            return (top, try Drawer.content(tab, query: query, before: page.before, limit: limit, keys: keys, vault: vault,
                                            session: session))
        }) { [weak self, weak app] result in
            app?.vaultResult(result, context: session)
            // A later check read the history after this one did.
            guard let self, self.generation == version, self.arrivalChecks == check, self.isVisible else { return }
            do {
                let (top, current) = try result.get()
                // A redraw would end the drag, so check again after it.
                if self.drag != nil {
                    self.checkDeferred = true
                } else {
                    self.loading = loading
                    var adopted = false
                    if case .clips(var items, let more, _)? = current, let row = self.loadingRow {
                        // As in `reload`: a page whose anchor was deleted starts with items the page before showed.
                        if let above = page?.above { items.removeAll { above.contains($0.string("id")) } }
                        let spliced = LoadingRow.splice(items, into: self.clips, kept: self.loadedAbove(row))
                        if !(spliced as NSArray).isEqual(to: self.clips) || more != self.canAdvance {
                            adopted = true
                            self.clips = spliced
                            self.canAdvance = more
                            // What arrived above the kept cards still counts as new.
                            if page == nil { self.loadedTop = PageTop(spliced) }
                        }
                    }
                    // The page taken in, or a loading row that moved, appeared or ended.
                    if adopted || self.placeLoadingRow() != self.loadingRow { self.redrawInPlace() }
                }
                if let loadedTop = self.loadedTop, case .clips(let items, _, _) = top {
                    self.showArrivals(loadedTop.arrivals(in: items))
                }
            } catch { self.footer.stringValue = error.localizedDescription }
        }
    }

    private func showArrivals(_ count: Int) {
        arrived = count
        arrivals.isHidden = count == 0
        arrivals.title = count > pageSize ? "\(pageSize)+ new" : "\(count) new"
    }

    /// The first page with what arrived, the newest selected.
    @objc private func loadArrivals() {
        guard arrived > 0 else { return }
        startView()
        reload()
    }

    // MARK: Cards

    /// Show a list in the current tab. `loading` is the catch-up state when
    /// the list was read and `notes` are conditions it came with; a `locked`
    /// vault shows only how many entries it holds.
    func show(_ items: [JSON], labels: [String], loading: SyncReport.Loading? = nil, notes: [String] = [],
              locked: Bool = false) {
        self.labels = labels
        self.loading = loading
        self.locked = locked
        clips = items
        render(notes: notes)
    }

    private func render(notes: [String] = []) {
        endDrag()
        updateTabs()
        fillStrip()
        contentView?.layoutSubtreeIfNeeded()
        let items = shown
        let kept = selectedID.flatMap { id in items.firstIndex { $0.string("id") == id } }
        select(kept ?? min(selected, items.count - 1))
        loadPreviews()
        undo.isHidden = app.deletions.pending == nil
        footer.stringValue = (notes + [footerText()]).joined(separator: "     ")
    }

    /// Show a page taken in, or a loading row that moved, without disturbing
    /// the user: the scroll position, the selected clip and a paste on its way
    /// stay. Only when the selected clip is gone is the one in its place selected.
    private func redrawInPlace() {
        fillStrip()
        contentView?.layoutSubtreeIfNeeded()
        let items = shown
        if let kept = selectedID.flatMap({ id in items.firstIndex { $0.string("id") == id } }) {
            mark(kept)
        } else {
            select(min(selected, items.count - 1))
        }
        loadPreviews()
    }

    /// How many of `clips` are above the loading row at `row` of `shown`,
    /// counting the user's pending deletions among them.
    private func loadedAbove(_ row: Int) -> Int {
        guard row > 0, let last = clips.firstIndex(where: { $0.string("id") == shown[row - 1].string("id") }) else { return 0 }
        return last + 1
    }

    /// Where the loading row belongs on the page as it is now.
    private func placeLoadingRow() -> Int? {
        LoadingRow.position(loading, tab: selectedTab, items: shown, more: canAdvance)
    }

    /// The cards of the shown clips, with the loading row among them while a sync catch-up runs.
    private func fillStrip() {
        strip.arrangedSubviews.forEach { $0.removeFromSuperview() }
        let items = shown
        loadingRow = placeLoadingRow()
        if locked {
            strip.addArrangedSubview(lockedVault())
        } else if items.isEmpty && loadingRow == nil {
            strip.addArrangedSubview(label(selectedTab == .archive ? "No archived items" : "No items here", 16, .muted))
        }
        let style: Card.Style = selectedTab == .vault ? .vault : selectedTab == .archive ? .archive : .history
        for (index, item) in items.enumerated() {
            let number = style != .archive && !item.string("id").isEmpty && index < 9 ? index + 1 : nil
            let card = Card(item, number: number, style: style, thumbnails: thumbnails) { [weak self] in
                self?.select(index)
                self?.activateSelection()
            }
            // AppKit only delivers the card's ordinary mouseDown if the pan fails.
            // A drag on a masked card must not turn into a paste either.
            let pan = NSPanGestureRecognizer(target: self, action: #selector(panCard))
            pan.delaysPrimaryMouseButtonEvents = true
            card.addGestureRecognizer(pan)
            card.actions = { [weak self, unowned card] in self?.menu(for: item, card: card) ?? NSMenu() }
            strip.addArrangedSubview(card)
        }
        // Not a card: never selected, numbered, pasted or dragged.
        if let loadingRow { strip.insertArrangedSubview(label(LoadingRow.text, 16, .muted), at: loadingRow) }
    }

    // Stay inside the nonactivating panel. No system drag image, pasteboard or
    // focus transfer, even if the pointer leaves the drawer.
    @objc private func panCard(_ pan: NSPanGestureRecognizer) {
        guard let card = pan.view as? Card else { return }
        dragCard(card, state: pan.state, at: pan.location(in: contentView))
    }

    func dragCard(_ card: Card, state: NSGestureRecognizer.State, at point: NSPoint) {
        guard card.window === self, let contentView else { return }
        if state == .began {
            guard let source = LabelDrag(card.clip, from: selectedTab) else { return }
            drag = source
            dragBadge.alignment = .center
            dragBadge.wantsLayer = true
            dragBadge.layer?.backgroundColor = NSColor.gold.cgColor
            dragBadge.layer?.cornerRadius = 8
            contentView.addSubview(dragBadge)
        }
        guard let drag else { return }
        if state == .cancelled { endDrag(); return }
        defer { if state == .ended { endDrag() } }
        dragBadge.frame = NSRect(x: point.x + 10, y: point.y - 24, width: 54, height: 18)
        let hit = contentView.hitTest(point)
        guard let index = tabBar.arrangedSubviews.firstIndex(where: { $0 === hit }),
              let request = drag.request(for: card.clip, onto: tabs[index]) else {
            dropTarget = nil
            return
        }
        if state == .ended {
            app.change(request, notice: "Labelled “\(request.string("label"))”")
        } else if dropTarget !== hit {
            dropTarget = hit
        }
    }

    private func endDrag() {
        drag = nil
        dragBadge.removeFromSuperview()
        dropTarget = nil
        runDeferredCheck()
    }

    private func runDeferredCheck() {
        guard checkDeferred else { return }
        checkDeferred = false
        changed()
    }

    /// Whether macOS refuses the app the drawer opened over, or every app.
    private var pasteRefused: Bool {
        if case .failure = targetWindow { return true }
        return !AXIsProcessTrusted()
    }

    private func footerText() -> String {
        let hint: String
        switch selectedTab {
        case .activity: hint = "Read-only"
        case .vault where locked: hint = "↩  Unlock"
        case .archive: hint = "↩  Restore     ⌘⌫  Delete everywhere"
        default:
            if pasteRefused {
                hint = selectedTab == .vault ? "Allow pasting in Settings to paste secrets"
                                     : "⌘C  Copy     Allow pasting in Settings for direct paste"
            } else { hint = "← →  Select     ↩  Paste     ⌘1–9  Quick paste     ⌘[ ⌘]  Tabs     Right-click for actions" }
        }
        let paged = selectedTab.board != nil || selectedTab == .archive
        return [app.deletions.pending == nil ? nil : "Deleted. ⌘Z  Undo", app.recentStatus, paged ? "Page \(anchors.count + 1)" : nil,
                hint, "esc  Close"].compactMap { $0 }.joined(separator: "     ")
    }

    /// The Vault tab before it is unlocked: how many entries it holds.
    private func lockedVault() -> NSView {
        let count = vaultCount == 0 ? "The Sensitive Vault is empty." : vaultCount == 1 ? "1 entry in the Sensitive Vault."
            : "\(vaultCount) entries in the Sensitive Vault."
        return column([label(count, 16, .ice, .semibold),
                       label("Unlock once to list, paste and copy them until a minute after the drawer closes.", 12, .muted),
                       ActionButton("Unlock…", symbol: "lock.open") { [weak self] in self?.unlockVault() }], spacing: 8)
    }

    @objc private func loadPreviews() { cards.forEach { $0.loadPreview() } }

    private func select(_ index: Int) {
        cancelPaste()
        guard shown.indices.contains(index) else { return }
        mark(index)
        let views = cards
        if views.indices.contains(index) { strip.scrollToVisible(views[index].frame) }
    }

    /// Show the clip at `index` of `shown` as the selected one.
    private func mark(_ index: Int) {
        selected = index
        let id = shown[index].string("id")
        selectedID = id.isEmpty ? nil : id
        for (i, card) in cards.enumerated() { card.selected = i == index }
    }

    /// The selected clip, found by its ID.
    private var current: JSON? {
        guard let selectedID else { return nil }
        return shown.first { $0.string("id") == selectedID }
    }

    /// Whether the current tab's clips can be pasted and copied.
    private var pastes: Bool {
        switch selectedTab {
        case .activity, .archive: false
        case .vault: !locked
        default: true
        }
    }

    /// The clip whose card shows ⌘`number`.
    func clip(numbered number: Int) -> JSON? { cards.first { $0.number == number }?.clip }

    // MARK: Using clips

    /// ↩ or a click: paste, restore from the archive, or unlock the vault.
    @objc private func activateSelection() {
        if let warning, let clip = shown.first(where: { $0.string("id") == warning.intent.id }) {
            return paste(clip, mode: warning.intent.mode, confirming: warning)
        }
        switch selectedTab {
        case .activity: return
        case .vault where locked: unlockVault()
        case .archive: if let current { restore(current) }
        default: if let current { paste(current) }
        }
    }

    @objc private func pasteNumbered(_ sender: NSMenuItem) {
        if pastes, let clip = clip(numbered: sender.tag) { paste(clip) }
    }

    /// Run `use` with the vault session, asking the user to unlock it first
    /// when it is not open. The prompt takes the focus from the drawer meanwhile.
    private func withVault(_ reason: String, _ use: @escaping (LAContext) -> Void) {
        modal = true
        app.vault.open(reason, cancelled: { [weak self] in
            self?.modal = false
            self?.makeKeyAndOrderFront(nil)
        }) { [weak self] context in
            self?.modal = false
            self?.makeKeyAndOrderFront(nil)
            use(context)
        }
    }

    private func unlockVault() {
        withVault("Open the Sensitive Vault") { [weak self] _ in self?.reload() }
    }

    /// Fetch a clip's content: the vault entry for the Vault tab, otherwise the history item.
    private func content(of clip: JSON, mode: String, then: @escaping (JSON) -> Void) {
        let id = clip.string("id"), version = generation, keys = app.profile.keys, vault = app.vaultKeys
        let fetch = { [weak self] (context: LAContext?) in
            guard let self else { return }
            if context != nil { self.modal = true }
            Core.background({
                if let context { return try Core.vault("reveal", id: id, keys: keys, vault: vault, context: context).item() }
                return try Core.call(["op": "get", "id": id, "mode": mode]).item()
            }) { [weak self, weak app = self.app] result in
                app?.vaultResult(result, context: context)
                guard let self, version == self.generation, self.isVisible else { return }
                self.modal = false
                if let context, self.app.vault.context !== context { self.reload(); return }
                do { then(try result.get()) } catch {
                    self.footer.stringValue = error.localizedDescription
                }
            }
        }
        if selectedTab == .vault { withVault("Use a Sensitive Vault entry") { fetch($0) } } else { fetch(nil) }
    }

    /// Vault entries and possible secrets are copied concealed and cleared after a minute.
    private func concealed(_ clip: JSON) -> Bool { selectedTab == .vault || clip["private"] as? Bool == true }

    /// ⌘C: the selected search text, otherwise the selected clip. Both go
    /// through Draupnir's own copy, so the watcher does not record a search.
    @objc private func copySelection() {
        if search.currentEditor() === editor { editor.copy(nil) }
        else if pastes, let current { copy(current) }
    }

    private func copy(_ clip: JSON) {
        cancelPaste()
        guard !modal else { return }
        let concealed = concealed(clip)
        content(of: clip, mode: "original") { [weak self] item in
            let concealed = concealed || item["private"] as? Bool == true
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
    private func paste(_ clip: JSON, mode: String = "original", confirming: PasteWarning? = nil) {
        guard pastes, !modal else { return }
        let destination: String
        do {
            guard let window = try targetWindow.get() else {
                footer.stringValue = "Draupnir could not identify one focused window. Reopen Draupnir, or use Copy."
                return
            }
            destination = window
        } catch {
            footer.stringValue = error.localizedDescription
            return
        }
        let id = clip.string("id"), version = generation, concealed = concealed(clip)
        cancelPaste()
        let attempt = pasteAttempt
        let intent = PasteIntent(id: id, mode: mode, target: destination, concealed: concealed)
        app.io.preflight { [weak self] snapshot in
            guard let self, version == self.generation, self.isVisible, self.pasteAttempt == attempt else { return }
            if snapshot.unrestorable == .changed {
                self.footer.stringValue = "The clipboard changed. Press ↩ to try again."
                return
            }
            if let reason = snapshot.unrestorable, confirming?.accepts(intent, snapshot) != true {
                self.warning = PasteWarning(intent: intent, generation: snapshot.changeCount, reason: reason)
                self.footer.stringValue = "The clipboard holds \(reason.explanation), which cannot be put back. "
                    + (concealed ? "Press ↩ again to paste; the clipboard is cleared afterwards."
                                 : "Press ↩ again to paste and keep this clip on the clipboard.")
                return
            }
            self.content(of: clip, mode: mode) { [weak self] item in
                guard let self, self.pasteAttempt == attempt else { return }
                guard concealed || item["private"] as? Bool != true else { return self.reload() }
                self.hide()
                self.app.io.paste(item: item, target: destination, concealed: concealed, prepared: snapshot,
                                  allowUnrestorable: snapshot.unrestorable != nil) { [weak app = self.app] result in
                    app?.pasted(result)
                }
            }
        }
    }

    /// One authentication, then the new password is selected and can be
    /// pasted or copied from its card for as long as the session lasts.
    private func generate() {
        let size = Int(length.titleOfSelectedItem ?? "") ?? 24
        withVault("Generate a password") { [weak self] context in
            Core.background({ try Core.call(["op": "generate", "length": size]).required("id") }) { [weak self] result in
                guard let self, self.app.vault.context === context, self.isVisible else { return }
                do {
                    self.anchors = []
                    self.selectedID = try result.get()
                    self.reload()
                } catch { self.footer.stringValue = error.localizedDescription }
            }
        }
    }

    @objc private func toggleReveal() {
        cards.first { $0.selected && $0.masked }?.revealed.toggle()
    }

    private func menu(for item: JSON, card: Card) -> NSMenu {
        let menu = NSMenu(), id = item.string("id")
        switch selectedTab {
        case .activity: return menu
        case .archive:
            menu.addItem(ActionItem("Restore to History") { [weak self] in self?.restore(item) })
            menu.addItem(ActionItem("Delete Everywhere…", key: "\u{7f}") { [weak self] in self?.deleteArchived(item) })
            return menu
        case .vault:
            menu.addItem(ActionItem("Paste Here") { [weak self] in self?.paste(item) })
            menu.addItem(ActionItem("Copy, Clear After a Minute", key: "c") { [weak self] in self?.copy(item) })
            if item.string("kind") != "password" {
                menu.addItem(ActionItem("Not a Secret → Move to History…") { [weak self] in self?.rescue(item) })
            }
        default:
            if card.masked {
                menu.addItem(ActionItem("Paste") { [weak self] in self?.paste(item) })
                menu.addItem(ActionItem("Copy, Clear After a Minute", key: "c") { [weak self] in self?.copy(item) })
                menu.addItem(ActionItem(card.revealed ? "Hide" : "Show", key: "y") { [weak card] in card?.revealed.toggle() })
                menu.addItem(.separator())
                menu.addItem(ActionItem("Not a secret…") { [weak self] in self?.declassify(item) })
                menu.addItem(ActionItem("Move to Vault") { [weak self] in self?.app.change(["op": "vaultMove", "id": id]) })
            } else {
                menu.addItem(ActionItem("Paste Original") { [weak self] in self?.paste(item) })
                menu.addItem(ActionItem("Copy to This Mac", key: "c") { [weak self] in self?.copy(item) })
                menu.addItem(ActionItem("Paste Literal Plain Text") { [weak self] in self?.paste(item, mode: "plain") })
                menu.addItem(ActionItem("Strip Markdown / HTML") { [weak self] in self?.paste(item, mode: "strip") })
                menu.addItem(.separator())
                if ClipRules.canEdit(item, in: selectedTab) {
                    menu.addItem(ActionItem("Pin or Label…") { [weak self] in self?.edit(item) })
                }
                if ClipRules.canSend(item) {
                    menu.addItem(ActionItem("Send to Agents for 15 Minutes") { [weak self] in self?.send(item) })
                }
            }
        }
        menu.addItem(ActionItem("Delete", key: "\u{7f}") { [weak self] in self?.delete(item) })
        return menu
    }

    /// A possible secret the user says is not one: it becomes ordinary history and syncs.
    private func declassify(_ item: JSON) {
        modal = true
        defer { modal = false }
        guard confirm("Not a secret?", "This clip becomes ordinary history and syncs to your other devices. "
                      + "Agents still cannot read it unless you send it to them.", action: "Not a Secret") else { return }
        app.change(["op": "declassify", "id": item.string("id")])
    }

    /// A vault entry that is not a secret goes back to history.
    private func rescue(_ item: JSON) {
        modal = true
        let move = confirm("Move this to regular history?", "It may become available to agents, sync and archives.", action: "Move")
        modal = false
        guard move else { return }
        let id = item.string("id"), keys = app.profile.keys, vault = app.vaultKeys
        withVault("Move a Sensitive Vault entry to history") { [weak self] context in
            self?.modal = true
            Core.background({ try Core.vault("rescue", id: id, keys: keys, vault: vault, context: context) }) { [weak self, weak app = self?.app] result in
                self?.modal = false
                app?.vaultResult(result, context: context)
                app?.changed(result)
            }
        }
    }

    /// Pinning and labelling need no authentication. Board labels have their own namespace.
    private func edit(_ item: JSON) {
        modal = true
        defer { modal = false }
        let field = NSTextField(string: item.string("label"))
        field.placeholderString = "Board label"
        field.widthAnchor.constraint(equalToConstant: 280).isActive = true
        let pinned = NSButton(checkboxWithTitle: "Pinned", target: nil, action: nil)
        pinned.state = item["pinned"] as? Bool == true ? .on : .off
        let accessory = column([field, pinned])
        accessory.setFrameSize(accessory.fittingSize)
        guard confirm("Pin or label", "Pinned and labelled clips stay until you delete them.", action: "Save",
                      accessory: accessory, focus: field) else { return }
        app.change(ClipRules.edit(id: item.string("id"), pinned: pinned.state == .on,
                                  label: field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)))
    }

    /// New Prefill… in Pinned and the boards: text typed here, pinned by default.
    @objc private func newPrefill() {
        let (board, offered) = selectedTab.prefill
        guard offered else { return }
        modal = true
        defer { modal = false }
        let text = NSTextField(string: "")
        text.placeholderString = "Text to paste later"
        text.usesSingleLineMode = false
        text.cell?.wraps = true
        text.cell?.isScrollable = false
        let labelField = NSComboBox()
        labelField.addItems(withObjectValues: labels)
        labelField.stringValue = board
        labelField.placeholderString = "Board label (optional)"
        for field in [text, labelField] as [NSView] { field.widthAnchor.constraint(equalToConstant: 320).isActive = true }
        text.heightAnchor.constraint(equalToConstant: 64).isActive = true
        let pinned = NSButton(checkboxWithTitle: "Pinned", target: nil, action: nil)
        pinned.state = .on
        let form = column([text, labelField, pinned], spacing: 8)
        form.setFrameSize(form.fittingSize)
        guard confirm("New prefill", "Keep text to paste later. Pinned and labelled clips stay until you delete them.",
                      action: "Add", accessory: form, focus: text) else { return }
        do {
            let request = try ClipRules.prefill(text: text.stringValue, label: labelField.stringValue, pinned: pinned.state == .on)
            Core.background({ try Core.call(request) }) { [weak app] result in
                if case .success(let reply) = result { app?.announce(reply) }
                app?.changed(result)
            }
        } catch { footer.stringValue = error.localizedDescription }
    }

    /// Share a text clip with agents for 15 minutes.
    private func send(_ item: JSON) {
        let id = item.string("id")
        Core.background({ try Core.call(["op": "grant", "id": id]) }) { [weak self] result in
            do {
                _ = try result.get()
                self?.footer.stringValue = "Any agent under this login can read this clip for 15 minutes."
            } catch { self?.footer.stringValue = error.localizedDescription }
        }
    }

    /// Withdraw every grant: clips sent to agents and archive access.
    private func revokeAgents() {
        Core.background({ try Core.call(["op": "revokeGrants"]) }) { [weak self] result in
            do {
                _ = try result.get()
                self?.app.status("Temporary clip and archive grants revoked. Ordinary recent history access is unchanged.")
                self?.reload()
            } catch { self?.footer.stringValue = error.localizedDescription }
        }
    }

    // MARK: Deleting

    @objc private func deleteSelection() {
        if let current { delete(current) }
    }

    /// Deleting takes effect after the undo window (`Deletions`); until
    /// then ⌘Z brings the clip back, also after the drawer was closed.
    private func delete(_ item: JSON) {
        switch selectedTab {
        case .activity: return
        case .archive: return deleteArchived(item)
        default: break
        }
        let id = item.string("id")
        app.deletions.delete(id: id, request: ["op": selectedTab == .vault ? "forget" : "delete", "id": id])
        render()
    }

    @objc private func undoDeletion() {
        guard let pending = app.deletions.pending else { return }
        selectedID = pending.id
        app.deletions.undo()
        render()
    }

    /// A deletion started, was undone, or was sent.
    func deletionsChanged() { thumbnails.purge(); render() }

    // MARK: Archive

    private func restore(_ item: JSON) {
        let id = item.string("id")
        Core.background({ try ArchiveIndex.restore(id) }) { [weak app] result in
            guard let app else { return }
            do {
                let reply = try result.get()
                app.problems.set(.archive, Problems.parse(reply))
                app.status("Restored to history.")
                app.announce(reply)
                app.cloud.modified()
                app.drawer?.reload()
            } catch { app.problems.report(.archive, code: error.coreCode?.rawValue ?? "error", error.localizedDescription) }
        }
    }

    private func deleteArchived(_ item: JSON) {
        modal = true
        let delete = confirm("Delete this archived item everywhere?", "It is deleted from the archive here and on every "
                             + "synced device. This cannot be undone.", action: "Delete Everywhere")
        modal = false
        guard delete else { return }
        deleteConfirmedArchive(item.string("id"))
    }

    func deleteConfirmedArchive(_ id: String) {
        app.deletions.send(id: id, request: ArchiveIndex.deleteRequest(id)) { [weak app] result in
            guard let app else { return }
            do {
                let problems = try ArchiveIndex.deletionProblems(result.get())
                app.problems.clear(.archive)
                app.deletionCommitted(problems)
                app.drawer?.reload()
            } catch {
                app.problems.report(.archive, code: error.coreCode?.rawValue ?? "error", error.localizedDescription)
                app.deletions.changed(.failure(error))
            }
        }
    }

    // MARK: Keyboard

    func controlTextDidChange(_ obj: Notification) {
        searchTask?.cancel()
        startView()
        let task = DispatchWorkItem { [weak self] in self?.reload() }
        searchTask = task
        DispatchQueue.main.asyncAfter(deadline: .now()+0.12, execute: task)
    }

    override func validateMenuItem(_ item: NSMenuItem) -> Bool {
        switch item.action {
        case #selector(copySelection): (search.currentEditor() === editor && editor.selectedRange().length > 0) || (pastes && current != nil)
        case #selector(deleteSelection): current != nil && selectedTab != .activity && !locked
        case #selector(undoDeletion): app.deletions.pending != nil
        case #selector(loadArrivals): arrived > 0
        case #selector(previousTab), #selector(nextTab): true
        case #selector(toggleReveal): cards.contains { $0.selected && $0.masked }
        case #selector(newPrefill): selectedTab.prefill.offered
        case #selector(pasteNumbered(_:)): pastes && clip(numbered: item.tag) != nil
        default: super.validateMenuItem(item)
        }
    }

    /// The field editor can still have undo history after its query was
    /// cleared. A fresh clip deletion in that empty field takes precedence.
    private func searchUndo(_ event: NSEvent) -> Bool {
        guard firstResponder === editor, !editor.hasMarkedText() else { return false }
        let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
        // Match the Command layout, including its ASCII fallback, just as
        // for the paste shortcut. The unmodified character may be Cyrillic.
        guard modifiers == .command || modifiers == [.command, .shift],
              event.keyCode == KeyLayout.code(typing: "z", fallback: kVK_ANSI_Z) else { return false }
        if modifiers.contains(.shift) {
            editor.undoManager?.redo()
        } else if editor.string.isEmpty && app.deletions.pending != nil {
            undoDeletion()
        } else {
            editor.undoManager?.undo()
        }
        return true
    }

    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        searchUndo(event) || super.performKeyEquivalent(with: event)
    }

    override func sendEvent(_ event: NSEvent) {
        if event.type == .keyDown {
            if drag != nil {
                if event.keyCode == 53 { endDrag() }
                return
            }
            if searchUndo(event) { return }
            if firstResponder === editor && editor.owns(event) {
                super.sendEvent(event)
                return
            }
            if event.modifierFlags.contains(.command), commands.performKeyEquivalent(with: event) { return }
            switch event.keyCode {
            case 53: hide(); return
            case 36, 76: activateSelection(); return
            case 123: select(selected-1); return
            case 124: select(selected+1); return
            default: break
            }
        }
        super.sendEvent(event)
    }
}

/// The search field's editor. Copy and Cut go through the drawer, which
/// copies with Draupnir's own copy, or the selected clip when no text is selected.
final class SearchEditor: NSTextView {
    var copying: (String?, @escaping (Bool) -> Void) -> Void = { _, done in done(false) }
    private var revision = 0

    override func didChangeText() {
        revision += 1
        super.didChangeText()
    }

    func owns(_ event: NSEvent) -> Bool {
        if hasMarkedText() { return true }
        let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
        let selected = selectedRange().length > 0
        switch event.keyCode {
        case 51:
            // Search has focus on every open. Only a fresh ⌘⌫ in an empty
            // field can delete a card. Holding it to clear a query cannot.
            return modifiers != .command || event.isARepeat || selected || !string.isEmpty
        case 117: return true
        case 123...126: return selected || !modifiers.isEmpty
        case 36, 76: return !modifiers.isEmpty
        default: return false
        }
    }

    override func copy(_ sender: Any?) {
        let selection = selectedRange()
        copying(selection.length > 0 ? (string as NSString).substring(with: selection) : nil) { _ in }
    }

    override func cut(_ sender: Any?) {
        let selection = selectedRange(), version = revision, original = string
        guard selection.length > 0, !hasMarkedText() else { return }
        copying((original as NSString).substring(with: selection)) { [weak self] success in
            guard success, let self, self.revision == version, self.string == original, !self.hasMarkedText(),
                  self.selectedRange() == selection, self.window?.firstResponder === self,
                  self.shouldChangeText(in: selection, replacementString: "") else { return }
            self.replaceCharacters(in: selection, with: "")
            self.didChangeText()
        }
    }
}

/// The top of a view's first page as it was loaded. Items listed above it
/// arrived later, or were copied again and moved to the top.
struct PageTop {
    private let created: Double
    private let id: String
    private let ids: Set<String>

    init(_ items: [JSON]) {
        created = items.first.map(PageTop.created) ?? -.infinity
        id = items.first?.string("id") ?? ""
        ids = Set(items.map { $0.string("id") })
    }

    /// How many of `items` (newest first) are above the loaded top, not
    /// counting the top itself copied again.
    func arrivals(in items: [JSON]) -> Int {
        items.prefix { item in
            let time = PageTop.created(item)
            return time > created || (time == created && !ids.contains(item.string("id")))
        }.filter { $0.string("id") != id }.count
    }

    private static func created(_ item: JSON) -> Double { (item["created"] as? NSNumber)?.doubleValue ?? 0 }
}
