import CoreGraphics
import Foundation

/// What the app needs from the system, so the model can run on the host with
/// test doubles. The phone's implementations are in LiveServices.swift.
struct Services {
    let bridge: Bridge
    let preferences: any Preferences
    let pairing: any PairingStore
    let clock: any WallClock
    /// The shared outbox. The app initializes it; the extension never does.
    let outbox: @Sendable () throws -> Outbox
    /// The history folder and its key.
    let history: @Sendable () throws -> History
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
protocol Pasteboard {
    func publish(_ representations: [String: Any], expires: Date?)
}

@MainActor
protocol System {
    /// False while the device is locked and files are protected.
    var protectedDataAvailable: Bool { get }
    /// Ask iOS for a background refresh. iOS declining by design is not an error.
    func scheduleRefresh() async throws
}
