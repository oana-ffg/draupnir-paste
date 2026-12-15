import Foundation

/// A visit ends when the scene backgrounds or protected data is lost.
/// A system authentication prompt can cover the scene temporarily. Do not
/// publish anything until that same visit is active again.
@MainActor
final class PrivacyGate {
    private let authenticator: @MainActor () -> any Authenticator
    private var visit: UUID?
    private var active = false
    private var authorized = false
    private var prompt: (any Authenticator)?
    private var activation: CheckedContinuation<Void, Never>?

    init(authenticator: @escaping @MainActor () -> any Authenticator) {
        self.authenticator = authenticator
    }

    var current: UUID? { active ? visit : nil }

    func becameActive() -> Bool {
        let new = visit == nil
        if new { visit = UUID() }
        active = true
        resume()
        return new
    }

    func becameInactive() { active = false }

    func end() {
        active = false
        visit = nil
        authorized = false
        prompt?.invalidate()
        prompt = nil
        resume()
    }

    private func resume() {
        activation?.resume()
        activation = nil
    }

    func authorize(_ token: UUID) async throws(AuthenticationFailure) -> Bool {
        guard token == current else { return false }
        if authorized { return true }
        guard prompt == nil else { return false }
        let context = authenticator()
        prompt = context
        defer { if prompt === context { prompt = nil } }
        try await context.authenticate(reason: "Show and use possible secrets kept on this device.")
        if token == visit && !active {
            await withCheckedContinuation { activation = $0 }
        }
        guard token == current, !Task.isCancelled else { return false }
        authorized = true
        return true
    }
}
