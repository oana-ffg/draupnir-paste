import CoreGraphics
import Foundation

/// What the app needs from the system, so the model can run on the host with
/// test doubles. The phone's implementations are in LiveServices.swift.
struct Services: Sendable {
    let bridge: Bridge
    let preferences: any Preferences
    let pairing: any PairingStore
    let journal: SyncJournal
    let clock: any WallClock
    /// The shared outbox. The app initializes it; the extension never does.
    let outbox: @Sendable () throws -> Outbox
    /// The history folder and its key.
    let history: HistoryStore
    let recognize: @Sendable (CGImage) throws -> String
    /// A new authentication context for each attempt.
    let authenticator: @MainActor () -> any Authenticator
    let pasteboard: any Pasteboard
    let system: any System
}

/// Where history lives and the key that opens it.
struct History: Sendable {
    let directory: URL
    let key: Data
}

/// Small persistent settings (UserDefaults on the phone).
protocol Preferences: AnyObject, Sendable {
    func data(forKey key: String) -> Data?
    func bool(forKey key: String) -> Bool
    func set(_ value: Any?, forKey key: String)
}

extension UserDefaults: Preferences {}

extension Preferences {
    func decoded<Value: Decodable>(_ type: Value.Type, forKey key: String) throws -> Value? {
        try data(forKey: key).map { try JSONDecoder().decode(Value.self, from: $0) }
    }

    func encode<Value: Encodable>(_ value: Value?, forKey key: String) throws {
        set(try value.map { try JSONEncoder().encode($0) }, forKey: key)
    }
}

/// The sync pairing (Keychain on the phone).
protocol PairingStore: Sendable {
    func read() throws -> Data?
    func save(_ data: Data) throws
    func forget() throws
}

protocol WallClock: Sendable {
    var now: Date { get }
}

struct SystemTime: WallClock {
    var now: Date { .now }
}

/// Device-owner authentication (Face ID, Touch ID or the passcode).
@MainActor
protocol Authenticator: AnyObject {
    func invalidate()
    func authenticate(reason: String) async throws(AuthenticationFailure)
}

enum AuthenticationFailure: Error {
    case cancelled, passcodeNotSet, failed
}

/// The general pasteboard. Items are always local to this device.
@MainActor
protocol Pasteboard: Sendable {
    func publish(_ representations: [String: Any], expires: Date?)
}

@MainActor
protocol System: Sendable {
    /// False while the device is locked and files are protected.
    var protectedDataAvailable: Bool { get }
    /// Ask iOS for a background refresh. iOS declining by design is not an error.
    func scheduleRefresh() async throws
}

/// A positive Keychain "not found" for a populated database is distinct
/// from missing access, an invalid key, or a temporarily locked phone.
struct HistoryKeyMissing: Error {}

struct HistoryStore: Sendable {
    let directory: @Sendable () throws -> URL
    let read: @Sendable () throws -> Data?
    let create: @Sendable () throws -> Data

    func open() throws -> History {
        let folder = try directory()
        if let key = try read() {
            guard key.count == 32 else { throw Problem("Invalid history key. Data was preserved.") }
            return History(directory: folder, key: key)
        }
        let contents = try FileManager.default.contentsOfDirectory(atPath: folder.path)
        if contents.isEmpty { return History(directory: folder, key: try create()) }
        if contents.contains("history.db"), try hasDatabase(folder) { throw HistoryKeyMissing() }
        throw Problem("History storage is incomplete. Data was preserved.")
    }

    private func hasDatabase(_ folder: URL) throws -> Bool {
        let attributes = try FileManager.default.attributesOfItem(atPath: folder.appending(path: "history.db").path)
        return attributes[.type] as? FileAttributeType == .typeRegular
            && (attributes[.size] as? NSNumber)?.uint64Value ?? 0 > 0
    }

    /// Recheck both the directory and key after confirmation, without
    /// creating any key or opening a database. Keep sidecars and blobs together.
    func moveAside() throws {
        let source = try directory()
        guard try read() == nil, try hasDatabase(source) else {
            throw Problem("History changed. Try opening it again.")
        }
        let destination = source.deletingLastPathComponent().appending(path: "Draupnir-preserved-\(UUID())")
        try FileManager.default.moveItem(at: source, to: destination)
    }
}
