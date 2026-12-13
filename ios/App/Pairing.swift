import Foundation

/// Re-encode the parsed object so the URL shown for confirmation always
/// belongs to the exact JSON object passed to the native bridge.
struct Pairing: Sendable {
    let endpoint: String
    let config: String

    init(_ raw: String) throws {
        let invalid = Problem("Scan a valid Draupnir pairing code with a trusted HTTPS Worker address.")
        guard raw.utf8.count <= 8192, let object = try JSONSerialization.jsonObject(with: Data(raw.utf8)) as? [String: Any],
              object.count == 4,
              let deviceID = object["deviceId"] as? String,
              UUID(uuidString: deviceID)?.uuidString.lowercased() == deviceID,
              let root = object["root"] as? String, Data(base64Encoded: root)?.count == 32,
              let token = object["token"] as? String, Data(base64Encoded: token)?.count == 32,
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
    }
}

struct Connection: Codable, Sendable {
    let config: String
    let deviceID: String
}

struct Account: Sendable {
    let endpoint: String
    let deviceID: String
    let enabled: Bool
}
