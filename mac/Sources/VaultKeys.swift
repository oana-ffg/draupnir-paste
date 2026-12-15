import CryptoKit
import Foundation
import LocalAuthentication

/// The vault's two Keychain slots. A reset writes a complete new key pair
/// into the slot not in use, the core switches to it, and only then does the
/// slot record select it, so no failure or crash leaves the vault with half
/// of a pair (docs/desktop.md, "Startup").
enum VaultSlot: String {
    /// Slot A uses the account names from before slots existed.
    case a, b

    var privateKey: Keychain.Account { self == .a ? .vaultPrivate : .vaultPrivateB }
    var publicKey: Keychain.Account { self == .a ? .vaultPublic : .vaultPublicB }
    var enclave: Keychain.Account { self == .a ? .vaultEnclave : .vaultEnclaveB }
    var other: VaultSlot { self == .a ? .b : .a }

    func exists(_ store: KeyStore) throws -> Bool {
        try [privateKey, publicKey, enclave].contains { try store.find($0) != nil }
    }

    /// Remove this slot's keys.
    func discard(_ store: KeyStore) throws {
        for account in [privateKey, publicKey, enclave] { try store.delete(account) }
    }
}

/// The `vaultSlots` record: the slot in use and, while a reset runs, the slot
/// it fills. Stored as "a", "b", "a>b" or "b>a"; no record means slot A.
struct VaultSlots: Equatable {
    var current: VaultSlot
    var resetting: VaultSlot?

    init(current: VaultSlot, resetting: VaultSlot? = nil) {
        self.current = current
        self.resetting = resetting
    }

    static func read(_ store: KeyStore) throws -> VaultSlots {
        guard let record = try store.read(.vaultSlots) else { return VaultSlots(current: .a) }
        let parts = record.split(separator: ">", omittingEmptySubsequences: false).map { VaultSlot(rawValue: String($0)) }
        switch parts.count {
        case 1: if let current = parts[0] { return VaultSlots(current: current) }
        case 2: if let current = parts[0], let next = parts[1], next != current { return VaultSlots(current: current, resetting: next) }
        default: break
        }
        throw Failure("The Sensitive Vault's Keychain record is damaged.")
    }

    func write(_ store: KeyStore) throws {
        try store.set(.vaultSlots, current.rawValue + (resetting.map { ">" + $0.rawValue } ?? ""))
    }

    /// A reset's new slot is in use: select it, then remove the keys it replaced.
    static func finish(_ slot: VaultSlot, _ store: KeyStore) throws {
        try VaultSlots(current: slot).write(store)
        try slot.other.discard(store)
    }
}

/// The vault keys history opened with.
struct VaultKeys: Equatable {
    let slot: VaultSlot
    let publicKey: String
    /// The hardware-bound representation is opaque but stable in its slot.
    var enclaveTag: String?

    /// Stored with the private key's Keychain item, so launch can tell that it
    /// belongs to this public key without reading it or asking the user.
    static func tag(_ publicKey: String) -> String { KeyItem.tag(of: publicKey) }

    var tag: String { Self.tag(publicKey) }

    /// Reuse exactly the representation checked against this slot's tag.
    func hardwareKey(_ store: KeyStore) throws -> String? {
        guard let enclaveTag else { return nil }
        guard let value = try store.read(slot.enclave), KeyItem.tag(of: value) == enclaveTag else {
            throw VaultKeyDamage(.enclave, tag: tag)
        }
        return value
    }

    /// The private key, read with an authentication the user gave. It must
    /// be there and be the pair of the enrolled public key.
    func privateKey(_ store: KeyStore, context: LAContext) throws -> Data {
        guard let encoded = try store.readData(slot.privateKey, context) else { throw VaultKeyDamage(.missing, tag: tag) }
        guard let raw = Data(base64Encoded: encoded),
              let key = try? Curve25519.KeyAgreement.PrivateKey(rawRepresentation: raw),
              key.publicKey.rawRepresentation.base64EncodedString() == publicKey
        else { throw VaultKeyDamage(.mismatched, tag: tag) }
        return encoded
    }
}

/// The vault's private key is missing, or is not the pair of the public key
/// history is bound to. Until a reset, nothing in the vault can be opened.
struct VaultKeyDamage: LocalizedError, Equatable {
    enum Kind { case missing, mismatched, enclave }
    let kind: Kind
    /// The tag of the public key whose private key is damaged.
    let tag: String

    init(_ kind: Kind, tag: String) {
        self.kind = kind
        self.tag = tag
    }

    var errorDescription: String? {
        switch kind {
        case .enclave: "The Sensitive Vault’s Secure Enclave key is missing or has changed."
        case .missing: "The Sensitive Vault's private key is missing from the Keychain."
        case .mismatched: "The Sensitive Vault's private key in the Keychain does not belong to this vault."
        }
    }
}
