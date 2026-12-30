import CryptoKit
import Foundation
import LocalAuthentication
import Security

/// Which installation this is. The production app keeps the data directory
/// and Keychain service it always had. Any other bundle identifier (a
/// development build, or a run outside a bundle) gets a data directory, an
/// agent socket (inside that directory) and a Keychain service of its own, so
/// it can never open production history without production's keys.
struct Identity: Equatable {
    static let production = "com.firefungames.draupnir"
    let directory: URL
    let keychainService: String

    init(bundle: String?, applicationSupport: URL) {
        guard let bundle, bundle == Self.production else {
            let name = bundle ?? "unbundled"
            // Short and fixed-length, so the agent socket's path fits in `sockaddr_un`.
            let digest = SHA256.hash(data: Data(name.utf8)).prefix(4).map { String(format: "%02x", $0) }.joined()
            directory = applicationSupport.appending(path: "Draupnir-dev-\(digest)", directoryHint: .isDirectory)
            keychainService = "\(Self.production).dev.\(digest)"
            return
        }
        directory = applicationSupport.appending(path: "Draupnir", directoryHint: .isDirectory)
        keychainService = Self.production
    }

    static var current: Identity {
        Identity(bundle: Bundle.main.bundleIdentifier, applicationSupport: .applicationSupportDirectory)
    }
}

/// A Keychain item found without reading its value. `tag` pairs a vault
/// private key with its public key (see `VaultKeys.tag`); items written
/// before tags existed have none.
struct KeyItem: Equatable {
    let tag: String?

    /// A stable name for a stored value that does not reveal it, so a record
    /// about one key or credential never applies to another.
    static func tag(of value: String) -> String {
        "sha256:" + Data(SHA256.hash(data: Data(value.utf8))).base64EncodedString()
    }
}

/// The Keychain items startup, the vault and sync read and write. The probe
/// and tests use `MemoryKeychain`.
struct KeyStore {
    /// The item's bytes, or nil when there is none. `context` is an
    /// authentication the user already gave, for the vault's private keys.
    var readData: (Keychain.Account, LAContext?) throws -> Data?
    /// Whether the item exists, and its tag, without reading its value or prompting.
    var find: (Keychain.Account) throws -> KeyItem?
    /// Add an item that does not exist yet.
    var add: (Keychain.Account, String, _ tag: String?) throws -> Void
    /// Replace an unprotected item's value in one step, or add it.
    var set: (Keychain.Account, String) throws -> Void
    /// Removing an item that does not exist succeeds.
    var delete: (Keychain.Account) throws -> Void

    func read(_ account: Keychain.Account, context: LAContext? = nil) throws -> String? {
        guard let data = try readData(account, context) else { return nil }
        guard let value = String(data: data, encoding: .utf8), !value.isEmpty else { throw Failure("Unreadable Keychain item") }
        return value
    }
}

/// The data protection Keychain, under one service.
struct Keychain {
    enum Account: String, CaseIterable {
        case history, cloud, cloudEnabled
        /// How far this Mac's sync pairing got (`CloudRecord`).
        case cloudState
        /// The vault keys of slot A (the names used before slots existed) and slot B (`VaultSlot`).
        case vaultPrivate, vaultPublic, vaultEnclave, vaultPrivateB, vaultPublicB, vaultEnclaveB
        /// Which vault slot is in use, and which one a reset is filling (`VaultSlots`).
        case vaultSlots

        /// Readable only with user presence.
        var protected: Bool { self == .vaultPrivate || self == .vaultPrivateB }
    }

    let service: String

    private func query(_ account: Account) -> JSON {
        [kSecClass as String: kSecClassGenericPassword,
         kSecUseDataProtectionKeychain as String: true,
         kSecAttrService as String: service,
         kSecAttrAccount as String: account.rawValue]
    }

    private static func check(_ status: OSStatus) throws {
        guard status == errSecSuccess else { throw KeychainError(status: status) }
    }

    func readData(_ account: Account, context: LAContext?) throws -> Data? {
        var request = query(account)
        request[kSecReturnData as String] = true
        if let context { request[kSecUseAuthenticationContext as String] = context }
        var result: CFTypeRef?
        let status = SecItemCopyMatching(request as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        try Self.check(status)
        guard let data = result as? Data, !data.isEmpty else { throw Failure("Unreadable Keychain item") }
        return data
    }

    func find(_ account: Account) throws -> KeyItem? {
        var request = query(account)
        request[kSecReturnAttributes as String] = true
        let context = LAContext()
        context.interactionNotAllowed = true
        request[kSecUseAuthenticationContext as String] = context
        var result: CFTypeRef?
        let status = SecItemCopyMatching(request as CFDictionary, &result)
        switch status {
        case errSecItemNotFound: return nil
        // It exists, but even its attributes need the user: no tag to compare.
        case errSecInteractionNotAllowed: return KeyItem(tag: nil)
        default:
            try Self.check(status)
            let tag = ((result as? JSON)?[kSecAttrGeneric as String] as? Data).flatMap { String(data: $0, encoding: .utf8) }
            return KeyItem(tag: tag)
        }
    }

    func add(_ account: Account, _ value: String, tag: String?) throws {
        var request = query(account)
        request[kSecValueData as String] = Data(value.utf8)
        if let tag { request[kSecAttrGeneric as String] = Data(tag.utf8) }
        let protection = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        if account.protected {
            var error: Unmanaged<CFError>?
            guard let access = SecAccessControlCreateWithFlags(nil, protection, .userPresence, &error)
            else { throw Failure("Cannot enforce user presence for the Sensitive Vault.") }
            request[kSecAttrAccessControl as String] = access
        } else {
            request[kSecAttrAccessible as String] = protection
        }
        try Self.check(SecItemAdd(request as CFDictionary, nil))
    }

    func set(_ account: Account, _ value: String) throws {
        precondition(!account.protected, "Protected items are added once and never rewritten")
        let status = SecItemUpdate(query(account) as CFDictionary, [kSecValueData as String: Data(value.utf8)] as CFDictionary)
        if status == errSecItemNotFound { return try add(account, value, tag: nil) }
        try Self.check(status)
    }

    func delete(_ account: Account) throws {
        let status = SecItemDelete(query(account) as CFDictionary)
        if status != errSecItemNotFound { try Self.check(status) }
    }

    var store: KeyStore {
        KeyStore(readData: readData, find: find, add: add, set: set, delete: delete)
    }
}

/// A Keychain failure, with its status so callers can tell a cancelled
/// prompt from a missing or damaged item.
struct KeychainError: LocalizedError {
    let status: OSStatus
    var errorDescription: String? {
        "Keychain • " + (SecCopyErrorMessageString(status, nil) as String? ?? String(status))
    }
    var cancelled: Bool { status == errSecUserCanceled }
    /// The item is readable only while the Mac is unlocked, and it is locked.
    var locked: Bool { status == errSecInteractionNotAllowed }
}

/// Keychain items in memory, as the real Keychain behaves: adding an item
/// that exists fails. For the footprint probe and tests.
final class MemoryKeychain {
    var items: [Keychain.Account: String] = [:]
    var tags: [Keychain.Account: String] = [:]

    var store: KeyStore {
        KeyStore(readData: { [self] account, _ in items[account].map { Data($0.utf8) } },
                 find: { [self] account in items[account] == nil ? nil : KeyItem(tag: tags[account]) },
                 add: { [self] account, value, tag in
                     guard items[account] == nil else { throw Failure("Keychain • The item already exists.") }
                     items[account] = value
                     tags[account] = tag
                 },
                 set: { [self] account, value in items[account] = value },
                 delete: { [self] account in
                     items[account] = nil
                     tags[account] = nil
                 })
    }
}
