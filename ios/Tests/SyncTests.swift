import Combine
import Foundation
import Security

@MainActor
private extension ModelRig {
    static let identity = UUID().uuidString.lowercased()
    static let peer = UUID().uuidString.lowercased()
    static func code(restore: Bool) throws -> Pairing {
        let key = Data(repeating: 7, count: 32).base64EncodedString()
        var fields = ["url": "https://relay.example", "root": key, restore ? "token" : "ticket": key]
        if restore { fields["deviceId"] = identity }
        return try Pairing(String(decoding: JSONSerialization.data(withJSONObject: fields), as: UTF8.self))
    }

    var relay: [String] {
        calls.operations.filter { ["join", "devices", "sync", "revoke"].contains($0) }
    }

    func paired() async throws -> HistoryModel {
        try pairing.save(JSONEncoder().encode(Connection(config: Self.code(restore: true).config,
                                                        deviceID: Self.identity)))
        preferences.set(true, forKey: "CloudSyncEnabled")
        let model = model()
        await model.activate()
        return model
    }

    func joined() throws {
        try calls.reply("join", ["config": Self.code(restore: true).config, "deviceId": Self.identity])
    }

    func devices() throws {
        try calls.reply("devices", ["items": [
            ["current": true, "label": "iOS", "id": Self.identity],
            ["current": false, "label": "iOS", "id": Self.peer]
        ]])
    }
}

extension Tests {
    @MainActor
    static func offAndStopped(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = try await rig.paired()
        await model.configure(.disable)
        await model.loadDevices()
        await model.tick()
        model.endVisit()
        let cold = rig.model()
        expect(await cold.backgroundRefresh())
        await cold.activate()
        await cold.loadDevices()
        expect(rig.relay.isEmpty)
        try rig.devices()
        await cold.loadDevices(explicit: true)
        expect(rig.relay == ["devices"])
        let cached = cold.sync.devices!
        expect(cached.confirmed && cached.items[0].suffix != cached.items[1].suffix)
        rig.calls.fail("devices", .unauthorized)
        await cold.loadDevices(explicit: true)
        expect(cold.sync.stop?.code == "unauthorized")
        expect(cold.sync.devices?.items == cached.items && cold.sync.devices?.failure != nil)
        expect(cold.sync.devices?.confirmed == false)
        await cold.configure(.revoke(cached.items[0]))
        await cold.configure(.enable)
        await cold.loadDevices(explicit: true)
        expect(rig.relay == ["devices", "devices"])
        let again = rig.model()
        await again.activate()
        await again.refresh(userInitiated: true)
        await again.tick()
        expect(again.sync.stop?.code == "unauthorized" && rig.relay == ["devices", "devices"])
        await again.syncNow()
        expect(again.sync.stop == nil && rig.relay.last == "sync")

        for code: CoreError.Code in [.accountMismatch, .accountKeyMismatch, .workerOutdated, .updateRequired] {
            rig.calls.fail("sync", code)
            await again.syncNow()
            let count = rig.relay.count
            let relaunch = rig.model()
            expect(await relaunch.backgroundRefresh())
            await relaunch.activate()
            await relaunch.tick()
            expect(rig.relay.count == count && relaunch.sync.stop?.code == code.rawValue)
            await relaunch.syncNow()
            expect(relaunch.sync.stop == nil && rig.relay.count == count + 1)
        }
    }

    @MainActor
    static func timingAndHealth(_ root: URL) async throws {
        let rig = try ModelRig(root)
        try rig.calls.reply("open", ["problems": [["code": "storage_unavailable", "message": "Offline"]]])
        let model = try await rig.paired()
        try rig.calls.reply("sync", ["more": true, "retryAfter": 120, "quarantined": 4,
            "serverTime": 12 * 86400, "overdueSince": 86400,
            "problems": [["code": "conflict", "message": "Conflicts"],
                         ["code": "attachment_unreadable", "message": "Local retry"],
                         ["code": "transfer_failed", "message": "Download retry"],
                         ["code": "clock_skew", "message": "Check clock"]]])
        try rig.calls.reply("maintain", ["problems": [], "more": true])
        await model.tick()
        expect(rig.calls.operations.filter { $0 == "maintain" }.count == 2)
        for code in ["attachment_unreadable", "transfer_failed", "clock_skew"] {
            expect(model.problems.all.contains { $0.code == code })
        }
        expect(model.sync.health.contains { $0.code == "quarantined" && $0.message.contains("4") })
        expect(model.sync.health.contains { $0.code == "archive_overdue" && $0.message.contains("3 days") })
        expect(model.sync.health.filter { $0.code == "conflict" }.count == 1)
        rig.pairing.fail(.read)
        await model.refresh(userInitiated: true)
        expect(model.sync.unreadable != nil && !model.sync.enabled)
        await model.refresh(userInitiated: true)
        expect(model.sync.health.contains { $0.code == "attachment_unreadable" })
        expect(model.problems.all.contains { $0.code == "storage_unavailable" })
        await model.edit(try ModelRig.clip(hidden: false), pinned: true, label: "")
        rig.clock.advance(3)
        await model.tick()
        await model.syncNow()
        await model.loadDevices()
        model.endVisit()
        expect(await model.backgroundRefresh())
        let restored = rig.model()
        expect(await restored.backgroundRefresh())
        rig.clock.advance(116)
        await restored.activate()
        await restored.syncNow()
        expect(rig.relay == ["sync"])
        rig.clock.advance(1)
        rig.calls.fail("sync", .invalid, "Invalid upload identifier")
        expect(!(await model.backgroundRefresh()))
        expect(model.sync.stop == nil && model.sync.failure?.message == "Invalid upload identifier")
        expect(model.sync.health.contains { $0.code == "quarantined" })
        expect(!model.problems.all.flatMap(\.actions).contains(.forgetPairing))
        expect(rig.relay == ["sync", "sync"])
        rig.clock.advance(30)
        expect(await model.backgroundRefresh())
        expect(model.sync.health.isEmpty && model.sync.failure == nil)
        expect(rig.relay.count == 3)
    }

    @MainActor
    static func inFlight(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = try await rig.paired()
        let hold = rig.calls.hold("sync")
        let request = Task { await model.tick() }
        await hold.entered()
        expect(model.syncing)
        await model.edit(try ModelRig.clip(hidden: false), pinned: true, label: "")
        hold.release()
        await request.value
        rig.clock.advance(2)
        rig.calls.fail("sync", .offline)
        await model.tick()
        expect(rig.relay == ["sync", "sync"] && !model.syncing)
        try rig.devices()
        await model.loadDevices()
        rig.calls.fail("revoke", .offline)
        await model.configure(.revoke(model.sync.devices!.items[1]))
        expect(model.sync.devices?.confirmed == false)
        rig.clock.advance(29)
        await model.tick()
        expect(rig.relay.last == "revoke")
        rig.clock.advance(1)
        await model.tick()
        expect(rig.relay.last == "sync")

        let gate = rig.calls.hold("devices")
        try rig.devices()
        let reading = Task { await model.loadDevices() }
        await gate.entered()
        let disable = Task { await model.configure(.disable) }
        while !model.configuring { await Task.yield() }
        let queued = Task { await model.loadDevices() }
        gate.release()
        await reading.value
        await disable.value
        await queued.value
        expect(!model.sync.enabled && model.sync.devices == nil)
        expect(rig.relay.filter { $0 == "devices" }.count == 2)
    }
}

extension Tests {
    @MainActor
    static func transitions(_ root: URL) async throws {
        let ticket = try ModelRig.code(restore: false)
        let restore = try ModelRig.code(restore: true)
        expect(ticket.restoring == nil && restore.restoring == ModelRig.identity)
        let missing = try ModelRig(root)
        let fresh = missing.model()
        await fresh.activate()
        missing.calls.fail("join", .accountMismatch)
        await fresh.configure(.join(ticket))
        let retry = missing.model()
        await retry.activate()
        expect(retry.account == nil && retry.problems.all.flatMap(\.actions).contains(.forgetPairing))
        await retry.configure(.forget)
        expect(retry.sync.stop == nil && missing.calls.operations.contains("forgetAccount"))

        for pairing in [ticket, restore] {
            let rig = try ModelRig(root)
            let model = rig.model()
            await model.activate()
            try rig.joined()
            rig.pairing.fail(.save)
            rig.calls.fail("forgetAccount", .busy, "Binding busy")
            await model.configure(.join(pairing))
            expect(model.sync.pending != nil && !model.sync.enabled)
            expect(model.sync.pendingFailure?.contains("Saving failed") == true)
            expect(model.sync.pendingFailure?.contains("Binding busy") == true)
            let recovery = rig.model()
            await recovery.activate()
            expect(recovery.sync.pending == nil && recovery.sync.notice != nil && recovery.account == nil)
            expect(rig.relay == ["join"])
            expect(recovery.sync.notice?.contains(Device.suffix(of: ModelRig.identity)) == true)
            expect(recovery.sync.notice?.contains("same code") == (pairing.restoring == nil))
            await recovery.acknowledge()
            try rig.joined()
            await recovery.configure(.join(pairing))
            expect(recovery.sync.enabled && recovery.account?.deviceID == ModelRig.identity)
            expect(try rig.pairing.read() != nil && recovery.sync.notice == nil)
            if pairing.restoring == nil {
                try rig.devices()
                await recovery.loadDevices()
            }
            rig.pairing.fail(.forget)
            await recovery.configure(pairing.restoring == nil ? .revoke(recovery.sync.devices!.items[0]) : .forget)
            expect(!recovery.sync.enabled && recovery.sync.pending?.change == .forgetting)
            await recovery.configure(.enable)
            await recovery.loadDevices()
            await recovery.syncNow()
            let end = rig.model()
            await end.activate()
            expect(!end.sync.enabled && end.sync.pending == nil && end.account == nil)
            expect(try rig.pairing.read() == nil)
            expect(rig.relay.filter { $0 == "revoke" }.count == (pairing.restoring == nil ? 1 : 0))
            expect(!rig.relay.contains("sync"))
        }
        let interrupted = try ModelRig(root)
        let current = try await interrupted.paired()
        try interrupted.devices()
        await current.loadDevices()
        let barrier = interrupted.calls.hold("revoke")
        let revoke = Task { await current.configure(.revoke(current.sync.devices!.items[0])) }
        await barrier.entered()
        // Snapshot what would be on disk if the process died in the request.
        let crash = try ModelRig(root)
        try crash.pairing.save(interrupted.pairing.read()!)
        try crash.journal.save(interrupted.journal.load()!)
        barrier.release()
        await revoke.value
        let restart = crash.model()
        await restart.activate()
        await restart.tick()
        expect(!restart.sync.enabled && restart.sync.notice != nil && crash.relay.isEmpty)

        // Unreadable state never silently enables the relay or unbinds history.
        crash.pairing.fail(.read)
        await restart.refresh()
        await restart.syncNow()
        expect(restart.sync.unreadable != nil && !crash.calls.operations.contains("forgetAccount"))
        expect(crash.relay.isEmpty)

        // A crash before receiving the join reply gives no proof the core
        // ever established a new binding. Do not remove an existing one.
        let uncertain = try ModelRig(root)
        try uncertain.journal.save(.init(pending: .init(change: .joining)))
        let check = uncertain.model()
        await check.activate()
        expect(check.sync.notice != nil && !uncertain.calls.operations.contains("forgetAccount"))

        let saved = try ModelRig(root)
        try saved.pairing.save(JSONEncoder().encode(Connection(config: restore.config, deviceID: ModelRig.identity)))
        try saved.journal.save(.init(pending: .init(change: .joining, device: ModelRig.identity)))
        saved.pairing.fail(.read)
        let resuming = saved.model()
        await resuming.activate()
        expect(!resuming.sync.enabled && resuming.sync.pending != nil && !saved.calls.operations.contains("forgetAccount"))
        await resuming.refresh()
        expect(resuming.sync.enabled && resuming.sync.pending == nil)
        let mismatched = try ModelRig(root)
        try mismatched.pairing.save(JSONEncoder().encode(Connection(config: restore.config, deviceID: ModelRig.peer)))
        let wrong = mismatched.model()
        await wrong.activate()
        await wrong.tick()
        expect(wrong.sync.unreadable != nil && mismatched.relay.isEmpty)
        expect(!mismatched.calls.operations.contains("maintain"))
    }
}

extension Tests {
    @MainActor
    static func damagedJournal(_ root: URL) async throws {
        let rig = try ModelRig(root)
        _ = try await rig.paired()
        let path = try rig.journal.location()
        let bad = Data("{".utf8)
        try bad.write(to: path)
        let model = rig.model()
        await model.activate()
        await model.tick()
        expect(model.sync.unreadable != nil && rig.relay.isEmpty)
        expect(!rig.calls.operations.contains("maintain"))
        expect(try Data(contentsOf: path) == bad && rig.pairing.read() != nil)
        await model.configure(.forget)
        expect(try model.failure == nil && rig.pairing.read() == nil)
        expect(rig.calls.operations.filter { $0 == "forgetAccount" }.count == 1)
        await model.tick()
        expect(model.sync.unreadable == nil && rig.calls.operations.contains("maintain"))
        let restarted = rig.model()
        await restarted.activate()
        expect(restarted.sync.account == nil && restarted.sync.unreadable == nil)

        // A filesystem failure cannot authorize replacement of a journal.
        let blocked = try ModelRig(root)
        _ = try await blocked.paired()
        let url = try blocked.journal.location()
        try FileManager.default.moveItem(at: url, to: url.appendingPathExtension("saved"))
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: false)
        let denied = blocked.model()
        await denied.activate()
        await denied.configure(.forget)
        expect(try denied.failure != nil && blocked.pairing.read() != nil)
        expect(!blocked.calls.operations.contains("forgetAccount"))
    }
}

extension Tests {
    @MainActor
    static func interruptedActivation(_ root: URL) async throws {
        let rig = try ModelRig(root)
        _ = try await rig.paired()
        let model = rig.model()
        let read = rig.pairing.holdRead()
        let startup = Task { await model.activate() }
        await read.entered()
        startup.cancel()
        model.becameInactive()
        let prematurelyReady = model.ready
        read.release()
        await startup.value
        await model.activate()
        await model.tick()
        expect(!prematurelyReady && model.sync.enabled && model.ready)
        expect(rig.calls.operations.contains("maintain"))

        let sharing = try ModelRig(root)
        let ocr = Recognition()
        ocr.script(.success("Coffee"))
        ocr.hold()
        let resumed = sharing.model(recognition: ocr)
        try sharing.outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        try sharing.calls.reply("capture", ["id": "photo", "class": "ordinary"])
        let importing = Task { await resumed.activate() }
        try await ocr.held()
        importing.cancel()
        resumed.becameInactive()
        await importing.value
        ocr.release()
        await resumed.activate()
        expect(try sharing.outbox.entries().isEmpty)
        expect(sharing.calls.operations.filter { $0 == "capture" }.count == 1)
    }
}

extension Tests {
    @MainActor
    static func historyGoneBeforeDelete(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        await model.activate()
        try rig.calls.reply("list", ["items": [ModelRig.row(hidden: false)]])
        await model.load()
        expect(model.clips.count == 1)
        rig.calls.fail("delete", .notFound)
        try rig.calls.reply("list", ["items": [ModelRig.row(id: "remaining", hidden: false)]])
        await model.delete(model.clips[0])
        expect(model.failure == nil && model.problems.all.isEmpty, "A peer deletion is already complete")
        expect(model.clips.map(\.id) == ["remaining"], "Reload the current list after a deletion race")
        expect(rig.calls.operations.filter { $0 == "delete" }.count == 1)
        rig.calls.fail("delete", .storageUnavailable)
        await model.delete(model.clips[0])
        expect(model.failure != nil)
    }

    @MainActor
    static func deferredDeletion(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        await model.activate()
        let pending = ["code": "storage_unavailable", "message": "1 file waiting for removal."]
        try rig.calls.reply("delete", ["problems": [pending]])
        await model.delete(try ModelRig.clip(hidden: false))
        expect(model.problems.all.count == 1)
        try rig.calls.reply("maintain", ["problems": [pending], "more": false])
        await model.tick()
        expect(model.problems.all.count == 1)
        rig.clock.advance(3600)
        await model.tick()
        expect(model.problems.all.isEmpty)
        var reports = Problems()
        let entry = Problems.Entry(code: "storage_unavailable", message: "Unavailable")
        reports.set(.history, [entry])
        reports.set(.maintenance, [entry])
        expect(reports.all == [entry])
        reports.set(.maintenance, [Problems.Entry]())
        expect(reports.all == [entry])
    }
}

extension Tests {
    @MainActor
    static func backgroundOpen(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let history = try folder(root.appending(path: "background-history"))
        try Data([1]).write(to: history.appending(path: "history.db"))
        let model = rig.model(storage: HistoryStore(directory: { history }, read: { nil },
                                                   create: { fatalError("Missing key replaced") }))
        expect(!(await model.backgroundRefresh()))
        await model.activate()
        expect(model.problems.all.map(\.code) == ["history_key_missing"])
        expect(!model.problems.all.flatMap(\.actions).contains(.retryImports))
        let transient = try ModelRig(root)
        _ = try await transient.paired()
        transient.calls.fail("open", .storageUnavailable)
        let background = transient.model()
        expect(!(await background.backgroundRefresh()))
        expect(transient.phone.refreshes == 1)
        await background.activate()
        expect(background.ready && background.problems.all.isEmpty)
    }
}

extension Tests {
    @MainActor
    static func boundedRelayPause(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = try await rig.paired()
        let tomorrow = Calendar.current.date(byAdding: .day, value: 1, to: Calendar.current.startOfDay(for: rig.clock.now))!
        rig.clock.advance(tomorrow.timeIntervalSince(rig.clock.now) - 30)
        try rig.calls.reply("sync", ["problems": [], "more": false, "quarantined": 0, "retryAfter": Int.max])
        await model.syncNow()
        let cap = rig.clock.now.addingTimeInterval(3600)
        expect(try model.sync.notBefore == cap && rig.journal.load()?.notBefore == cap)
        let formatted = cap.formatted(date: .abbreviated, time: .shortened)
        expect(model.syncState.contains(formatted))
        await model.syncNow()
        expect(model.message?.contains(formatted) == true)
        rig.clock.advance(-86400)
        let restarted = rig.model()
        await restarted.activate()
        let corrected = rig.clock.now.addingTimeInterval(3600)
        expect(try restarted.sync.notBefore == corrected && rig.journal.load()?.notBefore == corrected)
        await restarted.syncNow()
        await restarted.loadDevices()
        expect(rig.relay == ["sync"])
        try rig.devices()
        await restarted.loadDevices(explicit: true)
        expect(rig.relay == ["sync", "devices"])
        await restarted.configure(.revoke(restarted.sync.devices!.items[1]))
        expect(rig.relay == ["sync", "devices", "revoke"])
        rig.clock.advance(3600)
        await restarted.syncNow()
        expect(rig.relay.last == "sync")
    }
}

extension Tests {
    @MainActor
    static func pausedDeviceRetry(_ root: URL) async throws {
        for code: CoreError.Code in [.workerOutdated, .updateRequired] {
            let rig = try ModelRig(root)
            let model = try await rig.paired()
            await model.configure(.disable)
            rig.calls.fail("devices", code)
            await model.loadDevices(explicit: true)
            expect(model.sync.stop?.code == code.rawValue)
            let restarted = rig.model()
            await restarted.activate()
            await restarted.loadDevices()
            expect(restarted.sync.canCheckDevices && rig.relay == ["devices"])
            try rig.devices()
            await restarted.loadDevices(explicit: true)
            expect(rig.relay == ["devices", "devices"])
            expect(restarted.sync.devices?.confirmed == true && !restarted.sync.enabled)
            expect(try restarted.sync.stop == nil && rig.journal.load()?.stop == nil)
        }
    }
}

extension Tests {
    @MainActor
    static func interruptedJournalForget(_ root: URL) async throws {
        let rig = try ModelRig(root)
        _ = try await rig.paired()
        try Data("{".utf8).write(to: rig.journal.location())
        let model = rig.model()
        await model.activate()
        expect(model.sync.unreadable != nil)
        rig.pairing.fail(.forget)
        await model.configure(.forget)
        expect(try rig.journal.load()?.pending?.change == .forgetting && rig.pairing.read() != nil)
        expect(model.sync.unreadable == nil && model.sync.pendingFailure != nil,
               "A committed Forget intent still reports its replaced journal as unreadable")
        expect(model.problems.all.map(\.code) == ["pairing_unfinished"])
        expect(model.problems.all.flatMap(\.actions) == [.forgetPairing])
        await model.configure(.forget)
        expect(try model.sync.pending == nil && model.problems.all.isEmpty && rig.pairing.read() == nil)
        expect(rig.relay.isEmpty)
    }
}

extension Tests {
    @MainActor
    static func unavailablePairing(_ root: URL) async throws {
        for stopped in [false, true] {
            let rig = try ModelRig(root)
            let model = try await rig.paired()
            // The persisted authorization stop also normally offers Forget.
            if stopped {
                rig.calls.fail("sync", .unauthorized)
                await model.syncNow()
            }
            let journal = try rig.journal.location()
            let before = try Data(contentsOf: journal)
            let credential = try rig.pairing.read()
            let generation = try rig.outbox.generation()
            rig.pairing.fail(.read)
            await model.refresh()
            expect(rig.phone.protectedDataAvailable && model.ready && model.sync.unreadable != nil)
            let actions = model.problems.all.flatMap(\.actions)
            // Exercise the guard too, even if a confirmation sheet was already up.
            await model.configure(.forget)
            expect(!rig.calls.operations.contains("forgetAccount"), "Transient read failure allowed local unbinding")
            expect(!actions.contains(.forgetPairing) && model.failure != nil)
            expect(try Data(contentsOf: journal) == before && rig.pairing.read() == credential)
            expect(try rig.outbox.generation() == generation)
            await model.refresh()
            expect(model.account != nil && model.sync.enabled)
            expect(model.problems.all.flatMap(\.actions).contains(.forgetPairing) == stopped)
            await model.configure(.forget)
            expect(try rig.pairing.read() == nil && rig.calls.operations.filter { $0 == "forgetAccount" }.count == 1)
        }

        // A corrupt journal does not override an inaccessible Keychain.
        let both = try ModelRig(root)
        _ = try await both.paired()
        try Data("{".utf8).write(to: both.journal.location())
        both.pairing.fail(.read)
        let blocked = both.model()
        await blocked.activate()
        expect(!blocked.problems.all.flatMap(\.actions).contains(.forgetPairing))
        await blocked.configure(.forget)
        expect(try both.pairing.read() != nil && !both.calls.operations.contains("forgetAccount"))
        await blocked.refresh()
        expect(blocked.problems.all.flatMap(\.actions) == [.forgetPairing])

        // Successfully read but invalid bytes still need a recovery path.
        let damaged = try ModelRig(root)
        try damaged.pairing.save(Data("{".utf8))
        let recovery = damaged.model()
        await recovery.activate()
        expect(recovery.problems.all.flatMap(\.actions) == [.forgetPairing])
        await recovery.configure(.forget)
        expect(try damaged.pairing.read() == nil && recovery.sync.unreadable == nil)
    }
}

extension Tests {
    @MainActor
    static func pairingDecodeRecovery(_ root: URL) async throws {
        for status in [errSecInteractionNotAllowed, errSecNotAvailable, errSecAuthFailed, OSStatus(-1)] {
            let rig = try ModelRig(root)
            let model = try await rig.paired()
            rig.pairing.failReads(status)
            await model.refresh()
            expect(!model.sync.canForget && !model.problems.all.flatMap(\.actions).contains(.forgetPairing))
            await model.configure(.forget)
            expect(!rig.calls.operations.contains("forgetAccount"))
            rig.pairing.failReads(nil)
            await model.refresh()
            expect(model.sync.enabled)
        }

        let locked = try ModelRig(root)
        let hidden = try await locked.paired()
        locked.pairing.failReads(errSecDecode)
        let read = locked.pairing.holdRead()
        let checking = Task { await hidden.refresh() }
        await read.entered()
        locked.phone.protectedDataAvailable = false
        read.release()
        await checking.value
        await hidden.configure(.forget)
        expect(!hidden.sync.canForget && !locked.calls.operations.contains("forgetAccount"))

        for brokenJournal in [false, true] {
            let rig = try ModelRig(root)
            let model = try await rig.paired()
            if brokenJournal { try Data("{".utf8).write(to: rig.journal.location()) }
            rig.pairing.failReads(errSecDecode)
            await model.refresh()
            await model.tick()
            expect(!rig.calls.operations.contains("maintain") && !rig.calls.operations.contains("forgetAccount"))
            expect(model.sync.canForget && model.problems.all.flatMap(\.actions) == [.forgetPairing],
                   "No recovery from a persistent Keychain decode failure")
            rig.phone.protectedDataAvailable = false
            await model.configure(.forget)
            expect(!rig.calls.operations.contains("forgetAccount"))
            rig.phone.protectedDataAvailable = true
            await model.refresh()
            let commit = rig.calls.hold("forgetAccount")
            let confirmed = Task { await model.configure(.forget) }
            await commit.entered()
            expect(try rig.journal.load()?.pending?.change == .forgetting)
            commit.release()
            await confirmed.value
            expect(try rig.pairing.read() == nil && rig.journal.load()?.pending == nil)
            await model.tick()
            expect(model.sync.loaded && model.sync.unreadable == nil && rig.calls.operations.contains("maintain"))
            expect(rig.relay.isEmpty)
        }

        // Do not honor a stale recovery confirmation if the key recovered
        // or the latest attempt had a different, transient error.
        for status: OSStatus? in [nil, errSecInteractionNotAllowed] {
            let rig = try ModelRig(root)
            let model = try await rig.paired()
            rig.pairing.failReads(errSecDecode)
            await model.refresh()
            rig.pairing.failReads(status)
            await model.configure(.forget)
            expect(try !rig.calls.operations.contains("forgetAccount") && rig.journal.load()?.pending == nil)
            rig.pairing.failReads(nil)
            await model.refresh()
            expect(model.sync.enabled)
        }
    }
}

extension Tests {
    @MainActor
    static func endedRefreshPreservesBackoff(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = try await rig.paired()
        rig.calls.fail("sync", .error)
        await model.syncNow()
        guard let retry = model.sync.retryAt, retry > rig.clock.now else {
            fatalError("Expected automatic retry after a transient failure")
        }
        let list = rig.calls.hold("list")
        let refreshing = Task { await model.refresh(userInitiated: true) }
        await list.entered()
        model.endVisit()
        var updates = 0
        let observation = model.$sync.dropFirst().sink { _ in updates += 1 }
        list.release()
        await refreshing.value
        observation.cancel()
        expect(model.phase == .closed && model.sync.retryAt == retry && updates == 0,
               "An ended visit changed or republished sync status")
        // A stale coordinator resume would make this background poll run,
        // even if the foreground model never published the cleared deadline.
        expect(await model.backgroundRefresh())
        expect(rig.relay == ["sync"] && model.sync.retryAt == retry)
        await model.activate()
        expect(model.sync.retryAt == nil && model.listVisible)
        await model.tick()
        expect(rig.relay == ["sync", "sync"])
    }

    /// Where history says that older synced clips are still arriving, and
    /// how long the sync status keeps saying so.
    @MainActor
    static func loadingHistory(_ root: URL) async throws {
        typealias Loading = SyncReply.Loading
        let clips = try [300, 200, 100].map { try ModelRig.clip(id: "c\($0)", hidden: false, created: $0) }
        expect(Loading(until: nil).row(in: clips, more: true) == 0)
        expect(Loading(until: nil).row(in: [], more: false) == 0)
        expect(Loading(until: 400).row(in: clips, more: true) == 0)
        expect(Loading(until: 250).row(in: clips, more: true) == 1)
        expect(Loading(until: 200).row(in: clips, more: true) == 1)
        expect(Loading(until: 50).row(in: clips, more: true) == nil, "A further page may hold the row's place")
        expect(Loading(until: 50).row(in: clips, more: false) == 3)

        let rig = try ModelRig(root)
        let model = try await rig.paired()
        let rows = [300, 200, 100].map { ModelRig.row(id: "c\($0)", hidden: false, created: $0) }
        func synced(_ loading: [String: Any]?, more: Bool = true) async throws {
            var reply: [String: Any] = ["problems": [], "more": more, "quarantined": 0]
            reply["loading"] = loading
            try rig.calls.reply("sync", reply)
            try rig.calls.reply("list", ["items": rows])
            await model.syncNow()
        }
        // Each successful sync reloads the list, so clips and row move together.
        try await synced([:])
        expect(model.clips.count == 3 && model.sync.more && model.sync.loading == Loading(until: nil))
        expect(model.loadingRow == 0)
        try await synced(["until": 250])
        expect(model.loadingRow == 1)
        try await synced(["until": 50])
        expect(!model.hasMore && model.loadingRow == 3)
        model.board = .private
        expect(model.loadingRow == nil, "Private clips never sync")
        model.board = .all

        rig.calls.fail("sync", .offline)
        await model.syncNow()
        expect(model.sync.failure != nil && model.sync.loading == Loading(until: 50))
        try rig.calls.reply("sync", ["problems": [], "more": true, "quarantined": 0, "loading": ["until": "soon"]])
        await model.syncNow()
        expect(model.sync.failure != nil && model.sync.loading == Loading(until: 50), "Malformed loading was accepted")
        try await synced(nil, more: false)
        expect(model.sync.failure == nil && model.sync.loading == nil && model.loadingRow == nil)

        try await synced(["until": 250])
        await model.configure(.disable)
        expect(model.sync.loading == nil && model.loadingRow == nil)
        await model.configure(.enable)
        try await synced(["until": 250])
        expect(model.loadingRow == 1)
        rig.calls.fail("sync", .unauthorized)
        await model.syncNow()
        expect(model.sync.stop != nil && model.sync.loading == nil && model.loadingRow == nil)
    }
}
