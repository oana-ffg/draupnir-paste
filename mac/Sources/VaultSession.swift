import Foundation
import LocalAuthentication

/// One authentication for the Sensitive Vault per session: the context the
/// user unlocked is reused for the Keychain read and the Secure Enclave.
/// Only using the vault renews it. It ends `grace` after the drawer hides
/// without the vault being used again, `lifetime` after it was unlocked
/// whatever happens, and when the screen locks, the session resigns or the
/// Mac sleeps (`end`). A reply to a prompt that arrives after the session
/// ended or the drawer hid is discarded, and its context invalidated.
final class VaultSession {
    /// Ask the user to authenticate `context`; `done` runs on the main thread.
    typealias Unlock = (_ context: LAContext, _ reason: String, _ done: @escaping (Bool) -> Void) -> Void
    private let grace: TimeInterval
    private let lifetime: TimeInterval
    private let now: () -> Date
    private let unlock: Unlock
    /// Changes whenever the session ends or the drawer hides, so replies to
    /// earlier prompts are recognised as stale.
    private var generation = 0
    private var pending: LAContext?
    private var active: (context: LAContext, opened: Date)?
    /// When the drawer hid after the vault was last used.
    private var hiddenSince: Date?
    private var expiry: Timer?

    init(grace: TimeInterval = 60, lifetime: TimeInterval = 600, now: @escaping () -> Date = Date.init,
         unlock: @escaping Unlock) {
        self.grace = grace
        self.lifetime = lifetime
        self.now = now
        self.unlock = unlock
    }

    /// The unlocked context while the session lasts, checked against its deadline.
    var context: LAContext? {
        guard let active else { return nil }
        guard now() < deadline(active.opened) else {
            end()
            return nil
        }
        return active.context
    }

    private func deadline(_ opened: Date) -> Date {
        min(opened + lifetime, hiddenSince.map { $0 + grace } ?? .distantFuture)
    }

    /// Run `use` with the session's context, asking the user to unlock first
    /// when there is none. `cancelled` runs when they do not. Using the vault
    /// renews the session until the drawer hides again.
    func open(_ reason: String, cancelled: @escaping () -> Void = {}, use: @escaping (LAContext) -> Void) {
        if let context {
            hiddenSince = nil
            schedule()
            return use(context)
        }
        pending?.invalidate()
        let context = LAContext(), asked = generation
        pending = context
        unlock(context, reason) { [weak self] success in
            guard let self, asked == self.generation, self.pending === context else {
                context.invalidate()
                return
            }
            self.pending = nil
            guard success else {
                context.invalidate()
                return cancelled()
            }
            self.active = (context, self.now())
            self.hiddenSince = nil
            self.schedule()
            use(context)
        }
    }

    /// The drawer hid: a prompt still waiting is withdrawn, and the session
    /// ends after the grace period unless the vault is used again.
    func drawerHidden() {
        cancelPending()
        guard active != nil else { return }
        if hiddenSince == nil { hiddenSince = now() }
        schedule()
    }

    func end() {
        cancelPending()
        expiry?.invalidate()
        expiry = nil
        active?.context.invalidate()
        active = nil
        hiddenSince = nil
    }

    private func cancelPending() {
        generation += 1
        pending?.invalidate()
        pending = nil
    }

    /// End the session at its deadline even when nobody asks for the context.
    private func schedule() {
        expiry?.invalidate()
        guard let active else { return }
        let timer = Timer(fire: deadline(active.opened), interval: 0, repeats: false) { [weak self] _ in self?.end() }
        RunLoop.main.add(timer, forMode: .common)
        expiry = timer
    }
}
