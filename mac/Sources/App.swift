import AppKit
import Carbon.HIToolbox
import Sparkle

final class HotKey {
    static let options: [(String, Int, Int)] = [
        ("⌘⌥V", kVK_ANSI_V, cmdKey | optionKey), ("⌘⇧V", kVK_ANSI_V, cmdKey | shiftKey),
        ("⌃⌥V", kVK_ANSI_V, controlKey | optionKey), ("⌘⌥C", kVK_ANSI_C, cmdKey | optionKey),
        ("⌃⇧V", kVK_ANSI_V, controlKey | shiftKey)
    ]
    private var reference: EventHotKeyRef?
    private(set) var registered: String?
    func install(_ index: Int) throws {
        guard Self.options.indices.contains(index) else { throw Failure("Unknown shortcut") }
        let choice = Self.options[index]
        var key: EventHotKeyRef?
        let id = EventHotKeyID(signature: 0x44524155, id: 1)
        guard RegisterEventHotKey(UInt32(choice.1), UInt32(choice.2), id, GetApplicationEventTarget(), 0, &key) == noErr else {
            throw Failure("Shortcut \(choice.0) is unavailable. Quit competing clipboard apps or choose another shortcut.")
        }
        if let reference { UnregisterEventHotKey(reference) }
        reference = key
        registered = choice.0
    }

    init() {
        var event = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, event, _ in
            var id = EventHotKeyID()
            guard GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                    nil, MemoryLayout<EventHotKeyID>.size, nil, &id) == noErr,
                  id.signature == 0x44524155 else { return OSStatus(eventNotHandledErr) }
            DispatchQueue.main.async { (NSApp.delegate as? App)?.toggleDrawer() }
            return noErr
        }, 1, &event, nil, nil)
    }
}

final class App: NSObject, NSApplicationDelegate {
    private let probe = CommandLine.arguments.contains("--idle-probe")
    private let status = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
    private let defaults = UserDefaults.standard
    private var message = "Offline • Local history"
    private var maintenance: Timer?
    private var ready = false
    lazy var hotkey = HotKey()
    private(set) var drawer: Drawer?

    func toggleDrawer() {
        guard ready, NSApp.modalWindow == nil else { return }
        if drawer == nil { drawer = Drawer(self) }
        drawer?.toggle()
    }

    func releaseDrawer(_ sender: Drawer) {
        if sender === drawer { drawer = nil }
    }

    lazy var settings = SettingsWindow(self)
    lazy var cloud = Cloud(self)
    var updater: SPUStandardUpdaterController?
    var paused: Bool { defaults.bool(forKey: "paused") }
    var denied: Set<String> { Set(defaults.stringArray(forKey: "denied") ?? []) }
    lazy var io = MacIO(agent: { [weak self] data in
        let result = Core.agent(data)
        do {
            let operation = (try JSONSerialization.jsonObject(with: data) as? JSON)?.string("op")
            if operation == "config", var reply = try JSONSerialization.jsonObject(with: result) as? JSON,
               reply["ok"] as? Bool == true {
                // AgentSocket runs on its own queue. Only the main thread touches AppKit.
                let state = DispatchQueue.main.sync { [weak self] in
                    (self?.hotkey.registered ?? "", self?.paused ?? true)
                }
                reply["shortcut"] = state.0
                reply["capturePaused"] = state.1
                reply["accessibility"] = AXIsProcessTrusted()
                return try JSONSerialization.data(withJSONObject: reply)
            }
            if operation == "stage" || operation == "archive.restore" {
                DispatchQueue.main.async { [weak self] in self?.localChange() }
            } else {
                DispatchQueue.main.async { [weak self] in self?.drawer?.refresh() }
            }
            return result
        } catch {
            return Data(#"{"ok":false,"error":"Invalid agent message","code":"invalid"}"#.utf8)
        }
    }, capture: { [weak self] request in
        do {
            try Core.call(request)
            DispatchQueue.main.async { [weak self] in self?.localChange() }
        } catch {
            DispatchQueue.main.async { [weak self] in self?.report(error.localizedDescription) }
        }
    }, report: { [weak self] message in self?.report(message) })

    func applicationDidFinishLaunching(_ notification: Notification) {
        status.button?.image = NSImage(systemSymbolName: "circle.hexagongrid.circle", accessibilityDescription: "Draupnir")
        installEditMenu()
        Core.background({ [probe] in
            if probe {
                let root = URL.temporaryDirectory.appending(path: UUID().uuidString)
                try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false,
                                                        attributes: [.posixPermissions: 0o700])
                let pair = try Core.call(["op": "keypair"])
                let key = try Core.call(["op": "keypair"]).required("privateKey")
                try Core.call(["op": "open", "key": key,
                               "publicKey": try pair.required("publicKey"), "device": "Probe",
                               "db": root.appending(path: "history.db").path, "blobs": root.appending(path: "Images").path])
            } else { try Core.open() }
        }) { [self] result in
            do {
                try result.get()
                refreshMenu()
                if probe {
                    FileHandle.standardOutput.write(Data("ready\n".utf8))
                    return
                }
                try cloud.restore()
                configureIO()
                try io.start(directory: Core.directory)
                ready = true
                do { try hotkey.install(defaults.integer(forKey: "shortcut")) }
                catch { report(error.localizedDescription, alert: true) }
                if let key = Bundle.main.object(forInfoDictionaryKey: "SUPublicEDKey") as? String,
                   Data(base64Encoded: key)?.count == 32 {
                    updater = SPUStandardUpdaterController(startingUpdater: true, updaterDelegate: nil, userDriverDelegate: nil)
                }
                NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(resume),
                    name: NSWorkspace.didWakeNotification, object: nil)
                for event in [NSWorkspace.willSleepNotification, NSWorkspace.sessionDidResignActiveNotification] {
                    NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(lock), name: event, object: nil)
                }
                DistributedNotificationCenter.default().addObserver(self, selector: #selector(lock),
                    name: Notification.Name("com.apple.screenIsLocked"), object: nil)
                maintenance = Timer.scheduledTimer(withTimeInterval: 3600, repeats: true) { [weak self] _ in self?.maintain() }
                resume()
            } catch {
                if probe { FileHandle.standardError.write(Data("Probe failed\n".utf8)); exit(1) }
                confirm("Could not start Draupnir", error.localizedDescription)
                NSApp.terminate(nil)
            }
        }
    }

    private func installEditMenu() {
        let bar = NSMenu(), edit = NSMenu(title: "Edit")
        let top = NSMenuItem()
        top.submenu = edit
        bar.addItem(NSMenuItem())
        bar.addItem(top)
        for (name, action, key) in [("Cut", #selector(NSText.cut(_:)), "x"),
                                    ("Copy", #selector(NSText.copy(_:)), "c"),
                                    ("Paste", #selector(NSText.paste(_:)), "v"),
                                    ("Select All", #selector(NSText.selectAll(_:)), "a")] {
            edit.addItem(withTitle: name, action: action, keyEquivalent: key)
        }
        NSApp.mainMenu = bar
    }

    func applicationWillTerminate(_ notification: Notification) {
        if ready { io.stop() }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if ready && !flag { toggleDrawer() }
        return true
    }

    @objc private func lock() { drawer?.hide() }
    @objc private func resume() { maintain(); cloud.schedule(0) }

    private func maintain() {
        Core.background({ try Core.call(["op": "maintain"]) }) { [weak self] result in
            do {
                let response = try result.get()
                if let warning = response["warning"] as? String { self?.report(warning) }
            } catch { self?.report(error.localizedDescription) }
        }
    }

    func configureIO() {
        io.configure(paused: paused, ignoreRemote: defaults.bool(forKey: "ignoreRemote"),
                     deniedBundles: denied, suspendFullscreen: defaults.bool(forKey: "fullscreen"))
    }

    func togglePause() {
        defaults.set(!paused, forKey: "paused")
        configureIO()
        drawer?.updatePause()
        refreshMenu()
    }

    /// The latest event worth a line: a paste that went wrong, a copy kept as a
    /// possible secret. Shown in the menu and, for two minutes, in the drawer. Never modal.
    private var latest: (text: String, time: Date)?
    var recentStatus: String? {
        guard let latest, latest.time.timeIntervalSinceNow > -120 else { return nil }
        return latest.text
    }

    func status(_ text: String) {
        latest = (text, .now)
        message = text
        refreshMenu()
    }

    func pasted(_ result: Result<Paste.Outcome, Error>) {
        do {
            let outcome = try result.get()
            switch outcome.status {
            case .restored where outcome.delivered == false:
                status("Pasted, but the app did not ask for the content. Check the destination.")
            case .superseded where outcome.delivered == false:
                status("The clipboard changed during the paste. Check the destination.")
            case .restored, .superseded: break
            case .restoreFailed: status("Pasted, but the previous clipboard could not be put back.")
            case .kept: status("Pasted. The clip stays on the clipboard.")
            case .cleared: status("Pasted. The clipboard was cleared, because its previous content could not be put back.")
            }
        } catch {
            status(error.localizedDescription)
        }
    }

    func report(_ value: String, alert: Bool = false) {
        message = value
        refreshMenu()
        if alert { confirm("Draupnir", value) }
    }

    func showSettings() {
        NSApp.activate()
        settings.present()
    }

    func change(_ request: JSON) { Core.background({ try Core.call(request) }, then: changed) }

    func changed(_ result: Result<JSON, Error>) {
        do { _ = try result.get(); localChange() }
        catch { report(error.localizedDescription, alert: true) }
    }

    private func localChange() {
        drawer?.refresh()
        cloud.modified()
    }

    func refreshMenu() {
        let menu = NSMenu()
        menu.addItem(ActionItem("Show Draupnir") { [weak self] in self?.toggleDrawer() })
        menu.addItem(ActionItem(paused ? "Resume capture" : "Pause capture") { [weak self] in self?.togglePause() })
        menu.addItem(ActionItem("Delete last item…") { [weak self] in
            Core.background({ try Core.call(["op": "list", "limit": 1]) }) { result in
                do {
                    let response = try result.get()
                    guard let id = (response["items"] as? [JSON])?.first?.string("id") else {
                        confirm("No items", "History is empty."); return
                    }
                    if confirm("Delete the latest regular item?", "This bypasses archival.", action: "Delete") {
                        self?.change(["op": "delete", "id": id])
                    }
                } catch { self?.report(error.localizedDescription, alert: true) }
            }
        })
        menu.addItem(.separator())
        menu.addItem(withTitle: message, action: nil, keyEquivalent: "")
        menu.addItem(ActionItem("Settings…", key: ",") { [weak self] in self?.showSettings() })
        menu.addItem(ActionItem("Quit Draupnir", key: "q") { NSApp.terminate(nil) })
        status.menu = menu
        status.button?.toolTip = message
        status.button?.appearsDisabled = paused
    }
}
