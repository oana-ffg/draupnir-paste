import CryptoKit
import Foundation
import LocalAuthentication
import Security

@available(macOS 26, *)
enum VaultEnclave {
    typealias PrivateKey = SecureEnclave.MLKEM768.PrivateKey

    // The Keychain holds only the hardware-bound representation. User presence
    // is enforced by the enclave on private operations, never on a deposit.
    static func restore(_ value: String?, context: LAContext) throws -> PrivateKey {
        guard let value, let data = Data(base64Encoded: value) else {
            throw Failure("The Secure Enclave vault key is unavailable.")
        }
        do { return try PrivateKey(dataRepresentation: data, authenticationContext: context) }
        catch {
            throw Failure("Cannot restore this Mac’s Secure Enclave vault key. Unlock the original Mac and retry. (\((error as NSError).code))")
        }
    }

    static func create(_ context: LAContext) throws -> PrivateKey {
        var error: Unmanaged<CFError>?
        guard let acl = SecAccessControlCreateWithFlags(nil, kSecAttrAccessibleWhenUnlockedThisDeviceOnly,
                                                        [.privateKeyUsage, .userPresence], &error) else {
            throw Failure("Cannot require user presence for the Secure Enclave vault key.")
        }
        do { return try PrivateKey(accessControl: acl, authenticationContext: context) }
        catch { throw Failure("Secure Enclave vault key creation failed (\((error as NSError).code)).") }
    }

    static func prepare(_ keys: KeyStore, _ account: Keychain.Account, checkEnrollment: () throws -> Void) throws -> (publicKey: Data, tag: String) {
        let context = LAContext()
        context.interactionNotAllowed = true
        if try keys.read(account) == nil {
            try checkEnrollment()
            let key = try create(context)
            try keys.add(account, key.dataRepresentation.base64EncodedString(), nil)
        }
        guard let value = try keys.read(account) else { throw Failure("The Secure Enclave vault key is missing.") }
        return try (restore(value, context: context).publicKey.rawRepresentation, KeyItem.tag(of: value))
    }
}
