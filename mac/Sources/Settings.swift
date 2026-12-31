import AppKit
import Carbon.HIToolbox
import ServiceManagement

/// Settings: the Problems list on top, then General, Storage and Sync. Each
/// control applies when it changes; only shortening retention asks first.
final class SettingsWindow: NSWindow {
    private unowned let app: App
    private var preferences: Preferences { app.profile.preferences }
    private let problems = ScrollingColumn(width: 600, maxHeight: 160)
    private lazy var problemsBox = column([label("Problems", 13, .labelColor, .semibold), problems], spacing: 6)
    private let shortcut = NSPopUpButton()
    private lazy var record = ActionButton("Record Shortcut…") { [weak self] in self?.recordShortcut() }
    private let shortcutNote = note()
    private var recorder: Any?
    private var suspended = false
    private lazy var remote = checkbox("Ignore Universal Clipboard") { [weak self] in self?.capture(.ignoreRemote, $0) }
    private lazy var fullscreen = checkbox("Pause in full screen apps") { [weak self] in self?.capture(.fullscreen, $0) }
    private lazy var login = checkbox("Launch at login") { [weak self] in self?.launchAtLogin($0) }
    private let loginNote = note()
    private lazy var updates = checkbox("Check for updates automatically") { [weak app] in
        app?.updater?.updater.automaticallyChecksForUpdates = $0
    }
    private let tool = note()
    private let denied = NSTextField()
    private let device = NSTextField()
    private let days = NSTextField()
    private let storage = note()
    private let archive = note()
    private let progress = note()
    private var importing = false
    private lazy var apply = ActionButton("Apply") { [weak self] in self?.applyRetention() }
    private lazy var images = ActionButton("Image Location…") { [weak self] in self?.chooseLocation(cold: false) }
    private lazy var hoard = ActionButton("Archive Location…") { [weak self] in self?.chooseLocation(cold: true) }
    private lazy var disableArchive = ActionButton("Disable Archive…") { [weak self] in self?.chooseLocation(cold: true, disable: true) }
    private var retention: Int?
    private var storageBusy = false { didSet { updateStorageControls() } }
    private var locations: StorageLocations?
    let sync: SyncSection
    /// The tabs' contents, which decide the tabs' height.
    private var panes: [NSView] = []
    private var tabsHeight: NSLayoutConstraint?

    init(_ app: App) {
        self.app = app
        sync = SyncSection(app.cloud)
        super.init(contentRect: NSRect(x: 0, y: 0, width: 640, height: 520),
                   styleMask: [.titled, .closable], backing: .buffered, defer: false)
        title = "Draupnir Settings"
        isReleasedWhenClosed = false
        sharingType = .none
        shortcut.target = self
        shortcut.action = #selector(choosePreset)
        for field in [denied, device] {
            field.target = self
            field.action = #selector(fieldChanged(_:))
            field.cell?.sendsActionOnEndEditing = true
        }
        denied.placeholderString = "Comma-separated bundle IDs"
        denied.widthAnchor.constraint(equalToConstant: 420).isActive = true
        days.widthAnchor.constraint(equalToConstant: 56).isActive = true
        device.widthAnchor.constraint(equalToConstant: 200).isActive = true
        let access = ActionButton("Paste Permission…") { PasteAccess.request() }
        let accessNote = note(PasteAccess.explanation)
        for view in [shortcutNote, loginNote, accessNote, tool, storage, archive, progress] {
            view.widthAnchor.constraint(equalToConstant: 560).isActive = true
        }

        let check = ActionButton("Check Now") { [weak app] in app?.updater?.checkForUpdates(nil) }
        check.isEnabled = app.updater != nil
        updates.isEnabled = app.updater != nil
        let updateNote = note(app.updater != nil ? ""
            : "This build has no update key, so it cannot update itself. Release builds made with the project's key can.")
        let loginItems = ActionButton("Open Login Items…") { SMAppService.openSystemSettingsLoginItems() }
        let helper = CommandLineTool.helper(in: Bundle.main.bundleURL)
        let install = ActionButton("Install Command Line Tool") { [weak self] in self?.installTool() }
        install.isEnabled = helper != nil
        tool.stringValue = helper != nil ? "Links the draupnir command into /usr/local/bin or ~/.local/bin."
            : "This build does not include the command line tool. Release builds do."
        let general = column([
            row([label("Drawer shortcut"), shortcut, record]), shortcutNote,
            row([remote, fullscreen]),
            row([label("Excluded apps"), denied]),
            row([label("Device label"), device, label("After restart", 12, .secondaryLabelColor)]),
            row([login, loginItems]), loginNote,
            access, accessNote,
            install, tool,
            row([updates, check]), updateNote
        ], spacing: 10)

        let grant = ActionButton("Allow CLI Archive Access for 15 Minutes") { [weak app] in
            guard let app else { return }
            authenticate("Grant temporary archive search and restore access", completion: app.archiveApproval())
        }
        let migrate = ActionButton("Import Pesty…") { [weak self] in self?.migrate() }
        let encrypted = column([
            row([label("Retention in days"), days, apply, label("0 keeps regular history forever", 12, .secondaryLabelColor)]),
            images, storage, row([hoard, disableArchive]), archive, row([migrate, grant]), progress
        ], spacing: 10)

        let tabs = NSTabView()
        for (title, view) in [("General", general), ("Storage", encrypted), ("Sync", sync.view)] {
            let item = NSTabViewItem(identifier: title)
            item.label = title
            let holder = NSView()
            view.translatesAutoresizingMaskIntoConstraints = false
            holder.addSubview(view)
            NSLayoutConstraint.activate([view.leadingAnchor.constraint(equalTo: holder.leadingAnchor, constant: 16),
                                         view.topAnchor.constraint(equalTo: holder.topAnchor, constant: 14)])
            item.view = holder
            tabs.addTabViewItem(item)
        }
        panes = [general, encrypted, sync.view]
        tabsHeight = tabs.heightAnchor.constraint(equalToConstant: 0)
        tabsHeight?.isActive = true
        tabs.widthAnchor.constraint(equalToConstant: 600).isActive = true
        let stack = column([problemsBox, tabs], spacing: 12)
        stack.translatesAutoresizingMaskIntoConstraints = false
        contentView?.addSubview(stack)
        if let contentView {
            NSLayoutConstraint.activate([stack.leadingAnchor.constraint(equalTo: contentView.leadingAnchor, constant: 20),
                                         stack.topAnchor.constraint(equalTo: contentView.topAnchor, constant: 18)])
        }
        sync.resized = { [weak self] in self?.resize() }
        problemsChanged()
        center()
    }

    func present() {
        showShortcut()
        remote.state = preferences.bool(.ignoreRemote) ? .on : .off
        fullscreen.state = preferences.bool(.fullscreen) ? .on : .off
        showLogin()
        updates.state = app.updater?.updater.automaticallyChecksForUpdates == true ? .on : .off
        denied.stringValue = app.denied.sorted().joined(separator: ", ")
        device.stringValue = preferences.device
        loadStorage()
        sync.refresh(devices: true)
        problemsChanged()
        makeKeyAndOrderFront(nil)
    }

    /// Sync's state changed.
    func syncChanged() { sync.refresh(devices: false) }
    func syncDevicesChanged() { sync.devicesChanged() }

    /// The Problems list changed: it shows on top, with each problem's action.
    func problemsChanged() {
        let found = app.problems.all
        problemsBox.isHidden = found.isEmpty
        problems.set(found.map { problem in
            let message = note(problem.message)
            message.textColor = .labelColor
            message.widthAnchor.constraint(equalToConstant: 420).isActive = true
            let code = label(problem.code, 11, .secondaryLabelColor)
            let views: [NSView] = [code, message] + (problem.action.map { action in [ActionButton(action.title, action: action.perform)] } ?? [])
            return row(views, spacing: 8)
        })
        // Sync's status repeats its problem.
        syncChanged()
        resize()
    }

    /// The one place Settings sizes itself: the tabs as tall as the tallest
    /// pane, the window around them and the Problems list, never narrower
    /// than 640 points. Long lists scroll inside their own areas.
    private func resize() {
        guard let contentView, let stack = contentView.subviews.first else { return }
        tabsHeight?.constant = (panes.map(\.fittingSize.height).max() ?? 0) + 70
        stack.layoutSubtreeIfNeeded()
        let size = stack.fittingSize
        setContentSize(NSSize(width: max(640, size.width + 40), height: size.height + 36))
    }

    // MARK: General

    override func resignKey() { cancelRecording(); super.resignKey() }
    override func close() { cancelRecording(); sync.close(); super.close() }
    override func becomeKey() { super.becomeKey(); showLogin() }

    func showShortcut() {
        let current = app.shortcut
        let presets = Shortcut.presets.indices.map(Shortcut.preset)
        shortcut.removeAllItems()
        shortcut.addItems(withTitles: presets.map(app.title(of:)))
        if let index = presets.firstIndex(of: current) {
            shortcut.selectItem(at: index)
        } else {
            shortcut.addItem(withTitle: app.title(of: current))
            shortcut.selectItem(at: presets.count)
        }
    }

    @objc private func choosePreset() {
        let index = shortcut.indexOfSelectedItem
        guard Shortcut.presets.indices.contains(index) else { return }
        cancelRecording()
        use(Shortcut.preset(index), preset: index)
    }

    private func use(_ new: Shortcut, preset: Int? = nil) {
        do {
            try app.installShortcut(new, preset: preset)
            shortcutNote.stringValue = ""
        } catch {
            shortcutNote.stringValue = error.localizedDescription
            if suspended { app.registerShortcut() }
        }
        showShortcut()
    }

    /// The next key press with ⌘, ⌃ or ⌥ becomes the shortcut; Escape cancels.
    private func recordShortcut() {
        guard recorder == nil else { return }
        do { suspended = try app.suspendShortcut() }
        catch { shortcutNote.stringValue = error.localizedDescription; return }
        record.title = "Type the Shortcut…"
        shortcutNote.stringValue = "Press the keys together, with ⌘, ⌃ or ⌥. Esc cancels."
        recorder = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, event.window === self, self.isKeyWindow else {
                self?.cancelRecording()
                return event
            }
            self.finishRecording(event)
            return nil
        }
        if recorder == nil {
            finishRecording(nil)
            shortcutNote.stringValue = "Cannot start shortcut recording."
        }
    }

    func cancelRecording() {
        if recorder != nil { finishRecording(nil) }
    }

    private func finishRecording(_ event: NSEvent?) {
        if let recorder { NSEvent.removeMonitor(recorder) }
        recorder = nil
        defer { suspended = false }
        record.title = "Record Shortcut…"
        shortcutNote.stringValue = ""
        if let event, Int(event.keyCode) != kVK_Escape {
            let new = Shortcut(keyCode: event.keyCode, flags: event.modifierFlags)
            if new.valid { return use(new) }
            shortcutNote.stringValue = "A shortcut needs ⌘, ⌃ or ⌥."
        }
        if suspended { app.registerShortcut() }
    }

    private func capture(_ key: Preferences.Key, _ on: Bool) {
        preferences.set(on, key)
        app.configureIO()
    }

    @objc private func fieldChanged(_ field: NSTextField) {
        if field === denied {
            preferences.set(denied.stringValue.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }
                .filter { !$0.isEmpty }, .denied)
            app.configureIO()
        } else if (1...80).contains(device.stringValue.utf8.count) {
            preferences.set(device.stringValue, .device)
        } else {
            device.stringValue = preferences.device
            app.alert("A device label has 1 to 80 bytes.")
        }
    }

    private func showLogin() {
        let state = LoginItem.state(SMAppService.mainApp.status)
        login.state = state.on ? .on : .off
        loginNote.stringValue = state.note
    }

    private func launchAtLogin(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch { app.alert(error.localizedDescription) }
        showLogin()
    }

    private func installTool() {
        do {
            guard let helper = CommandLineTool.helper(in: Bundle.main.bundleURL) else { return }
            let path = try CommandLineTool.path(etc: URL(filePath: "/etc"), environment: ProcessInfo.processInfo.environment)
            let installed = try CommandLineTool.install(helper, into: CommandLineTool.folders(home: .homeDirectory), path: path)
            tool.stringValue = CommandLineTool.message(installed)
        } catch { tool.stringValue = error.localizedDescription }
    }

    // MARK: Storage

    private func updateStorageControls() {
        days.isEnabled = !storageBusy && retention != nil
        apply.isEnabled = days.isEnabled
        images.isEnabled = !storageBusy && locations != nil
        hoard.isEnabled = images.isEnabled
        disableArchive.isEnabled = images.isEnabled && locations?.archive.isEmpty == false
    }

    private func loadStorage() {
        guard !storageBusy else { return }
        locations = nil
        retention = nil
        storageBusy = true
        storage.stringValue = "Reading storage…"
        archive.stringValue = ""
        days.stringValue = ""
        Core.background({ (try StorageLocations.read(), try Retention.read()) }) { [weak self] result in
            guard let self else { return }
            defer { self.storageBusy = false }
            do {
                let (folders, policy) = try result.get()
                self.showLocations(folders)
                self.retention = policy
                self.days.integerValue = policy
            } catch { self.storage.stringValue = error.localizedDescription }
        }
    }

    private func applyRetention() {
        guard !storageBusy, let retention else { return }
        guard let value = Int(days.stringValue), (0...36500).contains(value) else {
            return app.alert("Enter a retention period of 0–36500 days.")
        }
        guard value != retention else { return }
        storageBusy = true
        if Retention.shortens(retention, to: value),
           !confirm("Keep regular history for \(value) days?", "This shortens retention from \(Retention.description(retention)). "
                    + "Older history can expire here and on connected devices.", action: "Apply") {
            storageBusy = false
            return
        }
        Core.background({ try Retention.apply(value, replacing: retention) }) { [weak self] result in
            guard let self else { return }
            defer { self.storageBusy = false }
            do {
                try result.get()
                self.retention = value
                self.app.cloud.modified()
            } catch let error as CoreError where error.code == .stale {
                self.retention = error.days
                self.days.stringValue = error.days.map(String.init) ?? ""
                self.app.alert("Retention changed to " + (error.days.map(Retention.description) ?? "an unknown value")
                               + ". Review it and apply your choice again.")
            } catch { self.app.alert(error.localizedDescription) }
        }
    }

    private func chooseDirectory(_ title: String) -> URL? {
        let picker = NSOpenPanel()
        picker.canChooseDirectories = true
        picker.canChooseFiles = false
        picker.canCreateDirectories = true
        picker.title = title
        return picker.runModal() == .OK ? picker.url : nil
    }

    private func showLocations(_ current: StorageLocations) {
        locations = current
        storage.stringValue = "Images: " + current.blobs
        archive.stringValue = "Archive: " + (current.archive.isEmpty ? "off" : current.archive)
    }

    private func chooseLocation(cold: Bool, disable: Bool = false) {
        guard !storageBusy, let locations else { return }
        storageBusy = true
        var next = locations
        if disable { next.archive = "" }
        else if let url = chooseDirectory("Choose a dedicated storage folder") {
            if cold { next.archive = url.path } else { next.blobs = url.path }
        }
        let from = cold ? locations.archive : locations.blobs
        let to = cold ? next.archive : next.blobs
        guard next != locations,
              confirm(disable ? "Disable the empty archive?" : cold ? "Move the archive?" : "Move encrypted images?",
                      "From \(from.isEmpty ? "off" : from)\nTo \(to.isEmpty ? "off" : to)",
                      action: disable ? "Disable" : "Move") else { storageBusy = false; return }
        let locks = app.locks
        authenticate("Change encrypted storage locations", cancelled: { [weak self] in self?.storageBusy = false }) { [weak self] _ in
            guard let self else { return }
            guard self.app.locks == locks else { self.storageBusy = false; return }
            self.progress.stringValue = "Changing storage…"
            Core.background({ try next.apply(replacing: locations) }) { result in
                self.storageBusy = false
                do {
                    let problems = try result.get()
                    self.app.problems.set(.paths, problems)
                    self.progress.stringValue = (["Storage updated."] + problems.map(\.message)).joined(separator: " ")
                } catch { self.progress.stringValue = error.localizedDescription }
                self.loadStorage()
            }
        }
    }

    private func migrate() {
        guard !importing, let root = chooseDirectory("Select Pesty’s folder containing store.json"),
              confirm("Import Pesty?", "History and pinboards will be scanned locally. Eligible history can sync if enabled. No source files will change.", action: "Import") else { return }
        let denied = app.denied
        importing = true
        progress.stringValue = "Importing and checking images…"
        DispatchQueue.global(qos: .utility).async {
            let result = Result { try Pesty.migrate(from: root, denied: denied, ocr: OCR.text(in:), capture: Core.call) }
            DispatchQueue.main.async {
                self.importing = false
                do {
                    let summary = try result.get()
                    self.progress.stringValue = summary.message
                    confirm("Pesty import finished", summary.message)
                    self.app.cloud.modified()
                } catch { self.app.alert(error.localizedDescription); self.progress.stringValue = "Import failed" }
            }
        }
    }
}

enum Retention {
    static func description(_ days: Int) -> String { days == 0 ? "forever" : "\(days) days" }
    static func shortens(_ days: Int, to value: Int) -> Bool { value != 0 && (days == 0 || value < days) }

    static func read() throws -> Int {
        guard let days = try Core.call(["op": "retention"])["days"] as? Int else { throw Failure("Unknown retention policy") }
        return days
    }

    static func apply(_ value: Int, replacing previous: Int) throws {
        try Core.call(["op": "retention", "days": value, "expectedDays": previous])
    }
}

struct StorageLocations: Equatable {
    var blobs: String
    var archive: String

    static func read() throws -> Self {
        let reply = try Core.call(["op": "storage"])
        return Self(blobs: try reply.required("blobs"), archive: reply.string("archive"))
    }

    func apply(replacing previous: Self) throws -> [Problems.Problem] {
        guard try Self.read() == previous else { throw CoreError(.stale, "The folders changed. Review them and try again.") }
        let reply = try Core.call(["op": "paths", "blobs": blobs, "archive": archive])
        guard reply["problems"] is [JSON] else { throw Failure("Invalid storage reply") }
        return Problems.parse(reply)
    }
}

/// A checkbox that reports its new state.
private func checkbox(_ title: String, _ changed: @escaping (Bool) -> Void) -> NSButton {
    weak var box: NSButton?
    let button = ActionButton(title) { changed(box?.state == .on) }
    button.setButtonType(.switch)
    box = button
    return button
}
