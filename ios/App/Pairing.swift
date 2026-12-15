import Foundation

/// A one-time pairing code from a desktop (`url`, `root`, `ticket`), or a
/// full configuration (`url`, `root`, `token`, `deviceId`) as stored after
/// joining or kept as a recovery copy. Re-encode the parsed object so the URL
/// shown for confirmation always belongs to the exact JSON object passed to
/// the native bridge.
struct Pairing: Sendable {
    let endpoint: String
    let config: String
    /// For a full configuration: the device identity it restores. Nil for
    /// a one-time code, which makes a new identity.
    let restoring: String?

    init(_ raw: String) throws {
        let invalid = Problem("Scan a valid Draupnir pairing code with a trusted HTTPS relay address.")
        guard raw.utf8.count <= 8192, let object = try JSONSerialization.jsonObject(with: Data(raw.utf8)) as? [String: Any]
        else { throw invalid }
        func key(_ name: String) -> Bool {
            guard let value = object[name] as? String else { return false }
            return value.utf8.count == 44 && Data(base64Encoded: value)?.count == 32
        }
        let fields = Set(object.keys)
        let code = fields == ["url", "root", "ticket"] && key("ticket")
        let configuration = fields == ["url", "root", "token", "deviceId"] && key("token")
            && (object["deviceId"] as? String).flatMap(UUID.init(uuidString:)) != nil
            && (object["deviceId"] as? String)?.utf8.count == 36
        guard code || configuration, key("root"),
              let value = object["url"] as? String,
              value.utf8.allSatisfy({ $0 < 128 }),
              let components = URLComponents(string: value),
              components.scheme == "https", components.user == nil, components.password == nil,
              components.query == nil, components.fragment == nil,
              ["", "/"].contains(components.path),
              let host = components.host, !host.isEmpty,
              host.allSatisfy({ $0.isLetter || $0.isNumber || $0 == "." || $0 == "-" }),
              components.port.map({ (1...65535).contains($0) }) ?? true
        else { throw invalid }
        endpoint = "https://" + host + (components.port.map { ":\($0)" } ?? "")
        guard value == endpoint || value == endpoint + "/" else { throw invalid }
        config = String(decoding: try JSONSerialization.data(withJSONObject: object), as: UTF8.self)
        restoring = configuration ? object["deviceId"] as? String : nil
    }
}

/// Stored in the Keychain as JSON. Field names are kept from earlier versions.
struct Connection: Codable, Sendable {
    let config: String
    let deviceID: String
}

extension Connection {
    func validated() throws -> Account {
        let parsed = try Pairing(config)
        guard parsed.restoring?.lowercased() == deviceID.lowercased() else {
            throw Problem("The saved pairing has a different device ID.")
        }
        return Account(endpoint: parsed.endpoint, deviceID: deviceID.lowercased())
    }
}

struct Account: Equatable, Sendable {
    let endpoint: String
    let deviceID: String
}
