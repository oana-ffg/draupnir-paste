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

extension Tests {
    @MainActor
    static func recovery(_ root: URL) async throws {
        let parent = try folder(root.appending(path: "recovery"))
        let directory = try Storage.folder(parent, name: "Draupnir")
        let manager = FileManager.default
        let key = Data(repeating: 3, count: 32)
        func store(_ read: @escaping @Sendable () throws -> Data?) -> HistoryStore {
            HistoryStore(directory: { try Storage.folder(parent, name: "Draupnir") },
                         read: read, create: { key })
        }
        let missing = store { nil }
        expect(try missing.open().key == key)
        reject { try missing.moveAside() }
        let files = ["history.db", "history.db-wal", "history.db-shm", "Images/blob", "history.db.spool/object"]
        _ = try folder(directory.appending(path: "Images"))
        _ = try folder(directory.appending(path: "history.db.spool"))
        for path in files { try Data(path.utf8).write(to: directory.appending(path: path)) }
        let locked = store { throw Problem("Locked") }
        let restored = store { key }
        reject { try locked.moveAside() }
        reject { try restored.moveAside() }
        let rig = try ModelRig(root)
        for storage in [locked, restored] {
            rig.calls.fail("open", .newerSchema)
            let model = rig.model(storage: storage)
            await model.activate()
            expect(!model.ready && model.problems.all.allSatisfy { !$0.actions.contains(.setHistoryAside) })
        }
        let other = try ModelRig(root)
        let model = other.model(storage: missing)
        await model.activate()
        expect(!model.ready && model.problems.all.contains { $0.actions.contains(.setHistoryAside) })
        other.phone.protectedDataAvailable = false
        await model.setHistoryAside()
        expect(!model.ready && manager.fileExists(atPath: directory.appending(path: "history.db").path))
        other.phone.protectedDataAvailable = true
        await model.setHistoryAside()
        expect(model.ready && other.calls.operations.contains("open"))
        expect(try manager.contentsOfDirectory(atPath: directory.path).isEmpty)
        let parked = try manager.contentsOfDirectory(at: parent, includingPropertiesForKeys: nil)
            .filter { $0.lastPathComponent != "Draupnir" }
        expect(parked.count == 1)
        for path in files { expect(try Data(contentsOf: parked[0].appending(path: path)) == Data(path.utf8)) }
    }
}
