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

extension Tests {
    @MainActor
    static func lostSharingKey(_ root: URL) async throws {
        let directory = try folder(root.appending(path: "lost-sharing-key"))
        let stale = directory.appending(path: "abandoned.partial")
        try Data([1]).write(to: stale)
        try FileManager.default.setAttributes([.modificationDate: Date.distantPast], ofItemAtPath: stale.path)
        let keys = MemoryPairing()
        let store = OutboxStore(directory: { directory }, read: { try keys.read() }, create: {
            let key = Data(repeating: 1, count: 32)
            try keys.save(key)
            return key
        })
        reject { _ = try store.open(initialize: false) }
        let restored = try store.open(initialize: true)
        expect(!FileManager.default.fileExists(atPath: stale.path))
        try restored.enqueue(InputStream(data: Data("queued".utf8)), kind: .text, source: .share)
        try keys.forget()
        reject { _ = try store.open(initialize: true) }
        expect(try keys.read() == nil && restored.entries().count == 1)
        let rig = try ModelRig(root)
        let model = rig.model(sharing: store)
        keys.fail(.read)
        await model.activate()
        expect(model.problems.all.flatMap(\.actions) == [.retryImports])
        await model.retryImports()
        guard case .resetSharing(let snapshot) = model.problems.all.flatMap(\.actions).last else {
            fatalError("Missing outbox recovery")
        }
        let generation = try restored.generation()
        await model.configure(.forget)
        expect(try model.failure == nil && generation != restored.generation() && keys.read() == nil)
        let recent = directory.appending(path: "new.partial")
        try Data([1]).write(to: recent)
        reject { try store.reset(snapshot) }
        try keys.save(Data(repeating: 1, count: 32))
        let all = OutboxKeyMissing(files: snapshot.files.union([recent.lastPathComponent]))
        reject { try store.reset(all) }
        try keys.forget()
        keys.fail(.read)
        reject { try store.reset(all) }
        expect(try restored.entries().count == 1)
        await model.retryImports()
        await model.resetSharing(all)
        expect(try model.failure == nil && keys.read() != nil && restored.entries().isEmpty)
        expect(!FileManager.default.fileExists(atPath: recent.path))
        expect(model.problems.all.isEmpty)
        _ = try store.open(initialize: false)
    }
}

extension Tests {
    @MainActor
    static func firstSharingKey(_ root: URL) async throws {
        let folder = try folder(root.appending(path: "first-outbox"))
        let keys = MemoryPairing()
        let winningKey = Data(repeating: 3, count: 32)
        // Another creator won after our last read. Never use our losing key.
        let store = OutboxStore(directory: { folder }, read: { try keys.read() }, create: {
            try keys.save(winningKey)
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(errSecDuplicateItem))
        })
        let first = try store.open(initialize: true)
        let generation = try first.generation()
        let second = try store.open(initialize: true)
        expect(try generation != nil && second.generation() == generation)
        try first.enqueue(InputStream(data: Data("early paste".utf8)), kind: .text, source: .paste)
        let queued = try second.entries()[0]
        expect(try second.read(queued).0.generation == generation)
        let rig = try ModelRig(root)
        try rig.calls.reply("capture", ["id": "early", "class": "ordinary"])
        let model = rig.model(sharing: store)
        await model.activate()
        expect(try second.entries().isEmpty && model.waiting.held.isEmpty && model.ready)
    }
}

extension Tests {
    @MainActor
    static func interruptedOpenRetry(_ root: URL) async throws {
        var resumed: [Bool] = []
        for moveAside in [false, true] {
            let rig = try ModelRig(root)
            let model: HistoryModel
            if moveAside {
                let parent = rig.outbox.directory
                let history = try Storage.folder(parent, name: "Draupnir")
                try Data([1]).write(to: history.appending(path: "history.db"))
                model = rig.model(storage: HistoryStore(directory: { try Storage.folder(parent, name: "Draupnir") },
                                                       read: { nil }, create: { Data(count: 32) }))
            } else {
                rig.calls.fail("open", .storageUnavailable)
                model = rig.model()
            }
            await model.activate()
            expect(model.phase == .openFailed && !model.problems.all.isEmpty)
            try rig.outbox.enqueue(InputStream(data: Data("queued".utf8)), kind: .text, source: .share)
            try rig.calls.reply("capture", ["id": "queued", "class": "ordinary"])
            let read = rig.pairing.holdRead()
            let retry = Task {
                if moveAside { await model.setHistoryAside() }
                else { await model.refresh(userInitiated: true) }
            }
            await read.entered()
            expect(model.phase == .opening && model.problems.all.isEmpty)
            model.becameInactive()
            read.release()
            await retry.value
            expect(model.phase == .openFailed)
            await model.activate()
            resumed.append(model.listVisible && rig.calls.capturedTexts == ["queued"])
            let calls = rig.calls.operations
            model.becameInactive()
            await model.activate()
            expect(rig.calls.operations == calls)
        }
        expect(resumed == [true, true], "Resume after Try again and Move history aside: \(resumed)")
    }
}

extension Tests {
    @MainActor
    static func validateSharingReset(_ root: URL) async throws {
        let queue = try folder(root.appending(path: "invalid-reset"))
        let store = OutboxStore(directory: { queue }, read: { nil },
                                create: { fatalError("Reset created a key before validation") })
        try Outbox.rotateGeneration(in: queue)
        let generation = queue.appending(path: "generation")
        let before = try Data(contentsOf: generation)
        let share = queue.appending(path: "kept.share")
        let bytes = Data([1, 2, 3])
        try bytes.write(to: share)
        let unexpected = try folder(queue.appending(path: "unexpected.partial"))
        let snapshot = OutboxKeyMissing(files: [share.lastPathComponent, unexpected.lastPathComponent])
        reject { try store.reset(snapshot) }
        expect(try Data(contentsOf: generation) == before, "Reset rotated the fence before validation")
        expect(try Data(contentsOf: share) == bytes)
        expect(try unexpected.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true)
    }
}

extension Tests {
    @MainActor
    static func unexpectedQueueFolders(_ root: URL) async throws {
        let outbox = try ModelRig(root).outbox
        let queue = outbox.directory
        let old = try folder(queue.appending(path: "stale.partial"))
        try FileManager.default.setAttributes([.modificationDate: Date.distantPast], ofItemAtPath: old.path)
        let share = try folder(queue.appending(path: "item.share"))
        var refused = 0
        do { try Outbox.removeStalePartials(in: queue) } catch is Problem { refused += 1 }
        do { try outbox.discard(["item"]) } catch is Problem { refused += 1 }
        do {
            try Outbox.removeFile(queue.appending(path: "absent.share"))
            fatalError("Missing share cleanup did not report a failure")
        } catch let error as NSError {
            expect(error.domain == NSPOSIXErrorDomain && error.code == Int(ENOENT))
        }
        expect(refused == 2, "Unexpected directories refused by cleanup and discard: \(refused)")
        expect(try [old, share].allSatisfy { try $0.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true })
    }
}
