import AppKit

/// Where one running Draupnir keeps its state. The installed app uses the
/// user's data directory, preferences, Keychain, Secure Enclave and the
/// general pasteboard; the release footprint probe (`--idle-probe`) runs the
/// same startup with throwaway ones, so it never touches the user's.
struct Profile {
    let directory: URL
    let preferences: Preferences
    let keys: Startup.KeyStore
    let enclave: Startup.Prepare?
    let pasteboard: NSPasteboard
    /// The footprint probe: opens and closes the drawer once, prints `ready`
    /// and never starts the updater.
    let probe: Bool

    static func standard() -> Profile {
        Profile(directory: Core.directory, preferences: Preferences(.standard), keys: .system,
                enclave: Startup.enclave, pasteboard: .general, probe: false)
    }

    /// A private directory under `TMPDIR`, preferences and keys in memory,
    /// no Secure Enclave and a pasteboard of its own.
    static func probe(environment: [String: String] = ProcessInfo.processInfo.environment) throws -> Profile {
        // Foundation's temporary directory ignores TMPDIR, which the release
        // benchmark sets so that it can remove everything afterwards.
        let temporary = environment["TMPDIR"].map { URL(fileURLWithPath: $0, isDirectory: true) }
            ?? FileManager.default.temporaryDirectory
        // Short, because the agent socket's path must fit in `sockaddr_un`.
        let directory = temporary.appending(path: "dp-" + UUID().uuidString.prefix(8), directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false,
                                                attributes: [.posixPermissions: 0o700])
        return Profile(directory: directory, preferences: .memory(), keys: MemoryKeychain().store, enclave: nil,
                       pasteboard: NSPasteboard(name: .init("org.draupnir.probe." + UUID().uuidString)), probe: true)
    }
}

/// The app's own settings, by name. Storage paths here only seed a new
/// history; the core's committed paths win afterwards (docs/storage.md).
final class Preferences {
    enum Key: String {
        /// `shortcut` is the preset number earlier versions saved; `hotkey` replaces it.
        case shortcut, hotkey, paused, ignoreRemote, fullscreen, denied, deniedSeeded, device, blobs, archive, problems
    }

    private let read: (String) -> Any?
    private let write: (String, Any?) -> Void

    init(_ defaults: UserDefaults) {
        read = { defaults.object(forKey: $0) }
        write = { key, value in
            if let value { defaults.set(value, forKey: key) } else { defaults.removeObject(forKey: key) }
        }
    }

    private init(read: @escaping (String) -> Any?, write: @escaping (String, Any?) -> Void) {
        self.read = read
        self.write = write
    }

    /// Preferences that last only as long as the process.
    static func memory() -> Preferences {
        final class Box { var values: [String: Any] = [:] }
        let box = Box()
        return Preferences(read: { box.values[$0] }, write: { box.values[$0] = $1 })
    }

    func bool(_ key: Key) -> Bool { read(key.rawValue) as? Bool ?? false }
    func integer(_ key: Key) -> Int? { read(key.rawValue) as? Int }
    func string(_ key: Key) -> String? { read(key.rawValue) as? String }
    func strings(_ key: Key) -> [String] { read(key.rawValue) as? [String] ?? [] }
    func dictionary(_ key: Key) -> [String: Any]? { read(key.rawValue) as? [String: Any] }
    func set(_ value: Any?, _ key: Key) { write(key.rawValue, value) }

    /// Where image attachments go for a new history: chosen in Settings, or `Images` in the data directory.
    func blobs(in directory: URL) -> String { string(.blobs) ?? directory.appending(path: "Images").path }
    var archive: String { string(.archive) ?? "" }
    var device: String { string(.device) ?? "Mac" }
}

/// Keychain items in memory, as the real Keychain behaves: adding an item
/// that exists fails. For the footprint probe and tests.
final class MemoryKeychain {
    var items: [Keychain.Account: String] = [:]

    var store: Startup.KeyStore {
        Startup.KeyStore(read: { [self] in items[$0] }, add: { [self] account, value in
            guard items[account] == nil else { throw Failure("Keychain • The item already exists.") }
            items[account] = value
        }, replace: { [self] in items[$0] = $1 }, delete: { [self] in items[$0] = nil })
    }
}
