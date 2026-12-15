import AppKit
import Carbon.HIToolbox
import ServiceManagement

/// The drawer shortcut: a key and Carbon modifiers. Presets name their key by
/// the character it types, so they follow the keyboard layout.
struct Shortcut: Equatable {
    let keyCode: Int
    let modifiers: Int

    static let presets: [(character: String, ansi: Int, modifiers: Int)] = [
        ("v", kVK_ANSI_V, cmdKey | optionKey), ("v", kVK_ANSI_V, cmdKey | shiftKey), ("v", kVK_ANSI_V, controlKey | optionKey),
        ("c", kVK_ANSI_C, cmdKey | optionKey), ("v", kVK_ANSI_V, controlKey | shiftKey)
    ]

    /// Preset `index` on the current keyboard layout.
    static func preset(_ index: Int) -> Shortcut {
        let choice = presets[presets.indices.contains(index) ? index : 0]
        return Shortcut(keyCode: Int(KeyLayout.code(typing: choice.character, fallback: choice.ansi)), modifiers: choice.modifiers)
    }

    init(keyCode: Int, modifiers: Int) {
        self.keyCode = keyCode
        self.modifiers = modifiers
    }

    /// A key press, as the recorder sees it.
    init(keyCode: UInt16, flags: NSEvent.ModifierFlags) {
        let pairs: [(NSEvent.ModifierFlags, Int)] = [(.command, cmdKey), (.option, optionKey), (.control, controlKey), (.shift, shiftKey)]
        self.init(keyCode: Int(keyCode), modifiers: pairs.reduce(0) { flags.contains($1.0) ? $0 | $1.1 : $0 })
    }

    /// As saved in preferences.
    init?(saved: [String: Any]?) {
        guard let key = saved?["key"] as? Int, let modifiers = saved?["modifiers"] as? Int, (0..<128).contains(key) else { return nil }
        self.init(keyCode: key, modifiers: modifiers)
        if !valid { return nil }
    }

    var saved: [String: Any] { ["key": keyCode, "modifiers": modifiers] }

    /// Typing alone never triggers it: it needs ⌘, ⌃ or ⌥.
    var valid: Bool {
        let required = cmdKey | controlKey | optionKey
        return (0..<128).contains(keyCode) && modifiers & required != 0 && modifiers & ~(required | shiftKey) == 0
    }

    /// "⌃⌥⇧⌘" order, then what the key types (`character`) or its name.
    func title(character: (Int) -> String?) -> String {
        let symbols = [(controlKey, "⌃"), (optionKey, "⌥"), (shiftKey, "⇧"), (cmdKey, "⌘")]
            .filter { modifiers & $0.0 != 0 }.map(\.1).joined()
        return symbols + (Self.names[keyCode] ?? character(keyCode)?.uppercased() ?? "Key \(keyCode)")
    }

    /// Keys whose character is not their name.
    private static let names: [Int: String] = [
        kVK_Space: "Space", kVK_Return: "↩", kVK_Tab: "⇥", kVK_Delete: "⌫", kVK_ForwardDelete: "⌦", kVK_Escape: "⎋",
        kVK_LeftArrow: "←", kVK_RightArrow: "→", kVK_UpArrow: "↑", kVK_DownArrow: "↓", kVK_Home: "↖", kVK_End: "↘",
        kVK_PageUp: "⇞", kVK_PageDown: "⇟", kVK_F1: "F1", kVK_F2: "F2", kVK_F3: "F3", kVK_F4: "F4", kVK_F5: "F5",
        kVK_F6: "F6", kVK_F7: "F7", kVK_F8: "F8", kVK_F9: "F9", kVK_F10: "F10", kVK_F11: "F11", kVK_F12: "F12"
    ]
}

/// Launch at login as macOS reports it.
enum LoginItem {
    struct State: Equatable {
        /// The checkbox: registered, approved or not.
        let on: Bool
        let note: String
    }

    static func state(_ status: SMAppService.Status) -> State {
        switch status {
        case .enabled: State(on: true, note: "Draupnir opens when you log in.")
        case .requiresApproval: State(on: true, note: "Waiting for your approval in Login Items.")
        case .notRegistered: State(on: false, note: "")
        case .notFound: State(on: false, note: "macOS cannot find this copy of Draupnir. Move it to Applications, then try again.")
        @unknown default: State(on: false, note: "macOS reports a login item status Draupnir does not know.")
        }
    }
}

/// Settings › Install Command Line Tool: a symlink to the CLI inside the app
/// in the first usable of /usr/local/bin and ~/.local/bin.
enum CommandLineTool {
    struct Installed: Equatable {
        let link: URL
        /// The folder is on the system PATH or this app's.
        let onPath: Bool
    }

    /// The CLI inside the app, when this build has one.
    static func helper(in bundle: URL) -> URL? {
        let url = bundle.appending(path: "Contents/Helpers/draupnir")
        return FileManager.default.isExecutableFile(atPath: url.path) ? url : nil
    }

    /// Where to link it: /usr/local/bin only when it exists, ~/.local/bin created when missing.
    static func folders(home: URL) -> [(url: URL, create: Bool)] {
        [(URL(filePath: "/usr/local/bin", directoryHint: .isDirectory), false), (home.appending(path: ".local/bin"), true)]
    }

    /// Never unlink a name in a shared directory. Creation cannot overwrite a
    /// concurrent install. Only an exact link to this helper counts as success.
    static func install(_ helper: URL, into folders: [(url: URL, create: Bool)], path: [String]) throws -> Installed {
        for (folder, create) in folders {
            if create { try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true) }
            let fd = open(folder.path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW)
            guard fd >= 0 else {
                if [ENOENT, EACCES, ENOTDIR, ELOOP].contains(errno) { continue }
                throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
            }
            defer { close(fd) }
            let link = folder.appending(path: "draupnir")
            if symlinkat(helper.path, fd, "draupnir") != 0 {
                if [EACCES, EPERM, EROFS].contains(errno) { continue }
                guard errno == EEXIST else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
            }
            var buffer = [UInt8](repeating: 0, count: Int(PATH_MAX))
            let size = readlinkat(fd, "draupnir", &buffer, buffer.count)
            guard size >= 0, size < buffer.count, buffer.prefix(size).elementsEqual(helper.path.utf8) else {
                throw Failure("Cannot verify \(link.path) as a link to the bundled helper. Nothing was replaced.")
            }
            return Installed(link: link, onPath: path.contains { URL(filePath: $0).standardizedFileURL.path == folder.standardizedFileURL.path })
        }
        throw Failure("Cannot write to any install folder in \(folders.map(\.url.path).joined(separator: ", ")).")
    }

    /// The folders new shells search: /etc/paths, /etc/paths.d and this app's PATH.
    static func path(etc: URL, environment: [String: String]) throws -> [String] {
        let extra = etc.appending(path: "paths.d")
        let lists = [etc.appending(path: "paths")]
            + (FileManager.default.fileExists(atPath: extra.path)
                ? try FileManager.default.contentsOfDirectory(at: extra, includingPropertiesForKeys: nil) : [])
        let listed = try lists.flatMap { try String(contentsOf: $0, encoding: .utf8).split(whereSeparator: \.isNewline) }
        return listed.map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
            + (environment["PATH"] ?? "").split(separator: ":").map(String.init)
    }

    /// What Settings says after installing.
    static func message(_ installed: Installed) -> String {
        let estimate = installed.onPath ? "The folder appears on PATH." : "The folder may need adding to PATH."
        return "Installed at \(installed.link.path). \(estimate) Check your shell with command -v draupnir."
    }
}
