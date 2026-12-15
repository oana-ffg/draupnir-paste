import AppKit

/// History sync (docs/sync.md). Credentials live in the profile's key store.
/// Every sync operation runs on one serial queue, so a request from Settings
/// waits for a running sync instead of failing, and a timed sync never
/// overlaps another. Sync runs when the drawer opens, about 2 s after a local
/// change and every 60 s while it is on.
final class Cloud {
    enum State: Equatable {
        /// No credentials on this Mac.
        case unpaired
        /// Paired; sync is off.
        case off
        case on
        /// The relay rejected this device's credentials. Sync stops until the pairing is forgotten.
        case revoked
    }

    /// Shown in Settings, word for word on every platform.
    static let explanation = "Sync history between your devices (end-to-end encrypted). Copies from your other "
        + "devices appear in this drawer. Sensitive Vault items, possible secrets, local files and agent slots "
        + "never leave this device."

    private unowned let app: App
    private let network = DispatchQueue(label: "Draupnir.cloud", qos: .utility)
    private var timer: Timer?
    private var syncing = false
    /// The drawer opened or history changed while a sync ran.
    private var again = false
    /// The wait after a failed sync: 30 s, doubling to 15 minutes.
    private var backoff: TimeInterval = 0
    private var lastSynced: Date?
    private(set) var state = State.unpaired
    /// Called after `state` or `status` changes, to redraw Settings.
    var changed: () -> Void = {}
    var enabled: Bool { state == .on }
    private var keys: KeyStore { app.profile.keys }

    init(_ app: App) { self.app = app }

    var status: String {
        switch state {
        case .unpaired: return "Not paired. Set up the first device, or join with a pairing code from a paired device."
        case .off: return "Paired. Sync is off."
        case .revoked: return "This device was revoked, so sync has stopped. Forget the pairing to pair it again."
        case .on:
            if syncing { return "Syncing…" }
            if let failure = app.problems.entries[.sync]?.first { return failure.message }
            guard let lastSynced else { return "Sync is on." }
            return "Sync is on. Last synced at \(lastSynced.formatted(date: .omitted, time: .shortened))."
        }
    }

    /// Read whether this Mac is paired and sync is on. When the Keychain
    /// cannot say, sync stays off and the Problems list says why.
    func restore() {
        do {
            let paired = try keys.read(.cloud) != nil
            set(!paired ? .unpaired : try keys.read(.cloudEnabled) == "enabled" ? .on : .off)
        } catch {
            set(.off)
            app.problems.report(.sync, code: "error", "Sync is off because its setting could not be read. \(error.localizedDescription)")
        }
    }

    // MARK: Schedule

    /// The drawer opened or the Mac woke.
    func syncNow() { schedule(0) }

    /// History changed on this Mac. While sync is failing, the backoff decides.
    func modified() { if backoff == 0 { schedule(SyncReport.soon) } }

    private func schedule(_ delay: TimeInterval) {
        guard state == .on else { return }
        if syncing {
            again = true
            return
        }
        if let timer, timer.fireDate.timeIntervalSinceNow <= delay { return }
        timer?.invalidate()
        let timer = Timer(timeInterval: delay, repeats: false) { [weak self] _ in
            self?.timer = nil
            self?.sync()
        }
        // Also while a dialog is open.
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    private func sync() {
        guard state == .on, !syncing else { return }
        syncing = true
        again = false
        changed()
        request("sync") { [weak self] result in
            guard let self else { return }
            self.syncing = false
            // Turned off, forgotten or revoked meanwhile.
            guard self.state == .on else { return self.changed() }
            do {
                let report = try SyncReport(result.get(), now: .now)
                self.backoff = 0
                self.lastSynced = .now
                self.app.problems.clear(.sync)
                self.app.problems.set(.syncReport, report.problems)
                self.app.drawer?.changed()
                self.changed()
                self.schedule(report.delay(changedMeanwhile: self.again))
            } catch {
                self.syncFailed(error)
            }
        }
    }

    private func syncFailed(_ error: Error) {
        if error.coreCode == .unauthorized { return revoked() }
        backoff = min(max(30, backoff * 2), 900)
        app.problems.report(.sync, code: error.coreCode?.rawValue ?? "error", "Sync failed: \(error.localizedDescription)")
        changed()
        schedule(backoff)
    }

    private func revoked() {
        stop()
        set(.revoked)
        app.problems.clear(.syncReport)
        app.problems.report(.sync, code: CoreError.Code.unauthorized.rawValue,
                            "This device was revoked, so sync has stopped.",
                            action: .init(title: "Forget Pairing…") { [weak self] in self?.forget() })
    }

    private func stop() {
        timer?.invalidate()
        timer = nil
        backoff = 0
    }

    private func set(_ state: State) {
        self.state = state
        changed()
    }

    // MARK: Requests

    /// Run a sync operation after any running one. The stored configuration
    /// is added for operations that need it; `then` runs on the sync queue
    /// with the reply, before `completion` runs on the main thread.
    private func request(_ op: String, _ fields: JSON = [:], then: @escaping (JSON) throws -> Void = { _ in },
                         completion: @escaping (Result<JSON, Error>) -> Void) {
        let keys = keys
        network.async {
            let result = Result { () throws -> JSON in
                var request = fields
                request["op"] = op
                if !["bootstrap", "join", "forgetAccount"].contains(op) {
                    guard let config = try keys.read(.cloud) else { throw Failure("Pair this Mac first.") }
                    request["config"] = config
                }
                let reply = try Core.call(request)
                try then(reply)
                return reply
            }
            DispatchQueue.main.async { completion(result) }
        }
    }

    /// The outcome of something the user asked for: a revoked device stops
    /// syncing; other failures are shown in a dialog.
    private func finished(_ result: Result<JSON, Error>, then: (JSON) throws -> Void) {
        do { try then(result.get()) } catch {
            if error.coreCode == .unauthorized && state != .unpaired { revoked() }
            app.alert(error.localizedDescription)
        }
    }

    private func endpoint() throws -> String {
        guard let config = try keys.read(.cloud) else { throw Failure("Pair this Mac first.") }
        return try Pairing.endpoint(of: config)
    }

    // MARK: What the user does in Settings

    /// Create the first device of a new history on the user's own relay.
    func setUp() {
        authenticate("Set up encrypted history sync") { [weak self] _ in
            guard let self, self.state == .unpaired else { return }
            let input = NSTextField(frame: NSRect(x: 0, y: 0, width: 420, height: 24))
            input.placeholderString = "https://relay.example.org"
            guard confirm("Set up the first device", "Enter the HTTPS address of your own relay (see the Worker’s README).",
                          action: "Continue", accessory: input) else { return }
            let url = input.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            guard confirm("Create the first device?", "\(url)\n\nSync stays off until you turn it on.", action: "Create") else { return }
            let keys = self.keys
            self.request("bootstrap", ["url": url], then: { try keys.add(.cloud, $0.required("config"), nil) }) { [weak self] result in
                self?.finished(result) { reply in
                    self?.set(.off)
                    let fingerprint = label(try reply.required("digest"), 13)
                    fingerprint.isSelectable = true
                    fingerprint.sizeToFit()
                    confirm("Enroll this device", "In your Worker project, run npm run enroll -- \(try reply.required("deviceId")) "
                            + "and supply this enrollment fingerprint on standard input. Then turn sync on.", accessory: fingerprint)
                }
            }
        }
    }

    /// Join a history with a pairing code from a paired device.
    func join() {
        authenticate("Join encrypted history sync") { [weak self] _ in
            guard let self, self.state == .unpaired else { return }
            let input = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 420, height: 24))
            guard confirm("Enter a pairing code", "On a paired device, choose Pair Another Device in Draupnir’s sync "
                          + "settings and copy its pairing code. Paste it here.", action: "Continue", accessory: input) else { return }
            let code = input.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            input.stringValue = ""
            let endpoint: String
            do { endpoint = try Pairing.endpoint(of: code) } catch { return self.app.alert(error.localizedDescription) }
            guard confirm("Join the history at this relay?", "\(endpoint)\n\nJoin only a relay you set up yourself. "
                          + "Sync stays off until you turn it on.", action: "Join") else { return }
            let keys = self.keys
            // Store the configuration the core returns, never the code.
            self.request("join", ["config": code], then: { try keys.add(.cloud, $0.required("config"), nil) }) { [weak self] result in
                self?.finished(result) { _ in
                    self?.set(.off)
                    if confirm("This Mac joined your history", "Turn sync on now?", action: "Turn On Sync", cancel: "Not Now") {
                        self?.turnOn(confirmed: true)
                    }
                }
            }
        }
    }

    func turnOn(confirmed: Bool = false) {
        guard state == .off else { return }
        let endpoint: String
        do { endpoint = try self.endpoint() } catch { return app.alert(error.localizedDescription) }
        let enable = { [weak self] in
            guard let self else { return }
            do {
                try self.keys.set(.cloudEnabled, "enabled")
                self.set(.on)
                self.syncNow()
            } catch { self.app.alert(error.localizedDescription) }
        }
        if confirmed { return enable() }
        authenticate("Turn on encrypted history sync") { _ in
            guard confirm("Turn on sync?", "\(Cloud.explanation)\n\nRelay: \(endpoint)", action: "Turn On") else { return }
            enable()
        }
    }

    func turnOff() {
        guard state == .on, confirm("Turn off sync?", "Local history and the pairing stay on this Mac.", action: "Turn Off") else { return }
        do {
            try keys.delete(.cloudEnabled)
            stop()
            set(.off)
            app.problems.clear(.sync)
            app.problems.clear(.syncReport)
        } catch { app.alert(error.localizedDescription) }
    }

    /// Make a one-time pairing code and show it as a QR code. Nothing is
    /// shown when the screen locked or the Mac slept meanwhile, and the code
    /// is withdrawn from the screen when that happens while it shows.
    func pair() {
        guard state == .on || state == .off else { return }
        let endpoint: String
        do { endpoint = try self.endpoint() } catch { return app.alert(error.localizedDescription) }
        let locks = app.locks
        let current = { [weak app] in app?.locks == locks }
        authenticate("Make a pairing code") { [weak self] _ in
            guard current(), confirm("Pair another device?", "Draupnir makes a one-time pairing code for \(endpoint). It works once, "
                                     + "within 10 minutes. Anyone who has it can join your history.", action: "Make Code") else { return }
            self?.request("pair") { result in
                guard current() else { return }
                self?.finished(result) { reply in
                    guard let expires = reply["expires"] as? NSNumber else { throw Failure("Invalid pairing reply") }
                    PairingPanel(code: try reply.required("code"), expires: Date(timeIntervalSince1970: expires.doubleValue),
                                 showing: current) { code, done in
                        self?.app.io.copy(item: ["kind": "text", "text": code], concealed: true, completion: done)
                    }.present()
                }
            }
        }
    }

    /// The devices paired with this history.
    func devices(completion: @escaping (Result<[SyncDevice], Error>) -> Void) {
        request("devices") { [weak self] result in
            if case .failure(let error) = result, error.coreCode == .unauthorized, self?.state != .unpaired { self?.revoked() }
            completion(result.flatMap { reply in Result { try SyncDevice.list(reply) } })
        }
    }

    /// Revoke a device, this Mac included. Revoking this Mac also forgets its pairing.
    func revoke(_ device: SyncDevice, completion: @escaping () -> Void) {
        authenticate("Revoke a device") { [weak self] _ in
            let (title, body) = device.current
                ? ("Revoke this Mac?", "This Mac stops syncing and forgets the pairing. Its local history stays. "
                   + "To sync again, pair it with a new code from another device.")
                : ("Revoke \(device.name)?", "It can no longer sync with your history. What it already downloaded stays on it.")
            guard let self, confirm(title, body, action: "Revoke") else { return }
            let keys = self.keys
            self.request("revoke", ["deviceId": device.id], then: { _ in
                // The core has already forgotten the account.
                if device.current { try Cloud.deleteCredentials(keys) }
            }) { [weak self] result in
                self?.finished(result) { _ in
                    if device.current { self?.forgotten() }
                    completion()
                }
            }
        }
    }

    /// Unbind this Mac from its history so it can be paired again.
    func forget() {
        guard state != .unpaired,
              confirm("Forget the pairing on this Mac?", "Sync stops, local history stays, and this Mac can be paired again. "
                      + "Its credential stays valid on the relay until another device revokes it.", action: "Forget")
        else { return }
        let keys = keys
        request("forgetAccount", then: { _ in try Cloud.deleteCredentials(keys) }) { [weak self] result in
            self?.finished(result) { _ in self?.forgotten() }
        }
    }

    private static func deleteCredentials(_ keys: KeyStore) throws {
        try keys.delete(.cloudEnabled)
        try keys.delete(.cloud)
    }

    private func forgotten() {
        stop()
        lastSynced = nil
        set(.unpaired)
        app.problems.clear(.sync)
        app.problems.clear(.syncReport)
    }
}
