import Foundation

@MainActor
enum RefreshCycle {
    /// An extension request can arrive with sync disabled. In that case
    /// only local import is allowed. Check again after potentially long OCR.
    static func run(
        available: () -> Bool,
        optedIn: () -> Bool,
        reschedule: () async -> Void,
        drain: () async throws -> Void,
        sync: () async throws -> Void
    ) async throws {
        let recurring = optedIn()
        if recurring || !available() { await reschedule() }
        try Task.checkCancellation()
        guard available() else { return }
        try await drain()
        try Task.checkCancellation()
        guard available(), recurring, optedIn() else { return }
        try await sync()
    }
}
