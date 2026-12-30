import AppKit
import Carbon.HIToolbox
import CryptoKit
import LocalAuthentication
import Sparkle

final class HotKey {
    private let register: (Shortcut) throws -> EventHotKeyRef
    private let unregister: (EventHotKeyRef) throws -> Void
    private var current: (shortcut: Shortcut, reference: EventHotKeyRef)?
    private(set) var registered: String?

    func install(_ shortcut: Shortcut, title: String) throws {
        guard shortcut.valid else { throw Failure("A shortcut needs ⌘, ⌃ or ⌥.") }
        if current?.shortcut == shortcut { registered = title; return }
        let key = try register(shortcut)
        do {
            _ = try suspend()
        } catch {
            let original = error
            do { try unregister(key) }
            catch { throw Failure("Two shortcuts may be active. Reopen Draupnir. " + error.localizedDescription) }
            throw original
        }
        current = (shortcut, key)
        registered = title
    }

    func suspend() throws -> Bool {
        guard let current else { return false }
        try unregister(current.reference)
        self.current = nil
        registered = nil
        return true
    }

    init(register: @escaping (Shortcut) throws -> EventHotKeyRef, unregister: @escaping (EventHotKeyRef) throws -> Void) {
        self.register = register
        self.unregister = unregister
    }

    convenience init() {
        var event = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let handler = InstallEventHandler(GetApplicationEventTarget(), { _, event, _ in
            var id = EventHotKeyID()
            guard GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                    nil, MemoryLayout<EventHotKeyID>.size, nil, &id) == noErr,
                  id.signature == 0x44524155 else { return OSStatus(eventNotHandledErr) }
            DispatchQueue.main.async { (NSApp.delegate as? App)?.toggleDrawer() }
            return noErr
        }, 1, &event, nil, nil)
        self.init(register: { shortcut in
            guard handler == noErr else { throw Failure("Cannot receive drawer shortcuts (\(handler)). Reopen Draupnir.") }
            var key: EventHotKeyRef?
            let id = EventHotKeyID(signature: 0x44524155, id: 1)
            let result = RegisterEventHotKey(UInt32(shortcut.keyCode), UInt32(shortcut.modifiers), id, GetApplicationEventTarget(), 0, &key)
            guard result == noErr, let key else { throw Failure("Shortcut unavailable (\(result)). Choose another shortcut.") }
            return key
        }, unregister: { key in
            let result = UnregisterEventHotKey(key)
            guard result == noErr else { throw Failure("Cannot release the drawer shortcut (\(result)).") }
        })
    }
}

final class App: NSObject, NSApplicationDelegate, NSMenuDelegate {
    let profile: Profile
    private let statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
    private var preferences: Preferences { profile.preferences }
    private var message = "Offline • Local history"
    private var maintenance: Timer?
    private var ready = false
    private var instance: InstanceLock?
    private lazy var hotkey = HotKey()
    private(set) var drawer: Drawer?
    lazy var problems: Problems = {
        let problems = Problems(saved: preferences.dictionary(.problems),
                                save: { [preferences] in preferences.set($0, .problems) },
                                notify: { [weak self] in self?.notify($0) })
        problems.changed = { [weak self] in
            self?.refreshMenu()
            self?.settingsWindow?.problemsChanged()
        }
        return problems
    }()

    init(profile: Profile, hotkey: HotKey? = nil) {
        self.profile = profile
        super.init()
        if let hotkey { self.hotkey = hotkey }
    }

    func toggleDrawer() {
        // While a dialog waits for an answer, the shortcut brings it to the front instead.
        if let dialog = NSApp.modalWindow {
            NSApp.activate()
            dialog.makeKeyAndOrderFront(nil)
            return
        }
        guard ready else { return }
        if drawer == nil { drawer = Drawer(self) }
        drawer?.toggle()
        if drawer?.isVisible == true { cloud.syncNow() }
    }

    func releaseDrawer(_ sender: Drawer) {
        if sender === drawer { drawer = nil }
    }

    /// Made the first time Settings opens.
    private var settingsWindow: SettingsWindow?
    var settings: SettingsWindow {
        if let settingsWindow { return settingsWindow }
        let window = SettingsWindow(self)
        settingsWindow = window
        return window
    }
    lazy var vault = VaultSession { context, reason, done in evaluate(context, reason, done: done) }
    lazy var cloud: Cloud = {
        let cloud = Cloud(self)
        cloud.changed = { [weak self] in self?.settingsWindow?.syncChanged() }
        cloud.devicesChanged = { [weak self] in self?.settingsWindow?.syncDevicesChanged() }
        return cloud
    }()
    var updater: SPUStandardUpdaterController?
    var paused: Bool { preferences.bool(.paused) || !waitingFor.isEmpty }
    var denied: Set<String> { Set(preferences.strings(.denied)) }
    lazy var io = MacIO(board: profile.pasteboard, agent: { [weak self] data in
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
            // Only changes reach the drawer; reads leave it as it is.
            switch operation {
            case "stage", "archive.restore": DispatchQueue.main.async { [weak self] in self?.historyChanged() }
            case "slot.put", "slot.delete", "paste-once": DispatchQueue.main.async { [weak self] in self?.drawer?.changed() }
            default: break
            }
            return result
        } catch {
            return Data(#"{"ok":false,"error":"Invalid agent message","code":"invalid"}"#.utf8)
        }
    }, capture: { [weak self] event in
        guard case .captured(let request, let transfer) = event else {
            return DispatchQueue.main.async { [weak self] in self?.captureChanged(event) }
        }
        // On the capture queue, so captures reach history in copy order.
        let result = Result { try Core.call(request) }
        DispatchQueue.main.async { [weak self] in self?.captured(result, transfer: transfer) }
    }, agentProblem: { [weak self] message in
        DispatchQueue.main.async { [weak self] in self?.problems.report(.agents, code: "error", message) }
    }, audit: { [weak self] request in
        try Core.call(request)
        DispatchQueue.main.async { [weak self] in self?.drawer?.changed() }
    })

    /// Copies not saved since the user last dismissed them, by reason.
    private lazy var skipped = preferences.dictionary(.skipped) as? [String: Int] ?? [:]

    private var pendingTransfer: ClipboardWatcher.Transfer?
    private(set) var transferNotice: String? {
        didSet { drawer?.updateTransfer() }
    }

    func dismissTransferFailure() {
        if pendingTransfer == nil { transferNotice = nil }
    }

    var transferPending: Bool { pendingTransfer != nil }

    /// The main thread receives results from both the board and processing queues.
    /// Only the latest transfer may change the banner, even if an earlier save finishes late.
    private func finishCapture(_ transfer: ClipboardWatcher.Transfer?, code: String, failure: String? = nil) {
        guard transfer != nil || failure != nil else { return }
        var event: JSON = ["time": Date(), "code": code, "remote": transfer != nil]
        if let transfer {
            event["elapsedMs"] = (DispatchTime.now().uptimeNanoseconds - transfer.started.uptimeNanoseconds) / 1_000_000
            if pendingTransfer == transfer {
                pendingTransfer = nil
                transferNotice = failure
            }
        }
        preferences.captureEvents.append(event)
    }

    func captured(_ result: Result<JSON, Error>, transfer: ClipboardWatcher.Transfer?) {
        do {
            announce(try result.get())
            finishCapture(transfer, code: "saved")
            historyChanged()
        } catch {
            finishCapture(transfer, code: "save." + (error.coreCode?.rawValue ?? "error"),
                          failure: "Universal Clipboard copy could not be saved. Check Problems before copying again.")
            if error.coreCode == .storageUnavailable {
                skip("Attachment storage is unavailable. Reconnect the image drive and copy again.")
            } else {
                skip("History could not save the copy.")
                problems.report(.history, code: error.coreCode?.rawValue ?? "error", error.localizedDescription)
            }
        }
    }

    /// Say where a new clip went when it is not ordinary history, so it never just disappears.
    func announce(_ capture: JSON) {
        switch capture.string("class") {
        case "private": status("Kept on this Mac only, as a possible secret.")
        case "secret": status("Moved to the Sensitive Vault.")
        default: break
        }
    }

    func captureChanged(_ event: ClipboardWatcher.Event) {
        switch event {
        case .captured: break
        case .pending(let transfer):
            pendingTransfer = transfer
            transferNotice = "Waiting for Universal Clipboard… The cards below are earlier copies. You can copy again."
        case .cancelled(let transfer):
            // Exclusions and privacy pauses leave no diagnostic record.
            if pendingTransfer == transfer {
                pendingTransfer = nil
                transferNotice = nil
            }
        case .cleanupFailed(true):
            problems.report(.cleanup, code: "error", "Could not verify an expired concealed copy for cleanup. Draupnir will retry.")
        case .cleanupFailed(false): problems.clear(.cleanup)
        case .missedDuringLock:
            transferNotice = "Clipboard changed while capture was suspended. Copy again to save it."
        case .interrupted(let transfer):
            if pendingTransfer == transfer {
                pendingTransfer = nil
                transferNotice = "Capture paused during a Universal Clipboard transfer. Copy again when capture resumes."
            }
        case .skipped(let reason, let transfer):
            let message: String
            switch reason {
            case .tooLarge: message = "Too large to keep."
            case .unreadable: message = "Could not be read."
            case .unsupported: message = "In a format Draupnir does not keep."
            case .backlog: message = "Arrived while earlier images were still being saved."
            case .unknownOrigin: message = "Copied while no app could be named, so excluded apps could not be checked."
            case .localTimeout: message = "An app took too long to supply a copy. Copy it again."
            case .remoteUnavailable: message = "The copy did not arrive. Copy it again on the sending device."
            }
            finishCapture(transfer, code: reason.rawValue, failure: "Universal Clipboard failed. " + message)
            skip(message)
        case .access(.allowed), .access(.undecided): problems.clear(.clipboard)
        case .access(let state):
            let setting = state == .ask ? "Ask" : "Deny"
            problems.report(.clipboard, code: "error",
                            "Draupnir cannot save copies: Paste from Other Apps is set to \(setting) for Draupnir. "
                            + "Choose Allow in System Settings › Privacy & Security.",
                            action: .init(title: "Open Privacy & Security…") {
                // The pane's own address; a direct link to the setting is not documented.
                if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security") { NSWorkspace.shared.open(url) }
            })
        }
    }

    /// Count a copy that was not saved, until the user dismisses the list.
    private func skip(_ reason: String) {
        skipped[reason, default: 0] += 1
        preferences.set(skipped, .skipped)
        showSkipped()
    }

    private func showSkipped() {
        guard !skipped.isEmpty else { return problems.clear(.capture) }
        let lines = skipped.sorted { $0.key < $1.key }.map { "\($0.value) × \($0.key)" }
        problems.report(.capture, code: "error", "Copies not saved: " + lines.joined(separator: " "),
                        action: .init(title: "Dismiss") { [weak self] in
            self?.preferences.set(nil, .skipped)
            self?.skipped = [:]
            self?.problems.clear(.capture)
        })
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        statusItem.button?.image = NSImage(systemSymbolName: "circle.hexagongrid.circle", accessibilityDescription: "Draupnir")
        installEditMenu()
        refreshMenu()
        do {
            instance = try InstanceLock(directory: profile.directory)
        } catch {
            if profile.probe { probeFailed(error) }
            confirm("Could not start Draupnir", error.localizedDescription)
            return NSApp.terminate(nil)
        }
        // Before the first attempt, so an unlock during it counts. Delivered immediately,
        // because AppKit can hold distributed notifications back from a background app.
        DistributedNotificationCenter.default().addObserver(self, selector: #selector(unlocked(_:)),
            name: Notification.Name("com.apple.screenIsUnlocked"), object: nil, suspensionBehavior: .deliverImmediately)
        opener.start()
    }

    @objc private func unlocked(_ notification: Notification) { opener.unlocked() }

    private lazy var opener: HistoryOpener = .init(open: { [profile] in try Startup.open(profile) }, waiting: { [weak self] in
        self?.problems.report(.keychain, code: "error", "The Keychain is locked. History opens when this Mac is unlocked.",
                              action: .init(title: "Try Again") { [weak self] in self?.opener.unlocked() })
    }, finished: { [weak self] result in
        self?.problems.clear(.keychain)
        do { self?.started(try result.get()) } catch { self?.recover(from: error) }
    })

    /// The footprint probe has nobody to answer a dialog.
    private func probeFailed(_ error: Error) -> Never {
        FileHandle.standardError.write(Data("Probe failed: \(error.localizedDescription)\n".utf8))
        exit(1)
    }

    /// The footprint probe has started like the app: open and close the drawer once, then report.
    private func finishProbe() {
        toggleDrawer()
        DispatchQueue.main.asyncAfter(deadline: .now() + 1) { [weak self] in
            self?.drawer?.hide()
            FileHandle.standardOutput.write(Data("ready\n".utf8))
        }
    }

    /// History could not be opened. Explain, and offer the one way forward that exists.
    private func recover(from error: Error) {
        if profile.probe { probeFailed(error) }
        if error is Startup.MissingHistoryKey || error.coreCode == .unauthorized {
            let fresh = confirm("Draupnir cannot open your clipboard history",
                                "\(error.localizedDescription)\n\nIf this Mac’s Keychain was restored from a backup, quit and restore the "
                                + "original Keychain. Otherwise Draupnir can keep the old history and start fresh in a separate image "
                                + "folder. Archiving and sync will be off. The pairing stays saved until you choose what to do.",
                                action: "Move Aside and Start Fresh", cancel: "Quit")
            guard fresh else { return NSApp.terminate(nil) }
            do {
                let stamp = DateFormatter()
                stamp.locale = Locale(identifier: "en_US_POSIX")
                stamp.dateFormat = "yyyyMMdd-HHmmss"
                let moved = try Startup.moveAside(profile, stamp: stamp.string(from: .now))
                status("The old history was kept as \(moved.lastPathComponent) in the Draupnir folder.")
                opener.start()
            } catch {
                confirm("Could not move the old history aside", error.localizedDescription)
                NSApp.terminate(nil)
            }
        } else if error.coreCode == .newerSchema {
            confirm("Update Draupnir", "This clipboard history was written by a newer version of Draupnir. "
                    + "Install the latest version to open it. Nothing was changed.")
            NSApp.terminate(nil)
        } else if confirm("Could not open your clipboard history", error.localizedDescription, action: "Try Again", cancel: "Quit") {
            opener.start()
        } else {
            NSApp.terminate(nil)
        }
    }

    private func started(_ opened: Startup.Opened) {
        problems.set(.history, opened.problems)
        showSkipped()
        vaultKeys = opened.vault
        vaultChanged(reason: opened.vaultReason)
        cloud.restore()
        seedExcludedApps()
        configureIO()
        io.startCapture()
        if let instance {
            do { try io.listen(instance); problems.clear(.agents) }
            catch { problems.report(.agents, code: "error", "Agents cannot reach Draupnir. \(error.localizedDescription)") }
        }
        ready = true
        refreshMenu()
        registerShortcut()
        NotificationCenter.default.addObserver(self, selector: #selector(layoutChanged),
            name: NSTextInputContext.keyboardSelectionDidChangeNotification, object: nil)
        if let key = Bundle.main.object(forInfoDictionaryKey: "SUPublicEDKey") as? String,
           Data(base64Encoded: key)?.count == 32 {
            // The probe loads the updater but never lets it reach the network.
            updater = SPUStandardUpdaterController(startingUpdater: !profile.probe, updaterDelegate: nil, userDriverDelegate: nil)
        }
        for event in [NSWorkspace.didWakeNotification, NSWorkspace.sessionDidBecomeActiveNotification] {
            NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(resume(_:)), name: event, object: nil)
        }
        for event in [NSWorkspace.willSleepNotification, NSWorkspace.sessionDidResignActiveNotification] {
            NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(lock(_:)), name: event, object: nil)
        }
        DistributedNotificationCenter.default().addObserver(self, selector: #selector(lock(_:)),
            name: Notification.Name("com.apple.screenIsLocked"), object: nil)
        DistributedNotificationCenter.default().addObserver(self, selector: #selector(resume(_:)),
            name: Notification.Name("com.apple.screenIsUnlocked"), object: nil)
        maintenance = Timer.scheduledTimer(withTimeInterval: 3600, repeats: true) { [weak self] _ in self?.maintain() }
        resume()
        if profile.probe { finishProbe() }
    }

    func installEditMenu() {
        let bar = NSMenu(), edit = NSMenu(title: "Edit")
        let top = NSMenuItem()
        top.submenu = edit
        bar.addItem(NSMenuItem())
        bar.addItem(top)
        edit.addItem(withTitle: "Undo", action: Selector(("undo:")), keyEquivalent: "z")
        edit.addItem(withTitle: "Redo", action: Selector(("redo:")), keyEquivalent: "Z")
        edit.addItem(.separator())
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
        deletions.finish()
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if ready && !flag { toggleDrawer() }
        return true
    }

    /// Counts locks, sleeps and session resignations, so work started
    /// before one (a pairing code on its way, say) is not shown after it.
    private(set) var locks = 0

    // A wake can precede screen unlock. Wait for every corresponding resume.
    private var waitingFor = Set<Notification.Name>()

    @objc func lock(_ notification: Notification? = nil) {
        switch notification?.name {
        case NSWorkspace.willSleepNotification: waitingFor.insert(NSWorkspace.didWakeNotification)
        case NSWorkspace.sessionDidResignActiveNotification: waitingFor.insert(NSWorkspace.sessionDidBecomeActiveNotification)
        default: waitingFor.insert(Notification.Name("com.apple.screenIsUnlocked"))
        }
        locks += 1
        settingsWindow?.cancelRecording()
        cloud.pairingPanel?.withdraw()
        if !io.clearConcealed() { status("Clearing the concealed copy as soon as the current clipboard operation ends.") }
        drawer?.hide()
        vault.end()
        if ready { refreshMenu() }
    }

    /// Wake, unlock and session activation start a new interval. Launch and
    /// manual sync retries have no notification and keep existing connections.
    @objc func resume(_ notification: Notification? = nil) {
        io.resume(newSession: notification != nil)
        if let notification, waitingFor.remove(notification.name) != nil, waitingFor.isEmpty {
            configureIO()
            if ready { refreshMenu() }
        }
        problems.checkDeadlines()
        if cloud.state == .unknown { cloud.restore() }
        maintain()
        cloud.syncNow()
    }

    /// Hourly, and again at once while the core has more to do. Each call is
    /// a bounded batch, and other core requests queued meanwhile go first.
    /// Items that failed to archive are picked again first, so after a
    /// failure the next attempt waits for the hourly run instead of spinning.
    /// While it is unknown whether sync is on, maintenance waits: expiring
    /// with the wrong mode can delete what sync still has to send.
    private func maintain() {
        guard let batch = cloud.maintenanceBatch() else { return }
        Core.background(batch) { [weak self] result in
            guard let self else { return }
            do {
                let reply = try result.get()
                guard let more = reply["more"] as? Bool, reply["problems"] is [JSON] else {
                    throw Failure("Invalid maintenance reply")
                }
                let found = Problems.parse(reply)
                problems.set(.maintenance, found)
                if !more && found.isEmpty {
                    for source in [Problems.Source.deletion, .archive, .mutation, .paths] {
                        if problems.entries[source]?.allSatisfy({ $0.code == "storage_unavailable" }) == true {
                            problems.clear(source)
                        }
                    }
                }
                if more && !found.contains(where: { $0.code == "archive_failed" }) { maintain() }
            } catch is Cloud.Superseded {
                maintain()
            } catch {
                problems.report(.maintenance, code: error.coreCode?.rawValue ?? "error", error.localizedDescription)
            }
        }
    }

    /// The keys the vault is bound to; nil while it is unavailable.
    private(set) var vaultKeys: VaultKeys?
    private var resettingVault = false

    /// The Sensitive Vault became unavailable (with the reason) or ready (nil).
    private func vaultChanged(reason: String?) {
        guard let reason else { return problems.clear(.vault) }
        problems.report(.vault, code: CoreError.Code.vaultUnavailable.rawValue, "The Sensitive Vault is unavailable. \(reason)",
                        action: .init(title: "Reset Sensitive Vault…") { [weak self] in self?.resetVault() })
    }

    /// Disable the current session. Launch checks key presence, tags and the
    /// hardware binding again, so a restored Keychain can recover the vault.
    private func vaultDamaged(_ damage: VaultKeyDamage) {
        guard vaultKeys?.tag == damage.tag else { return }
        vault.end()
        vaultKeys = nil
        if damage.kind == .mismatched {
            preferences.set(Array(Set(preferences.strings(.vaultDamaged)).union([damage.tag])).sorted(), .vaultDamaged)
        }
        vaultChanged(reason: damage.localizedDescription + " New possible secrets stay Private.")
    }

    /// A vault operation failed. Keychain and Secure Enclave failures end the
    /// session, so the next use asks again; a missing or wrong key is damage.
    func vaultResult<T>(_ result: Result<T, Error>, context: LAContext?) {
        guard let context, case .failure(let error) = result else { return }
        if let damage = error as? VaultKeyDamage { return vaultDamaged(damage) }
        if error.coreCode == nil, vault.context === context { vault.end() }
    }

    /// Discard the vault's entries and give it new keys, after saying what is lost and authenticating.
    private func resetVault() {
        guard !resettingVault else { return }
        resettingVault = true
        let started = locks
        Core.background({ try Core.call(["op": "vaultSummary"]) }) { [weak self] result in
            guard let self else { return }
            let entries: String
            switch result.map({ $0["count"] as? Int }) {
            case .success(1?): entries = "its 1 entry"
            case .success(let count?): entries = "its \(count) entries"
            // The count is only for the warning; the reset itself does not depend on it.
            case .success(nil), .failure: entries = "all its entries"
            }
            guard started == locks, confirm("Reset the Sensitive Vault?",
                          "This deletes \(entries) on this Mac; they cannot be recovered. If this Mac’s Keychain was "
                          + "restored from a backup, or the problem may be temporary, quit and reopen Draupnir instead.",
                          action: "Reset"), started == locks else { resettingVault = false; return }
            let db = Startup.database(in: profile.directory)
            let keys = profile.keys, usesEnclave = profile.enclave != nil
            authenticate("Reset the Sensitive Vault", cancelled: { [weak self] in self?.resettingVault = false }) { [weak self] context in
                guard let self, self.locks == started else { self?.resettingVault = false; return }
                self.vault.end()
                Core.background({
                    var enclave: (() throws -> Startup.EnclaveKey)?
                    if #available(macOS 26, *), usesEnclave {
                        enclave = {
                            let key = try VaultEnclave.create(context)
                            return .init(representation: key.dataRepresentation, publicKey: key.publicKey.rawRepresentation,
                                         decapsulate: { try key.decapsulate($0) })
                        }
                    }
                    return try Startup.resetVault(db: db, store: keys, context: context, enclave: enclave)
                }) { [weak self] result in
                    guard let self else { return }
                    self.resettingVault = false
                    do {
                        let reset = try result.get()
                        self.vaultKeys = reset.keys
                        self.preferences.set(nil, .vaultDamaged)
                        self.vaultChanged(reason: nil)
                        if let unfinished = reset.unfinished { self.problems.report(.vault, code: "error", unfinished) }
                        self.status("The Sensitive Vault was reset.")
                    } catch { self.alert(error.localizedDescription) }
                }
            }
        }
    }

    /// The saved drawer shortcut; a preset number from earlier versions, or the first preset.
    var shortcut: Shortcut {
        Shortcut(saved: preferences.dictionary(.hotkey)) ?? Shortcut.preset(preferences.integer(.shortcut) ?? 0)
    }

    /// Register the saved drawer shortcut. A failure stays in the Problems list until a shortcut works.
    func registerShortcut() {
        do { try hotkey.install(shortcut, title: title(of: shortcut)) } catch {
            problems.report(.shortcut, code: "error", error.localizedDescription,
                            action: .init(title: "Choose Another Shortcut…") { [weak self] in self?.showSettings() })
            return
        }
        problems.clear(.shortcut)
    }

    /// Use and save a new drawer shortcut; the old one stays when it cannot be registered.
    func installShortcut(_ new: Shortcut, preset: Int? = nil) throws {
        try hotkey.install(new, title: title(of: new))
        preferences.set(preset == nil ? new.saved : nil, .hotkey)
        preferences.set(preset, .shortcut)
        problems.clear(.shortcut)
    }

    /// While Settings records a shortcut, the current one must not open the drawer.
    func suspendShortcut() throws -> Bool { try hotkey.suspend() }

    @objc private func layoutChanged() {
        settingsWindow?.cancelRecording()
        registerShortcut()
        settingsWindow?.showShortcut()
    }

    func title(of shortcut: Shortcut) -> String {
        shortcut.title { KeyLayout.character(of: CGKeyCode($0)) }
    }

    func configureIO() {
        io.configure(.init(paused: preferences.bool(.paused), sessionPaused: !waitingFor.isEmpty,
                           ignoreRemote: preferences.bool(.ignoreRemote), denied: denied,
                           suspendFullscreen: preferences.bool(.fullscreen)))
    }

    /// Password managers whose copies are never kept, added once to the excluded apps.
    static let passwordManagers = [
        "com.1password.1password", "com.agilebits.onepassword7", "com.bitwarden.desktop", "org.keepassxc.keepassxc",
        "com.apple.keychainaccess", "com.apple.Passwords", "net.antelle.keeweb"
    ]

    private func seedExcludedApps() {
        guard !preferences.bool(.deniedSeeded) else { return }
        preferences.set(Array(denied.union(Self.passwordManagers)).sorted(), .denied)
        preferences.set(true, .deniedSeeded)
    }

    func togglePause() {
        // An explicit Resume from the menu or drawer also recovers a missed unlock notification.
        let shouldPause = !paused
        waitingFor.removeAll()
        preferences.set(shouldPause, .paused)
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
                status("Paste requested. No clipboard read was observed. Check the destination.")
            case .superseded where outcome.delivered == false:
                status("The clipboard changed during the paste. Check the destination.")
            case .restored, .superseded: status("Paste requested. Check the destination.")
            case .restoreFailed: status("Paste requested. The previous clipboard could not be put back. Check the destination.")
            case .kept: status("Paste requested. Check the destination. The clip stays on the clipboard.")
            case .cleared: status("Paste requested. Check the destination. The clipboard was cleared.")
            }
        } catch {
            status(error.localizedDescription)
        }
    }

    /// A failure of something the user just did. Background failures go to `problems`.
    func alert(_ message: String) { confirm("Draupnir", message) }

    /// A notification for a problem that needs attention; a failure to show it is a problem too.
    private func notify(_ message: String) {
        profile.notify(message) { [weak self] error in
            DispatchQueue.main.async {
                guard let error else { self?.problems.clear(.notifications); return }
                self?.problems.report(.notifications, code: "error", "Draupnir could not show a notification. \(error.localizedDescription)")
            }
        }
    }

    func showSettings() {
        NSApp.activate()
        settings.present()
    }

    /// The user's deletions, from the drawer and Delete Last.
    lazy var deletions: Deletions = {
        let deletions = Deletions()
        deletions.changed = { [weak self] answer in self?.deletionsChanged(answer) }
        return deletions
    }()

    private func deletionsChanged(_ answer: Result<JSON, Error>?) {
        refreshMenu()
        guard let answer else { return drawer?.deletionsChanged() ?? () }
        do {
            let reply = try answer.get()
            if reply["problems"] != nil { deletionCommitted(Problems.parse(reply)) }
        } catch {
            // Release the optimistic hide before the alert or a slow reload.
            drawer?.deletionsChanged()
            alert(Deletions.failure(error))
        }
        drawer?.reload()
    }

    func deletionCommitted(_ found: [Problems.Problem]) {
        // A separate deletion cannot establish that an earlier cleanup succeeded.
        if !found.isEmpty { problems.set(.deletion, found) }
        status(cloud.enabled ? "Deleted here. Sync pending." : "Deleted here.")
        cloud.modified()
    }

    func archiveApproval() -> (LAContext) -> Void {
        let started = locks
        return { [weak self] _ in
            guard let self, self.locks == started else { return }
            self.change(["op": "grantArchive"])
        }
    }

    func change(_ request: JSON, notice: String? = nil) {
        Core.background({ try Core.call(request) }) { self.changed($0, notice: notice) }
    }

    /// The result of something the user changed: the drawer shows it at once.
    func changed(_ result: Result<JSON, Error>, notice: String? = nil) {
        do {
            let reply = try result.get()
            if reply["problems"] != nil { problems.set(.mutation, Problems.parse(reply)) }
            drawer?.reload(notice: notice)
            cloud.modified()
        } catch { alert(error.localizedDescription) }
    }

    /// History changed without the user acting in the drawer: a capture or an agent.
    private func historyChanged() {
        drawer?.changed()
        cloud.modified()
    }

    static func captureStatus(paused: Bool, secureInput: Bool) -> String {
        if secureInput { return "Capture paused • Secure Keyboard Entry is active" }
        return paused ? "Capture paused" : "Capture active"
    }

    private weak var captureItem: NSMenuItem?

    func menuNeedsUpdate(_ menu: NSMenu) {
        captureItem?.title = Self.captureStatus(paused: paused, secureInput: io.secureInput)
    }

    func refreshMenu() {
        let menu = NSMenu()
        let found = problems.all
        let summary = ready ? message : "History is not open. Nothing is being captured."
        for problem in found {
            let item = NSMenuItem(title: Self.wrap(problem.message), action: nil, keyEquivalent: "")
            item.image = NSImage(systemSymbolName: "exclamationmark.triangle", accessibilityDescription: "Problem")
            menu.addItem(item)
            if let action = problem.action {
                let button = ActionItem(action.title, action: action.perform)
                button.indentationLevel = 1
                menu.addItem(button)
            }
        }
        if !found.isEmpty { menu.addItem(.separator()) }
        menu.delegate = self
        if ready {
            captureItem = menu.addItem(withTitle: Self.captureStatus(paused: paused, secureInput: io.secureInput),
                                       action: nil, keyEquivalent: "")
            menu.addItem(ActionItem("Show Draupnir") { [weak self] in self?.toggleDrawer() })
            menu.addItem(ActionItem(paused ? "Resume capture" : "Pause capture") { [weak self] in self?.togglePause() })
            menu.addItem(ActionItem("Delete Last Item…") { [weak self] in self?.deleteLast() })
            if deletions.pending != nil { menu.addItem(ActionItem("Undo Delete") { [weak self] in self?.deletions.undo() }) }
            menu.addItem(.separator())
            menu.addItem(withTitle: summary, action: nil, keyEquivalent: "")
            menu.addItem(ActionItem("Settings…", key: ",") { [weak self] in self?.showSettings() })
        } else {
            // Everything else needs open history.
            menu.addItem(withTitle: summary, action: nil, keyEquivalent: "")
        }
        menu.addItem(ActionItem("Quit Draupnir", key: "q") { NSApp.terminate(nil) })
        statusItem.menu = menu
        statusItem.button?.image = Self.icon(problems: found.count)
        statusItem.button?.toolTip = found.isEmpty ? summary : "\(summary)\n\(found.count) problem(s)"
        statusItem.button?.appearsDisabled = paused
    }

    /// Delete the newest item the drawer would show first, after naming it,
    /// with the drawer's undo.
    private func deleteLast() {
        let hidden = deletions.hidden
        Core.background({ try LatestItem.first(excluding: hidden) }) { [weak self] result in
            guard let self else { return }
            do {
                guard let item = try result.get(), !self.deletions.hidden.contains(item.string("id")) else {
                    confirm("No items", "No regular history item is available.")
                    return
                }
                guard confirm("Delete the latest item?", LatestItem.describe(item, now: .now) + " Deleted items are not "
                              + "archived. You can undo for \(Int(self.deletions.undoWindow)) seconds.", action: "Delete")
                else { return }
                self.deletions.delete(id: item.string("id"), request: ["op": "delete", "id": item.string("id")])
            } catch { self.alert(error.localizedDescription) }
        }
    }

    /// The menu bar icon, badged while there are problems.
    private static func icon(problems: Int) -> NSImage? {
        guard let symbol = NSImage(systemSymbolName: "circle.hexagongrid.circle", accessibilityDescription: "Draupnir")
        else { return nil }
        guard problems > 0 else { return symbol }
        // Drawn when displayed, so the colour follows the menu bar's appearance.
        let tinted = symbol.withSymbolConfiguration(.init(paletteColors: [.labelColor])) ?? symbol
        let badged = NSImage(size: symbol.size, flipped: false) { rect in
            tinted.draw(in: rect)
            NSColor.systemOrange.setFill()
            NSBezierPath(ovalIn: NSRect(x: rect.maxX - 6, y: rect.maxY - 6, width: 6, height: 6)).fill()
            return true
        }
        badged.accessibilityDescription = "Draupnir, \(problems) problem(s)"
        return badged
    }

    /// Menu items do not wrap by themselves.
    private static func wrap(_ text: String, width: Int = 60) -> String {
        var lines: [String] = [], line = ""
        for word in text.split(separator: " ") {
            if !line.isEmpty, line.count + word.count + 1 > width {
                lines.append(line)
                line = ""
            }
            line += line.isEmpty ? String(word) : " " + word
        }
        return (lines + [line]).joined(separator: "\n")
    }
}
