import AppKit

/// Sync replies as the Problems list and the schedule read them.
func verifySyncReport() throws {
    let now = Date(timeIntervalSince1970: 1_800_000_000)
    let quiet = try SyncReport(["more": false, "problems": [], "quarantined": 0], now: now)
    try expect(quiet.problems.isEmpty && quiet.delay(changedMeanwhile: false) == 60)
    try expect(quiet.delay(changedMeanwhile: true) == SyncReport.soon)
    try expect(try SyncReport(["more": true, "problems": [], "quarantined": 0], now: now).delay(changedMeanwhile: false) == 2)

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
    let app = App(profile: testProfile(workspace, keychain: keychain))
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
    keychain.unreadable = [.cloud]
    app.cloud.restore()
    try expect(app.cloud.state == .off && app.problems.entries[.sync]?.first?.message.hasPrefix("Sync is off because") == true)
}
