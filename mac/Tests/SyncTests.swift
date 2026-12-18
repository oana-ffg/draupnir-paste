import AppKit

/// Sync replies as the Problems list and the schedule read them.
func verifySyncReport() throws {
    let now = Date(timeIntervalSince1970: 1_800_000_000)
    let attachments = try SyncReport(["more": false, "quarantined": 0, "problems": [
        ["code": "attachment_unreadable", "message": "Read failure"],
        ["code": "transfer_failed", "message": "Download failure"]
    ]], now: now)
    try expect(attachments.problems.first?.message.contains("receipt") == true)
    try expect(attachments.problems.last?.message.contains("64 minutes") == true)
    let quiet = try SyncReport(["more": false, "problems": [], "quarantined": 0], now: now)
    try expect(quiet.problems.isEmpty && quiet.delay(changedMeanwhile: false) == 60)
    try expect(quiet.delay(changedMeanwhile: true) == SyncReport.soon && SyncReport.soon == 2)
    // More to come continues shortly, sooner than the debounce for local changes.
    let more = try SyncReport(["more": true, "problems": [], "quarantined": 0], now: now)
    try expect(more.delay(changedMeanwhile: false) == 0.5 && more.delay(changedMeanwhile: true) == SyncReport.continuation)
    try expect(quiet.loading == nil && more.loading == nil)

    // A newest-first catch-up says how far it got: nothing yet, or up to a capture time.
    let started = try SyncReport(["more": true, "problems": [], "quarantined": 0, "loading": [:]], now: now)
    try expect(started.loading == SyncReport.Loading(until: nil))
    let filling = try SyncReport(["more": true, "problems": [], "quarantined": 0, "loading": ["until": 1_799_913_600]], now: now)
    try expect(filling.loading == SyncReport.Loading(until: 1_799_913_600))
    for loading: Any in ["soon", NSNull(), [1_799_913_600], ["until": "yesterday"], ["until": NSNull()]] {
        let reply: JSON = ["more": true, "problems": [], "quarantined": 0, "loading": loading]
        try expect(failure { try SyncReport(reply, now: now) }?.localizedDescription == "Invalid sync reply")
    }

    // The relay's pause wins over everything, and the list says when sync continues.
    let throttled = try SyncReport(["more": true, "problems": [], "quarantined": 0, "retryAfter": 270], now: now)
    try expect(throttled.delay(changedMeanwhile: true) == 270)
    try expect(throttled.problems.map(\.code) == ["rate_limited"] && throttled.problems[0].message.contains("5 minutes"))

    // Overdue archiving counts the days left before the relay's 14-day grace
    // ends, by the relay's clock when it answered.
    let server = now.addingTimeInterval(-86400)
    let overdue = try SyncReport([
        "more": false, "quarantined": 2, "serverTime": server.timeIntervalSince1970,
        "overdueSince": server.addingTimeInterval(-3 * 86400).timeIntervalSince1970,
        "problems": [["code": "archive_overdue", "message": "core text"], ["code": "quarantined", "message": "2 set aside"]]
    ], now: now)
    try expect(overdue.problems.map(\.code) == ["archive_overdue", "quarantined"])
    try expect(overdue.problems[0].message == SyncReport.overdue(daysLeft: 11) && overdue.problems[1].message == "2 set aside")
    let late = try SyncReport(["more": false, "quarantined": 0, "overdueSince": now.addingTimeInterval(-20 * 86400).timeIntervalSince1970,
                               "problems": [["code": "archive_overdue", "message": "core text"]]], now: now)
    try expect(late.problems[0].message.contains("from today"))
    for broken: JSON in [["problems": [], "quarantined": 0], ["more": false, "quarantined": 0], ["more": false, "problems": []]] {
        try expect(failure { try SyncReport(broken, now: now) }?.localizedDescription == "Invalid sync reply")
    }

    let due = Date(timeIntervalSince1970: 1_000_000)
    try expect(SyncReport.daysLeft(overdueSince: due, now: due) == 14)
    try expect(SyncReport.daysLeft(overdueSince: due, now: due.addingTimeInterval(13.5 * 86400)) == 1)
    try expect(SyncReport.daysLeft(overdueSince: due, now: due.addingTimeInterval(14 * 86400)) == 0)
    try expect(SyncReport.daysLeft(overdueSince: due, now: due.addingTimeInterval(30 * 86400)) == 0)
    try expect(SyncReport.overdue(daysLeft: 1).contains("in 1 day.") && SyncReport.overdue(daysLeft: 5).contains("in 5 days."))
}

/// The device list: this Mac first, then by last contact; unnamed and
/// pre-v2 devices (null fields) still listed.
func verifyDevices() throws {
    let now = Date(timeIntervalSince1970: 1_800_000_000)
    let devices = try SyncDevice.list(["items": [
        ["id": "a", "label": "Old PC", "created": NSNull(), "lastSeen": NSNull(), "current": false],
        ["id": "b", "label": NSNull(), "created": 1_700_000_000, "lastSeen": now.timeIntervalSince1970 - 3 * 86400, "current": false],
        ["id": "c", "label": "Studio Mac", "created": 1_700_000_000, "lastSeen": now.timeIntervalSince1970 - 600, "current": true],
        ["id": "d", "label": "iPhone", "created": 1_700_000_000, "lastSeen": now.timeIntervalSince1970 - 7200, "current": false]
    ]])
    try expect(devices.map(\.id) == ["c", "d", "b", "a"])
    try expect(devices[0].name == "Studio Mac (this Mac)" && devices[2].name == "Unnamed device")
    try expect(devices[0].seen(now: now) == "Last seen within the hour")
    try expect(devices[3].seen(now: now) == "Last seen: not recorded" && devices[3].created == nil)
    try expect(devices[2].seen(now: now).hasPrefix("Last seen ") && devices[2].seen(now: now).contains("3"))
    // Two devices with the same name differ by their short id, in the list and the revoke prompt.
    let twins = try SyncDevice.list(["items": [
        ["id": "0123456789abcdef", "label": "MacBook", "current": false], ["id": "fedcba9876543210", "label": "MacBook", "current": false]
    ]])
    try expect(twins.map(\.shortID) == ["01234567", "fedcba98"])
    try expect(twins.map(\.revokeTitle) == ["Revoke MacBook (01234567)?", "Revoke MacBook (fedcba98)?"])
    try expect(devices[0].revokeTitle == "Revoke this Mac (c)?")
    for broken: JSON in [[:], ["items": [["label": "x", "current": false]]], ["items": [["id": "x"]]]] {
        try expect(failure { try SyncDevice.list(broken) }?.localizedDescription == "Invalid device list")
    }
}

/// Pairing codes and full configurations name an HTTPS relay; anything else is refused before joining.
func verifyPairing() throws {
    func code(_ fields: JSON) throws -> String {
        String(decoding: try JSONSerialization.data(withJSONObject: fields), as: UTF8.self)
    }
    let root = Data(repeating: 1, count: 32).base64EncodedString()
    try expect(try Pairing.endpoint(of: code(["url": "https://relay.example.org", "root": root, "ticket": "t"]))
               == "https://relay.example.org")
    try expect(try Pairing.endpoint(of: code(["url": "https://relay.example.org/", "root": root, "token": "t", "deviceId": "d"]))
               == "https://relay.example.org/")
    let refused = [
        try code(["url": "http://relay.example.org", "root": root, "ticket": "t"]),
        try code(["url": "https://relay.example.org/path", "root": root, "ticket": "t"]),
        try code(["url": "https://user@relay.example.org", "root": root, "ticket": "t"]),
        try code(["url": "https://relay.example.org", "ticket": "t"]),
        try code(["url": "https://relay.example.org", "root": root]),
        "not a code", "", String(repeating: " ", count: 5000)
    ]
    for text in refused {
        try expect(failure { try Pairing.endpoint(of: text) } is Failure)
    }
    try expect(Pairing.countdown(601) == "10:01" && Pairing.countdown(59.9) == "0:59" && Pairing.countdown(-3) == "0:00")
    let image = try PairingPanel.qr(try code(["url": "https://relay.example.org", "root": root, "ticket": root]))
    try expect(image.size.width >= 200 && image.size.width <= 300 && image.size.width == image.size.height)
}

/// The sync operations' request and reply shapes against the real core,
/// without a relay: a relay address on the loopback interface where nothing
/// listens, so every network request fails at once as `offline`.
func verifySyncCore(_ workspace: URL) throws {
    let first = try Core.call(["op": "bootstrap", "url": "https://127.0.0.1:9"])
    let config = try first.required("config")
    try expect(!first.string("deviceId").isEmpty && !first.string("digest").isEmpty)
    try expect(try Pairing.endpoint(of: config) == "https://127.0.0.1:9")
    for (op, extra) in [("sync", [:]), ("pair", [:]), ("devices", [:]), ("revoke", ["deviceId": first.string("deviceId")])]
        as [(String, JSON)] {
        var request = extra
        request["op"] = op
        request["config"] = config
        try expect(failure { try Core.call(request) }?.coreCode == .offline)
    }
    try expect(failure { try Core.call(["op": "devices", "config": "{}"]) }?.coreCode == .invalid)
    try expect(failure { try Core.call(["op": "join", "config": "not a code"]) }?.coreCode == .invalidPairing)
    try Core.call(["op": "forgetAccount"])

    // The app's sync state follows the stored credentials, and a failed sync
    // is a problem with the core's code, not an alert.
    let keychain = FakeKeychain()
    var notified: [String] = []
    let app = App(profile: testProfile(workspace, keychain: keychain, notify: { notified.append($0) }))
    var changes = 0
    app.cloud.changed = { changes += 1 }
    app.cloud.restore()
    try expect(app.cloud.state == .unpaired && changes == 1)
    keychain.items[.cloud] = config
    app.cloud.restore()
    try expect(app.cloud.state == .off && !app.cloud.enabled)
    keychain.items[.cloudEnabled] = "enabled"
    app.cloud.restore()
    try expect(app.cloud.state == .on && app.cloud.status == "Sync is on.")
    app.cloud.syncNow()
    let deadline = Date.now + 20
    while app.problems.entries[.sync] == nil && Date.now < deadline { RunLoop.main.run(until: .now + 0.02) }
    try expect(app.problems.entries[.sync]?.map(\.code) == ["offline"] && app.cloud.state == .on)
    try expect(app.cloud.status.hasPrefix("Sync failed: "))
    var listed: Result<[SyncDevice], Error>?
    app.cloud.devices { listed = $0 }
    while listed == nil && Date.now < deadline { RunLoop.main.run(until: .now + 0.02) }
    guard case .failure(let error) = listed, error.coreCode == .offline else { throw Failure("Listed devices without a relay") }
    try verifySyncKeychain(workspace, config: config)
    try verifyTerminalFailures(workspace, config: config)
    try verifyDeviceRefresh(workspace, config: config)
    try verifySyncTransitions(app, keychain, config: config)
    try verifyReenable(app, keychain, config: config)
    try verifyJoinAndRevocation(app, keychain, config: config)
    // Only the revocation was urgent enough to notify, once.
    try expect(notified == ["This device was revoked, so sync has stopped."])
}

/// Run the main run loop until `done`, for at most 20 s.
func waitFor(_ done: () -> Bool, line: Int = #line) throws {
    let deadline = Date.now + 20
    while !done() && Date.now < deadline { RunLoop.main.run(until: .now + 0.02) }
    try expect(done(), line: line)
}

/// Sync's state across failures and transitions (AR-M8, M9, M17, M18).
func verifySyncTransitions(_ app: App, _ keychain: FakeKeychain, config: String) throws {
    let cloud = app.cloud, tag = KeyItem.tag(of: config)
    func unpaired() -> Bool { [Keychain.Account.cloud, .cloudEnabled, .cloudState].allSatisfy { keychain.items[$0] == nil } }

    // A settings read failure is not "off": maintenance waits, nothing is written, and Try Again reads again.
    keychain.unreadable = [.cloudEnabled]
    cloud.restore()
    try expect(cloud.state == .unknown && cloud.maintenance == nil && cloud.nextSync == nil)
    try expect(app.problems.entries[.sync]?.first?.message.hasPrefix("Sync is paused because") == true)
    try expect(keychain.items[.cloudEnabled] == "enabled" && keychain.items[.cloudState] == nil)
    keychain.unreadable = []
    cloud.restore()
    try expect(cloud.state == .on && cloud.maintenance == true && app.problems.entries[.sync] == nil)

    // Enablement belongs to one credential: a flag left by another pairing does not turn this one on.
    keychain.items[.cloudEnabled] = KeyItem.tag(of: "another configuration")
    cloud.restore()
    try expect(cloud.state == .off && cloud.maintenance == false)
    keychain.items[.cloudEnabled] = tag
    cloud.restore()
    try expect(cloud.state == .on)

    // A request queued behind another never reads the credential once sync is off.
    let gate = DispatchSemaphore(value: 0), lock = NSLock()
    var reads = 0
    keychain.onRead = { account in
        guard account == .cloud, !Thread.isMainThread else { return }
        if lock.withLock({ reads += 1; return reads }) == 1 { gate.wait() }
    }
    var first: Result<[SyncDevice], Error>?, second: Result<[SyncDevice], Error>?
    cloud.devices { first = $0 }
    cloud.devices { second = $0 }
    try waitFor { lock.withLock { reads } == 1 }
    cloud.disable()
    gate.signal()
    try waitFor { first != nil && second != nil }
    keychain.onRead = { _ in }
    try expect(lock.withLock { reads } == 1 && cloud.state == .off && keychain.items[.cloudEnabled] == nil)
    for result in [first, second] {
        guard case .failure(let error)? = result, error is Cloud.Superseded else { throw Failure("A superseded request answered") }
    }

    // While off, Settings lists devices only when asked; while on, at once.
    var relayed = 0
    keychain.onRead = { account in if account == .cloud && !Thread.isMainThread { lock.withLock { relayed += 1 } } }
    let section = SyncSection(cloud)
    func descendants(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(descendants) }
    func shows(_ text: String) -> Bool {
        descendants(section.view).contains {
            (($0 as? NSButton)?.title == text || ($0 as? NSTextField)?.stringValue == text) && !$0.isHiddenOrHasHiddenAncestor
        }
    }
    section.refresh(devices: true)
    try expect(shows("Show Devices") && !shows("Loading devices…") && !shows("Show Enrollment Details…"))
    RunLoop.main.run(until: .now + 0.2)
    try expect(lock.withLock { relayed } == 0)
    keychain.items[.cloudEnabled] = tag
    cloud.restore()
    section.refresh(devices: true)
    try expect(shows("Loading devices…") && !shows("Show Devices"))
    try waitFor { shows("Try Again") }
    keychain.onRead = { _ in }
    try expect(lock.withLock { relayed } == 1)

    // An unenrolled first device is not revoked by the relay's 401, and can show its enrollment details.
    keychain.items[.cloudState] = CloudRecord(.enrolling, tag: tag, fingerprint: "ZmluZ2VycHJpbnQ=").stored
    cloud.restore()
    try expect(cloud.state == .on && cloud.enrolling)
    section.refresh(devices: false)
    try expect(shows("Show Enrollment Details…"))
    cloud.synced(.failure(CoreError(.unauthorized, "Unauthorized")))
    try expect(cloud.state == .on && app.problems.entries[.sync]?.first?.message.hasPrefix("The relay has not accepted") == true)
    cloud.synced(.success(["more": false, "problems": [], "quarantined": 0, "loading": [:]]))
    try expect(cloud.state == .on && !cloud.enrolling && keychain.items[.cloudState] == nil && app.problems.entries[.sync] == nil)
    try expect(cloud.loading == SyncReport.Loading(until: nil))

    // A revocation is recorded for this credential and survives a relaunch.
    cloud.synced(.failure(CoreError(.unauthorized, "Unauthorized")))
    try expect(cloud.state == .revoked && keychain.items[.cloudState] == "revoked \(tag)" && cloud.nextSync == nil)
    try expect(cloud.loading == nil)
    cloud.restore()
    try expect(cloud.state == .revoked && app.problems.entries[.sync]?.first?.action?.title == "Forget Pairing…")
    keychain.items[.cloudState] = nil

    // Every trigger waits for the backoff and the relay's retryAfter; busy retries soon without backing off.
    var clock = Date.now.addingTimeInterval(86400)
    let timed = Cloud(app, now: { clock })
    timed.restore()
    try expect(timed.state == .on)
    func next(_ seconds: TimeInterval) -> Bool { abs((timed.nextSync ?? .distantPast).timeIntervalSince(clock) - seconds) < 0.001 }
    timed.synced(.failure(CoreError(.offline, "Offline")))
    try expect(next(30))
    timed.syncNow()
    timed.modified()
    try expect(next(30))
    timed.synced(.failure(CoreError(.offline, "Offline")))
    try expect(next(60))
    timed.synced(.success(["more": true, "problems": [], "quarantined": 0, "retryAfter": 270]))
    try expect(next(270))
    timed.syncNow()
    timed.modified()
    try expect(next(270))
    clock += 300
    timed.synced(.failure(CoreError(.busy, "Busy")))
    try expect(next(Cloud.contention))
    // The latest report says what is still loading; a failed sync keeps it, and a report without it ends it.
    timed.synced(.success(["more": true, "problems": [], "quarantined": 0, "loading": ["until": 1_700_000_000]]))
    try expect(next(SyncReport.continuation) && timed.loading == SyncReport.Loading(until: 1_700_000_000))
    timed.synced(.failure(CoreError(.busy, "Busy")))
    try expect(timed.loading == SyncReport.Loading(until: 1_700_000_000))
    timed.synced(.success(["more": false, "problems": [], "quarantined": 0]))
    try expect(next(SyncReport.interval) && timed.loading == nil)
    timed.modified()
    try expect(next(SyncReport.soon))
    // Turning sync off ends it too: nothing arrives meanwhile.
    timed.synced(.success(["more": true, "problems": [], "quarantined": 0, "loading": [:]]))
    timed.disable()
    try expect(timed.nextSync == nil && keychain.items[.cloudEnabled] == nil && timed.loading == nil)

    // Forgetting records its intent first; a forget that stopped half way is
    // still unfinished after a relaunch, and running it again finishes it.
    keychain.items[.cloudEnabled] = tag
    cloud.restore()
    keychain.unwritable = [.cloud]
    cloud.forgetPairing()
    try expect(cloud.transitioning)
    try waitFor { !cloud.transitioning }
    try expect(cloud.state == .cleanup(.forget) && keychain.items[.cloud] == config)
    try expect(keychain.items[.cloudState] == "forgetting \(tag)" && keychain.items[.cloudEnabled] == nil)
    try expect(app.problems.entries[.sync]?.first?.action?.title == "Finish Forgetting")
    cloud.restore()
    try expect(cloud.state == .cleanup(.forget))
    keychain.unwritable = []
    cloud.forgetPairing()
    try waitFor { !cloud.transitioning }
    try expect(cloud.state == .unpaired && unpaired() && app.problems.entries[.sync] == nil)

    // A new pairing starts off, even after an earlier flag; a credential that
    // could not be stored stays in memory until saving it works.
    keychain.items[.cloudEnabled] = "enabled"
    keychain.unwritable = [.cloud]
    var connected = false
    cloud.connect(["op": "bootstrap", "url": "https://127.0.0.1:9"]) { connected = true }
    try waitFor { !cloud.transitioning }
    try expect(cloud.state == .cleanup(.store) && !connected && cloud.enrolling && keychain.items[.cloud] == nil)
    try expect(keychain.items[.cloudEnabled] == nil && keychain.items[.cloudState]?.hasPrefix("enrolling ") == true)
    try expect(app.problems.entries[.sync]?.first?.action?.title == "Try Saving Again")
    keychain.unwritable = []
    cloud.storeAgain()
    guard let stored = keychain.items[.cloud] else { throw Failure("The credential was not saved") }
    try expect(cloud.state == .off && cloud.enrolling && app.problems.entries[.sync] == nil)
    try expect(keychain.items[.cloudState]?.hasPrefix("enrolling \(KeyItem.tag(of: stored)) ") == true)
    cloud.restore()
    try expect(cloud.state == .off && cloud.enrolling)
    cloud.forgetPairing()
    try waitFor { !cloud.transitioning }
    try expect(cloud.state == .unpaired && unpaired())
}

/// Use the actual state machine with a synthetic relay and a controlled
/// response to the account-mismatch dialog. No network request or prompt.
private func verifyJoinAndRevocation(_ app: App, _ keychain: FakeKeychain, config: String) throws {
    var operations: [String] = [], prompts = 0, successes = 0
    let cloud = Cloud(app, call: { request in
        let op = request.string("op")
        operations.append(op)
        switch op {
        case "join":
            if operations.count == 1 { throw CoreError(.accountMismatch, "Earlier binding") }
            return ["config": config]
        case "revoke":
            // A crash from here on must never reactivate a revoked credential.
            try expect(keychain.items[.cloudEnabled] == nil)
            keychain.unwritable = [.cloudState]
            return [:]
        case "forgetAccount": return [:]
        default: throw Failure("Unexpected transport request")
        }
    }, confirmForget: { prompts += 1; return true })
    cloud.restore()
    try expect(cloud.state == .unpaired)
    guard let stale = cloud.maintenanceBatch() else { throw Failure("Missing local maintenance") }
    cloud.connect(["op": "join"]) { successes += 1 }
    try expect(failure(stale) is Cloud.Superseded)
    cloud.connect(["op": "join"]) { successes += 1 }
    try expect(cloud.maintenance == nil)
    try waitFor { !cloud.transitioning }
    try expect(operations == ["join", "forgetAccount", "join"] && prompts == 1 && successes == 1)
    try expect(cloud.state == .off && !cloud.enrolling && keychain.items[.cloud] == config)
    keychain.items[.cloudEnabled] = KeyItem.tag(of: config)
    cloud.restore()
    let device = try SyncDevice.list(["items": [["id": "test", "current": true]]])[0]
    cloud.revokeThisMac(device)
    try waitFor { !cloud.transitioning }
    try expect(cloud.state == .cleanup(.forget) && cloud.nextSync == nil)
    let relaunched = Cloud(app)
    relaunched.restore()
    try expect(!relaunched.enabled && keychain.items[.cloudEnabled] == nil)
    keychain.unwritable = []
    cloud.forgetPairing()
    cloud.forgetPairing()
    try waitFor { !cloud.transitioning }
    try expect(cloud.state == .unpaired && keychain.items[.cloud] == nil)
    try expect(operations.suffix(2) == ["revoke", "forgetAccount"])
}

/// Re-enable while an old request is still in the Keychain. Its answer
/// cannot change the new pairing or consume its only scheduled sync.
private func verifyReenable(_ app: App, _ keychain: FakeKeychain, config: String) throws {
    keychain.items[.cloud] = config
    keychain.items[.cloudEnabled] = KeyItem.tag(of: config)
    let gate = DispatchSemaphore(value: 0), lock = NSLock()
    var reading = false, calls = 0, finished = false
    var clock = Date.now.addingTimeInterval(-1)
    let cloud = Cloud(app, now: { clock }, call: { _ in
        lock.withLock { calls += 1 }
        throw CoreError(.unauthorized, "Revoked")
    })
    cloud.restore()
    keychain.onRead = { account in
        guard account == .cloud, !Thread.isMainThread else { return }
        lock.withLock { reading = true }
        gate.wait()
    }
    let beforeLock = cloud.currentDecision()
    try expect(beforeLock())
    app.lock()
    try expect(!beforeLock())
    let beforeRestart = cloud.currentDecision()
    cloud.syncNow()
    try waitFor { lock.withLock { reading } }
    clock = .now + 3600
    cloud.disable()
    cloud.enable()
    try expect(!beforeRestart())
    cloud.changed = { finished = true }
    gate.signal()
    try waitFor { finished }
    keychain.onRead = { _ in }
    try expect(lock.withLock { calls } == 0 && cloud.state == .on && cloud.nextSync == clock)
    cloud.disable()
    keychain.items[.cloud] = nil
}

private func verifyDeviceRefresh(_ workspace: URL, config: String) throws {
    let keychain = FakeKeychain()
    keychain.items[.cloud] = config
    let app = App(profile: testProfile(workspace, keychain: keychain))
    let calls = NSLock()
    var total = 0
    let cloud = Cloud(app, now: { Date.now + 86400 }, call: { request in
        switch request.string("op") {
        case "devices":
            calls.withLock { total += 1 }
            return ["items": []]
        case "join": return ["config": config]
        default: throw Failure("Unexpected request")
        }
    })
    let section = SyncSection(cloud)
    cloud.changed = { section.refresh(devices: false) }
    cloud.devicesChanged = { section.devicesChanged() }
    func button(_ title: String, in view: NSView) -> NSButton? {
        if let button = view as? NSButton, button.title == title { return button }
        for child in view.subviews {
            if let found = button(title, in: child) { return found }
        }
        return nil
    }
    cloud.restore()
    section.refresh(devices: true)
    guard let show = button("Show Devices", in: section.view) else { throw Failure("Missing Show Devices") }
    show.performClick(nil)
    try waitFor { button("Refresh", in: section.view) != nil }
    try expect(calls.withLock { total } == 1)
    section.close()
    section.devicesChanged()
    section.refresh(devices: true)
    try expect(button("Show Devices", in: section.view) != nil)
    keychain.items[.cloud] = nil
    cloud.restore()
    cloud.connect(["op": "join"]) { cloud.devicesChanged() }
    try waitFor { !cloud.transitioning }
    try waitFor { button("Refresh", in: section.view) != nil }
    try expect(calls.withLock { total } == 2)
    cloud.enable()
    try waitFor { calls.withLock { total } == 3 && button("Refresh", in: section.view) != nil }
    section.close()
    cloud.synced(.failure(CoreError(.updateRequired, "Synthetic refusal")))
    section.refresh(devices: true)
    guard let manual = button("Show Devices", in: section.view) else { throw Failure("Automatic device lookup while halted") }
    try expect(calls.withLock { total } == 3)
    manual.performClick(nil)
    try waitFor { calls.withLock { total } == 4 && button("Refresh", in: section.view) != nil }
    cloud.disable()
    try expect(button("Show Devices", in: section.view) != nil)
}

private func verifyTerminalFailures(_ workspace: URL, config: String) throws {
    let keys = FakeKeychain()
    keys.items[.cloud] = config
    keys.items[.cloudEnabled] = "enabled"
    var notices = 0
    let app = App(profile: testProfile(workspace, keychain: keys, notify: { _ in notices += 1 }))
    let now = Date.now + 86400
    let cloud = Cloud(app, now: { now }, call: { _ in throw Failure("Unexpected automatic sync") })
    cloud.restore()
    for code: CoreError.Code in [.accountKeyMismatch, .accountMismatch, .updateRequired, .invalid] {
        let before = notices
        cloud.synced(.success(["more": true, "problems": [], "quarantined": 0, "loading": ["until": 1_700_000_000]]))
        try expect(cloud.loading != nil)
        cloud.synced(.failure(CoreError(code, "Synthetic refusal")))
        cloud.syncNow()
        cloud.modified()
        // Paused sync brings nothing more, so nothing shows as loading.
        try expect(cloud.nextSync == nil && cloud.maintenance == true && cloud.loading == nil)
        try expect(notices == before + 1)
        let problem = app.problems.entries[.sync]?.first
        try expect(problem?.code == code.rawValue && problem?.action != nil)
        if code != .updateRequired {
            try expect(problem?.action?.title == "Forget Pairing…")
        }
        cloud.disable()
        cloud.enable()
        try expect(cloud.nextSync != nil)
    }
    cloud.synced(.failure(CoreError(.workerOutdated, "Cutover")))
    cloud.syncNow()
    cloud.modified()
    try expect(cloud.nextSync == now + 900)
    cloud.disable()
}

private func verifySyncKeychain(_ workspace: URL, config: String) throws {
    let keychain = FakeKeychain()
    let app = App(profile: testProfile(workspace, keychain: keychain))
    let tag = KeyItem.tag(of: config)
    keychain.items[.cloud] = config
    keychain.items[.cloudEnabled] = tag
    let cloud = Cloud(app, now: { .distantFuture }, call: { _ in throw Failure("Unexpected automatic sync") })
    // Failed enrollment and revocation writes must never replace a history warning.
    app.problems.report(.history, code: "historyWarning", "Synthetic warning")
    keychain.items[.cloudState] = CloudRecord(.enrolling, tag: tag, fingerprint: "ZmluZ2VycHJpbnQ=").stored
    keychain.unwritable = [.cloudState]
    cloud.restore()
    cloud.synced(.success(["more": false, "problems": [], "quarantined": 0]))
    let afterEnrollment = app.problems.entries[.history]?.first?.code
    try expect(app.problems.entries[.syncKeychain]?.first?.action != nil)
    app.problems.report(.notifications, code: "error", "Earlier failure")
    cloud.synced(.failure(CoreError(.unauthorized, "Unauthorized")))
    try waitFor { app.problems.entries[.notifications] == nil }
    try expect(app.problems.entries[.syncKeychain] != nil)
    try expect(afterEnrollment == "historyWarning" && app.problems.entries[.history]?.first?.code == "historyWarning")
    keychain.unwritable = []
    cloud.restore()
    cloud.synced(.success(["more": false, "problems": [], "quarantined": 0]))
    try expect(app.problems.entries[.syncKeychain] == nil)
}
