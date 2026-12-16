import Foundation

/// Nonsecret, atomic state kept outside the history (also survives moving
/// unreadable history aside). A preference write alone can be lost when
/// iOS terminates the app between registration and a Keychain write.
struct SyncJournal: Sendable {
    let location: @Sendable () throws -> URL

    struct State: Codable, Sendable {
        var device: String?
        var enabled = false
        var pending: Pending?
        var notice: String?
        var stop: SyncFailure?
        var notBefore: Date?
    }

    struct Pending: Codable, Equatable, Sendable {
        enum Change: String, Codable, Sendable { case joining, forgetting, revoking }
        let change: Change
        var restoring = false
        var device: String?
        var failure: String?
    }

    func load() throws -> State? {
        let path = try location()
        do { return try JSONDecoder().decode(State.self, from: Data(contentsOf: path)) }
        catch CocoaError.fileReadNoSuchFile { return nil }
    }

    func save(_ state: State) throws {
        try JSONEncoder().encode(state).write(to: location(), options: [.atomic, .completeFileProtection])
    }
}

struct SyncFailure: Codable, Equatable, Sendable {
    let code: String
    let message: String

    init(_ error: Error) {
        code = SyncSchedule.code(of: error).rawValue
        message = SyncSchedule.message(for: error)
    }
}
