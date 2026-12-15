import Foundation
import LocalAuthentication

/// One authentication for the Sensitive Vault per session: the context the
/// user unlocked is reused for the Keychain read and the Secure Enclave until
/// 60 s after the drawer hides, the screen locks or the Mac sleeps.
final class VaultSession {
    typealias Unlock = (_ reason: String, _ cancelled: @escaping () -> Void, _ unlocked: @escaping (LAContext) -> Void) -> Void
    private let grace: TimeInterval
    private let unlock: Unlock
    private(set) var context: LAContext?
    private var expiry: Timer?

    init(grace: TimeInterval = 60, unlock: @escaping Unlock) {
        self.grace = grace
        self.unlock = unlock
    }

    /// Run `use` with the session's context, asking the user to unlock first
    /// when there is none. `cancelled` runs when they do not.
    func open(_ reason: String, cancelled: @escaping () -> Void = {}, use: @escaping (LAContext) -> Void) {
        if let context { return use(context) }
        unlock(reason, cancelled) { [weak self] context in
            self?.context = context
            use(context)
        }
    }

    /// The drawer hid: the session ends after the grace period unless the drawer opens again.
    func drawerHidden() {
        expiry?.invalidate()
        guard context != nil else { return }
        let timer = Timer(timeInterval: grace, repeats: false) { [weak self] _ in self?.end() }
        RunLoop.main.add(timer, forMode: .common)
        expiry = timer
    }

    func drawerShown() {
        expiry?.invalidate()
        expiry = nil
    }

    func end() {
        drawerShown()
        context?.invalidate()
        context = nil
    }
}
