import AppKit
import ServiceManagement

final class SettingsWindow: NSWindow {
    private unowned let app: App
    private var preferences: Preferences { app.profile.preferences }
    private let shortcut = NSPopUpButton()
    private let remote = NSButton(checkboxWithTitle: "Ignore Universal Clipboard", target: nil, action: nil)
    private let fullscreen = NSButton(checkboxWithTitle: "Pause in fullscreen apps", target: nil, action: nil)
    private let updates = NSButton(checkboxWithTitle: "Check for updates automatically", target: nil, action: nil)
    private let login = NSButton(checkboxWithTitle: "Launch at login", target: nil, action: nil)
    private let denied = NSTextField()
    private let device = NSTextField()
    private let days = NSTextField()
    private let storage = label("", 12, .secondaryLabelColor)
    private let archive = label("", 12, .secondaryLabelColor)
    private let progress = label("", 12, .secondaryLabelColor)
    private var importing = false
    private var initialDays = 30

    init(_ app: App) {
        self.app = app
        super.init(contentRect: NSRect(x: 0, y: 0, width: 610, height: 610),
                   styleMask: [.titled, .closable], backing: .buffered, defer: false)
        title = "Draupnir Settings"
        isReleasedWhenClosed = false
        sharingType = .none
        center()
        shortcut.addItems(withTitles: HotKey.options.map { $0.0 })
        let check = ActionButton("Check now") { [weak app] in app?.updater?.checkForUpdates(nil) }
        check.isEnabled = app.updater != nil
        updates.isEnabled = app.updater != nil
        denied.placeholderString = "Comma-separated bundle IDs"
        denied.widthAnchor.constraint(equalToConstant: 396).isActive = true
        days.widthAnchor.constraint(equalToConstant: 56).isActive = true
        device.widthAnchor.constraint(equalToConstant: 200).isActive = true
        let apply = ActionButton("Apply changes") { [weak self] in self?.apply() }
        let access = ActionButton("Accessibility…") {
            _ = AXIsProcessTrustedWithOptions(["AXTrustedCheckOptionPrompt": true] as CFDictionary)
        }
        let images = ActionButton("Image location…") { [weak self] in self?.chooseLocation(cold: false) }
        let hoard = ActionButton("Archive location…") { [weak self] in self?.chooseLocation(cold: true) }
        let grant = ActionButton("Allow CLI archive access for 15 minutes") { [weak app] in
            authenticate("Grant temporary archive search and restore access") { _ in app?.change(["op": "grantArchive"]) }
        }
        let migrate = ActionButton("Import Pesty…") { [weak self] in self?.migrate() }
        func cloud(_ title: String, _ operation: String) -> ActionButton {
            ActionButton(title) { [weak app] in app?.cloud.prompt(operation) }
        }
        let stack = column([
            label("Capture", 16, .labelColor, .semibold),
            row([label("Shortcut"), shortcut, login, access]),
            row([remote, fullscreen]),
            row([label("Excluded apps"), denied]),
            row([label("Device label"), device, label("After restart", 12, .secondaryLabelColor)]),
            row([label("Retention in days"), days, label("0 keeps regular history forever", 12, .secondaryLabelColor)]),
            row([updates, check, apply]),
            label("Encrypted storage", 16, .labelColor, .semibold),
            row([images, storage]), row([hoard, archive]), row([migrate, grant]), progress,
            label("Cloud Sync", 16, .labelColor, .semibold), app.cloud.status,
            row([cloud("First device…", "bootstrap"), cloud("Join…", "join"),
                 cloud("Enable…", "enable"), cloud("Disable…", "disable")]),
            row([cloud("Pair device…", "pair"), cloud("Recovery…", "recovery"),
                 cloud("Revoke…", "revoke"), cloud("Forget…", "forget")])
        ], spacing: 10)
        stack.translatesAutoresizingMaskIntoConstraints = false
        contentView?.addSubview(stack)
        if let contentView {
            NSLayoutConstraint.activate([stack.leadingAnchor.constraint(equalTo: contentView.leadingAnchor, constant: 26),
                                        stack.topAnchor.constraint(equalTo: contentView.topAnchor, constant: 22)])
        }
        for view in [storage, archive] { view.widthAnchor.constraint(equalToConstant: 366).isActive = true }
        for view in [progress, app.cloud.status] { view.widthAnchor.constraint(equalToConstant: 540).isActive = true }
        setContentSize(NSSize(width: 610, height: stack.fittingSize.height + 48))
    }

    func present() {
        shortcut.selectItem(at: preferences.integer(.shortcut) ?? 0)
        remote.state = preferences.bool(.ignoreRemote) ? .on : .off
        fullscreen.state = preferences.bool(.fullscreen) ? .on : .off
        login.state = SMAppService.mainApp.status == .enabled ? .on : .off
        updates.state = app.updater?.updater.automaticallyChecksForUpdates == true ? .on : .off
        denied.stringValue = app.denied.sorted().joined(separator: ", ")
        device.stringValue = preferences.device
        storage.stringValue = preferences.blobs(in: app.profile.directory)
        archive.stringValue = preferences.archive.isEmpty ? "Disabled" : preferences.archive
        days.stringValue = ""
        Core.background({ try Core.call(["op": "retention"]) }) { [weak self] result in
            do {
                guard let value = try result.get()["days"] as? Int else { throw Failure("Unknown retention policy") }
                self?.initialDays = value
                self?.days.integerValue = value
            } catch { self?.app.alert(error.localizedDescription) }
        }
        makeKeyAndOrderFront(nil)
    }

    private func apply() {
        guard let value = Int(days.stringValue), (0...36500).contains(value),
              (1...80).contains(device.stringValue.utf8.count) else {
            confirm("Check settings", "Enter a device name and a retention period of 0–36500 days.")
            return
        }
        guard confirm("Apply capture and retention changes?", "Shorter retention can expire older history, including on connected devices.", action: "Apply") else { return }
        do {
            if shortcut.indexOfSelectedItem != preferences.integer(.shortcut) ?? 0 {
                try app.installShortcut(shortcut.indexOfSelectedItem)
                preferences.set(shortcut.indexOfSelectedItem, .shortcut)
            }
            preferences.set(remote.state == .on, .ignoreRemote)
            preferences.set(fullscreen.state == .on, .fullscreen)
            preferences.set(denied.stringValue.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }, .denied)
            preferences.set(device.stringValue, .device)
            app.configureIO()
            app.updater?.updater.automaticallyChecksForUpdates = updates.state == .on
            if value != initialDays {
                Core.background({ try Core.call(["op": "retention", "days": value]) }) { [weak self] result in
                    if case .success = result { self?.initialDays = value }
                    self?.app.changed(result)
                }
            }
            if login.state == .on && SMAppService.mainApp.status != .enabled { try SMAppService.mainApp.register() }
            else if login.state == .off && SMAppService.mainApp.status == .enabled { try SMAppService.mainApp.unregister() }
            progress.stringValue = "Capture settings applied"
        } catch { app.alert(error.localizedDescription) }
    }

    private func chooseDirectory(_ title: String) -> URL? {
        let picker = NSOpenPanel()
        picker.canChooseDirectories = true
        picker.canChooseFiles = false
        picker.canCreateDirectories = true
        picker.title = title
        return picker.runModal() == .OK ? picker.url : nil
    }

    private func chooseLocation(cold: Bool) {
        guard let url = chooseDirectory("Choose a dedicated storage folder"),
              confirm("Move encrypted storage?", url.path, action: "Move") else { return }
        authenticate("Change encrypted storage locations") { [weak self] _ in
            guard let self else { return }
            let blobs = cold ? self.preferences.blobs(in: self.app.profile.directory) : url.path
            let archive = cold ? url.path : self.preferences.archive
            self.progress.stringValue = "Changing storage…"
            Core.background({ try Core.call(["op": "paths", "blobs": blobs, "archive": archive]) }) { result in
                do {
                    _ = try result.get()
                    self.preferences.set(blobs, .blobs)
                    self.preferences.set(archive, .archive)
                    self.storage.stringValue = blobs
                    self.archive.stringValue = archive
                    self.progress.stringValue = "Storage updated"
                } catch { self.progress.stringValue = error.localizedDescription }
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
