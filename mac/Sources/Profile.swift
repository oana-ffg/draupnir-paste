import AppKit
import UserNotifications

/// Where one running Draupnir keeps its state. The installed app uses the
/// user's data directory, preferences, Keychain, Secure Enclave and the
/// general pasteboard; the release footprint probe (`--idle-probe`) runs the
/// same startup with throwaway ones, so it never touches the user's.
struct Profile {
    typealias Notify = (_ message: String, _ completed: @escaping (Error?) -> Void) -> Void
    let directory: URL
    let preferences: Preferences
    let keys: KeyStore
    let enclave: Startup.Prepare?
    let pasteboard: NSPasteboard
    /// Shows a system notification; reports the result of a delivery attempt on any thread.
    let notify: Notify
    /// The footprint probe: opens and closes the drawer once, prints `ready`
    /// and never starts the updater.
    let probe: Bool

    static func standard(_ identity: Identity = .current) -> Profile {
        Profile(directory: identity.directory, preferences: Preferences(.standard),
                keys: Keychain(service: identity.keychainService).store, enclave: Startup.enclave, pasteboard: .general,
                notify: systemNotification, probe: false)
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
                       pasteboard: NSPasteboard(name: .init("org.draupnir.probe." + UUID().uuidString)),
                       notify: systemNotification, probe: true)
    }

    static func systemNotification(_ message: String, completed: @escaping (Error?) -> Void) {
        let center = UNUserNotificationCenter.current()
        center.requestAuthorization(options: [.alert]) { granted, error in
            if let error { return completed(error) }
            // Declined: the problem still shows in the menu.
            guard granted else { return }
            let content = UNMutableNotificationContent()
            content.title = "Draupnir"
            content.body = message
            center.add(UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil)) { error in
                completed(error)
            }
        }
    }
}

/// The app's own settings, by name. Storage paths here only seed a new
/// history; the core's committed paths win afterwards (docs/storage.md).
final class Preferences {
    enum Key: String {
        /// `shortcut` is the preset number earlier versions saved; `hotkey` replaces it.
        case shortcut, hotkey, paused, ignoreRemote, fullscreen, denied, deniedSeeded, device, blobs, archive, problems, skipped, captureEvents
        /// Prior private-key mismatches. Rechecked on launch against the restored key's tag.
        case vaultDamaged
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
    /// Fixed event codes and timings only. Never persist clipboard contents, providers or error messages.
    var captureEvents: [[String: Any]] {
        get { read(Key.captureEvents.rawValue) as? [[String: Any]] ?? [] }
        set { set(Array(newValue.suffix(32)), .captureEvents) }
    }

    func dictionary(_ key: Key) -> [String: Any]? { read(key.rawValue) as? [String: Any] }
    func set(_ value: Any?, _ key: Key) { write(key.rawValue, value) }

    /// Where image attachments go for a new history: chosen in Settings, or `Images` in the data directory.
    func blobs(in directory: URL) -> String { string(.blobs) ?? directory.appending(path: "Images").path }
    var archive: String { string(.archive) ?? "" }
    var device: String { string(.device) ?? "Mac" }
}
