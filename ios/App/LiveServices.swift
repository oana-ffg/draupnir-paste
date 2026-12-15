import LocalAuthentication
import UIKit

extension Services {
    /// The phone: the Rust core, Keychain, App Group, Vision and UIKit.
    @MainActor
    static var live: Services { Services(
        bridge: .native,
        preferences: UserDefaults.standard,
        pairing: KeychainPairing(),
        journal: SyncJournal {
            try Storage.folder(.applicationSupportDirectory, name: "DraupnirSync").appending(path: "state.json")
        },
        clock: SystemTime(),
        outbox: { try Storage.outbox(initialize: true) },
        history: HistoryStore(directory: { try Storage.folder(.applicationSupportDirectory, name: "Draupnir") },
                              read: { try Secret.history.read() }, create: { try Secret.history.key(create: true) }),
        recognize: ImageCapture.recognize,
        authenticator: { DeviceOwner() },
        pasteboard: GeneralPasteboard(),
        system: Phone()
    ) }
}

private struct KeychainPairing: PairingStore {
    func read() throws -> Data? { try Secret.pairing.read() }
    func save(_ data: Data) throws { try Secret.pairing.create(data) }
    func forget() throws { try Secret.pairing.forget() }
}

@MainActor
private final class DeviceOwner: Authenticator {
    private let context = LAContext()

    func invalidate() { context.invalidate() }

    func authenticate(reason: String) async throws(AuthenticationFailure) {
        do {
            try await context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason)
        } catch let error as LAError where [.userCancel, .appCancel, .systemCancel].contains(error.code) {
            throw .cancelled
        } catch let error as LAError where error.code == .passcodeNotSet {
            throw .passcodeNotSet
        } catch {
            throw .failed
        }
    }
}

@MainActor
private struct GeneralPasteboard: Pasteboard {
    func publish(_ representations: [String: Any], expires: Date?) {
        var options: [UIPasteboard.OptionsKey: Any] = [.localOnly: true]
        if let expires { options[.expirationDate] = expires }
        UIPasteboard.general.setItems([representations], options: options)
    }
}

@MainActor
private struct Phone: System {
    var protectedDataAvailable: Bool { UIApplication.shared.isProtectedDataAvailable }

    func scheduleRefresh() async throws {
        try await RefreshRequest.submit(after: 15 * 60)
    }
}
