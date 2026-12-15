import Foundation
import Security

extension Tests {
    static func packaging() throws {
        func plist(_ path: String) throws -> [String: Any] {
            let data = try Data(contentsOf: URL(fileURLWithPath: path))
            return try PropertyListSerialization.propertyList(from: data, format: nil) as! [String: Any]
        }
        let app = try plist("App/Info.plist")
        let scene = app["UIApplicationSceneManifest"] as? [String: Any]
        expect(scene?["UIApplicationSupportsMultipleScenes"] as? Bool == false)
        let share = try plist("Share/Info.plist")
        let groups = try plist("Shared/Draupnir.entitlements")["keychain-access-groups"] as! [String]
        let group = kSecAttrAccessGroup as String
        for secret in [Secret.history, .pairing] {
            expect(try secret.attributes(in: app)[group] as? String == groups[0])
            reject { _ = try secret.attributes(in: share) }
        }
        for info in [app, share] {
            expect(try Secret.outbox.attributes(in: info)[group] as? String == groups[1])
        }
        reject { _ = try Secret.history.attributes(in: [:]) }
        // SQLCipher uses these calls for locking. Never claim a disk-space
        // check without a corresponding change to the bundled database.
        for target in ["App", "Share"] {
            let manifest = try plist(target + "/PrivacyInfo.xcprivacy")
            let reasons = manifest["NSPrivacyAccessedAPITypes"] as! [[String: Any]]
            expect(reasons.allSatisfy {
                ($0["NSPrivacyAccessedAPITypeReasons"] as? [String])?.contains("E174.1") == false
            })
        }
    }
}
