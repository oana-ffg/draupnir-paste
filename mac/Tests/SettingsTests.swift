import AppKit
import Carbon.HIToolbox
import ServiceManagement

/// Recorded and preset shortcuts, and launch at login as macOS reports it.
func verifyShortcutsAndLogin() throws {
    let recorded = Shortcut(keyCode: UInt16(kVK_ANSI_K), flags: [.control, .option, .capsLock])
    try expect(recorded == Shortcut(keyCode: kVK_ANSI_K, modifiers: controlKey | optionKey) && recorded.valid)
    try expect(!Shortcut(keyCode: UInt16(kVK_ANSI_K), flags: [.shift]).valid)
    try expect(Shortcut(saved: recorded.saved) == recorded)
    for mask in [-1, Int.max, shiftKey, cmdKey | (1 << 40)] {
        try expect(Shortcut(saved: ["key": 12, "modifiers": mask]) == nil)
    }
    var installs = 0, removals = 0, failRemoval = false
    let key = HotKey(register: { shortcut in
        if shortcut.keyCode != recorded.keyCode { throw Failure("conflict") }
        installs += 1
        return try requireReference(installs)
    }, unregister: { _ in
        if failRemoval { throw Failure("held") }
        removals += 1
    })
    func requireReference(_ value: Int) throws -> EventHotKeyRef {
        guard let ref = EventHotKeyRef(bitPattern: value) else { throw Failure("Invalid reference") }
        return ref
    }
    try key.install(recorded, title: "initial")
    try key.install(recorded, title: "layout")
    try expect(failure { try key.install(Shortcut(keyCode: 0, modifiers: cmdKey), title: "A") } is Failure)
    try expect(key.registered == "layout" && installs == 1 && removals == 0)
    failRemoval = true
    try expect(failure { try key.suspend() } is Failure && key.registered == "layout")
    failRemoval = false
    try expect(try key.suspend() && !key.suspend() && removals == 1)
    try expect(key.registered == nil)
    try expect(Shortcut(saved: nil) == nil && Shortcut(saved: ["key": 300, "modifiers": cmdKey]) == nil)
    try expect(recorded.title { $0 == kVK_ANSI_K ? "k" : nil } == "⌃⌥K")
    try expect(Shortcut(keyCode: kVK_F5, modifiers: cmdKey | shiftKey).title { _ in "?" } == "⇧⌘F5")
    try expect(Shortcut.presets.indices.map { Shortcut.preset($0).modifiers } == Shortcut.presets.map(\.modifiers))
    try expect(Shortcut.preset(99) == Shortcut.preset(0) && Shortcut.preset(0).valid)

    try expect(LoginItem.state(.enabled).on && LoginItem.state(.requiresApproval).on)
    try expect(LoginItem.state(.requiresApproval).note.contains("approval"))
    try expect(!LoginItem.state(.notRegistered).on && LoginItem.state(.notRegistered).note.isEmpty)
    try expect(!LoginItem.state(.notFound).on && !LoginItem.state(.notFound).note.isEmpty)
}

/// Installation never replaces a conflicting name, including a broken link.
func verifyCommandLineTool(_ workspace: URL) throws {
    let files = FileManager.default
    let root = workspace.appending(path: "cli")
    let bundle = root.appending(path: "Draupnir.app")
    try expect(CommandLineTool.helper(in: bundle) == nil)
    let helper = bundle.appending(path: "Contents/Helpers/draupnir")
    try files.createDirectory(at: helper.deletingLastPathComponent(), withIntermediateDirectories: true)
    try Data("#!/bin/sh\n".utf8).write(to: helper)
    try files.setAttributes([.posixPermissions: 0o755], ofItemAtPath: helper.path)
    try expect(CommandLineTool.helper(in: bundle) == helper)

    let system = root.appending(path: "usr-local-bin"), home = root.appending(path: "home/.local/bin")
    let folders = [(url: system, create: false), (url: home, create: true)]
    let link = home.appending(path: "draupnir")
    var installed = try CommandLineTool.install(helper, into: folders, path: ["/usr/bin"])
    try expect(installed == .init(link: link, onPath: false) && !files.fileExists(atPath: system.path))
    try expect(try files.destinationOfSymbolicLink(atPath: link.path) == helper.path)
    try expect(CommandLineTool.message(installed).contains(link.path))
    installed = try CommandLineTool.install(helper, into: folders, path: [home.path])
    try expect(installed.onPath && (try files.destinationOfSymbolicLink(atPath: link.path)) == helper.path)
    // An unrelated link is preserved.
    try files.removeItem(at: link)
    try files.createSymbolicLink(atPath: link.path, withDestinationPath: "/nonexistent/draupnir")
    try expect(failure { try CommandLineTool.install(helper, into: folders, path: [home.path]) } is Failure)
    try expect(try files.destinationOfSymbolicLink(atPath: link.path) == "/nonexistent/draupnir")
    // Another program's file is never replaced.
    try files.removeItem(at: link)
    try Data("other".utf8).write(to: link)
    try expect(failure { try CommandLineTool.install(helper, into: folders, path: []) } is Failure)
    try expect(try String(contentsOf: link, encoding: .utf8) == "other")
    // An existing writable system folder comes first.
    try files.createDirectory(at: system, withIntermediateDirectories: true)
    try expect(try CommandLineTool.install(helper, into: folders, path: [system.path + "/"]).link == system.appending(path: "draupnir"))
    try expect(failure { try CommandLineTool.install(helper, into: [(url: root.appending(path: "missing"), create: false)], path: []) }
               is Failure)

    let etc = root.appending(path: "etc")
    try files.createDirectory(at: etc.appending(path: "paths.d"), withIntermediateDirectories: true)
    try Data("/usr/local/bin\n/usr/bin\n\n".utf8).write(to: etc.appending(path: "paths"))
    try Data("/opt/tool/bin\n".utf8).write(to: etc.appending(path: "paths.d/tool"))
    try expect(try CommandLineTool.path(etc: etc, environment: ["PATH": "/bin:/x"])
               == ["/usr/local/bin", "/usr/bin", "/opt/tool/bin", "/bin", "/x"])
}

/// The Problems list tops Settings, with each problem's action, and the
/// saved shortcut falls back to the preset number earlier versions stored.
func verifySettingsWindow(_ workspace: URL) throws {
    var registered = 0, suspended = 0
    let hotkey = HotKey(register: { _ in
        registered += 1
        guard let ref = EventHotKeyRef(bitPattern: registered) else { throw Failure("Invalid hotkey reference") }
        return ref
    }, unregister: { _ in suspended += 1 })
    let app = App(profile: testProfile(workspace), hotkey: hotkey)
    app.profile.preferences.set(3, .shortcut)
    try expect(app.shortcut == Shortcut.preset(3))
    app.profile.preferences.set(Shortcut(keyCode: kVK_ANSI_K, modifiers: cmdKey).saved, .hotkey)
    try expect(app.shortcut == Shortcut(keyCode: kVK_ANSI_K, modifiers: cmdKey))

    let settings = app.settings
    guard let content = settings.contentView else { throw Failure("Missing settings content") }
    func descendants(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(descendants) }
    func shows(_ text: String) -> Bool {
        descendants(content).contains { ($0 as? NSTextField)?.stringValue == text && !$0.isHiddenOrHasHiddenAncestor }
    }
    var fixed = false
    app.problems.report(.capture, code: "error", "A synthetic problem.", action: .init(title: "Fix It") { fixed = true })
    try expect(shows("A synthetic problem.") && shows("error"))
    guard let fix = descendants(content).compactMap({ $0 as? NSButton }).first(where: { $0.title == "Fix It" }) else {
        throw Failure("Missing problem action")
    }
    fix.performClick(nil)
    try expect(fixed)
    app.problems.clear(.capture)
    try expect(!shows("A synthetic problem.") && settings.frame.height < 760)

    guard let record = descendants(content).compactMap({ $0 as? NSButton }).first(where: { $0.title == "Record Shortcut…" })
    else { throw Failure("Missing shortcut recorder") }
    app.registerShortcut()
    record.performClick(nil)
    try expect(registered == 1 && suspended == 1 && hotkey.registered == nil)
    app.lock()
    settings.cancelRecording()
    try expect(registered == 2 && suspended == 1 && hotkey.registered != nil)
    record.performClick(nil)
    settings.close()
    settings.cancelRecording()
    try expect(registered == 3 && suspended == 2 && hotkey.registered != nil)
}

/// Settings keeps a usable size while the device list and the Problems list
/// change under it, with many entries and long messages (AR-M11).
func verifySettingsSizing(_ workspace: URL) throws {
    let keychain = FakeKeychain()
    keychain.items[.cloud] = "{}"
    let app = App(profile: testProfile(workspace, keychain: keychain))
    app.cloud.restore()
    try expect(app.cloud.state == .off)
    let settings = app.settings
    guard let content = settings.contentView else { throw Failure("Missing settings content") }
    func descendants(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(descendants) }
    guard let tabs = descendants(content).compactMap({ $0 as? NSTabView }).first else { throw Failure("Missing tabs") }
    tabs.selectTabViewItem(withIdentifier: "Sync")
    func usable(line: Int = #line) throws {
        let size = content.frame.size
        try expect(size.width >= 640 && size.height >= 300 && size.height <= 900, line: line)
        for scroll in descendants(content).compactMap({ $0 as? NSScrollView }) where !scroll.isHiddenOrHasHiddenAncestor {
            try expect(scroll.frame.height <= 200, line: line)
        }
    }
    try usable()
    let long = String(repeating: "The relay did not answer in time. ", count: 12)
    let devices = try (0..<14).map { index in
        try SyncDevice(["id": "device-\(index)-0123456789", "label": "Synthetic Mac \(index)", "current": index == 0])
    }
    settings.sync.list(.success(devices))
    try usable()
    settings.sync.list(.failure(Failure(long)))
    try usable()
    settings.sync.list(.success(devices))
    try usable()
    for source in [Problems.Source.capture, .clipboard, .agents, .maintenance, .notifications, .shortcut] {
        app.problems.report(source, code: "error", long)
    }
    try usable()
    tabs.selectTabViewItem(withIdentifier: "General")
    settings.sync.list(.success(Array(devices.prefix(2))))
    try usable()
    for source in [Problems.Source.capture, .clipboard, .agents, .maintenance, .notifications, .shortcut] {
        app.problems.clear(source)
    }
    try usable()
}

func verifyStorage(_ workspace: URL) throws {
    let before = try StorageLocations.read()
    let archive = workspace.appending(path: "archive").path
    let enabled = StorageLocations(blobs: before.blobs, archive: archive)
    _ = try enabled.apply(replacing: before)
    try expect(try StorageLocations.read() == enabled)
    let obsolete = StorageLocations(blobs: workspace.appending(path: "stale").path, archive: "")
    try expect(failure { try obsolete.apply(replacing: before) }?.coreCode == .stale)
    try expect(try StorageLocations.read() == enabled)
    _ = try before.apply(replacing: enabled)
    try expect(try StorageLocations.read() == before)
    let shown = try Retention.read()
    try Retention.apply(0, replacing: shown)
    let rejected = failure { try Retention.apply(90, replacing: 30) } as? CoreError
    try expect(rejected?.code == .stale && rejected?.days == 0)
    try expect(try Retention.read() == 0)
    try Retention.apply(shown, replacing: 0)
    try expect(Retention.shortens(0, to: 36500) && !Retention.shortens(30, to: 0))
}
