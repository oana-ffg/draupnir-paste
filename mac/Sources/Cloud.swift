import AppKit
import CoreImage.CIFilterBuiltins

final class Cloud {
    private unowned let app: App
    private let network = DispatchQueue(label: "Draupnir.cloud", qos: .utility)
    private var timer: Timer?
    private var busy = false
    private var retry: TimeInterval = 0
    private(set) var enabled = false
    lazy var status = label("Cloud Sync is off", 12, .secondaryLabelColor)

    private var keys: Startup.KeyStore { app.profile.keys }

    init(_ app: App) { self.app = app }

    /// Read whether sync is on. When the Keychain cannot say, sync stays off
    /// and the Problems list says why; the rest of the app runs.
    func restore() {
        do { enabled = try keys.read(.cloudEnabled) == "enabled" }
        catch {
            enabled = false
            app.problems.report(.sync, code: "error", "Sync is off because its setting could not be read. \(error.localizedDescription)")
        }
    }

    func modified() { if retry == 0 { schedule(4) } }

    func schedule(_ delay: TimeInterval) {
        guard enabled, !busy else { return }
        if let timer, timer.fireDate.timeIntervalSinceNow <= delay { return }
        timer?.invalidate()
        timer = Timer.scheduledTimer(withTimeInterval: delay, repeats: false) { [weak self] _ in
            self?.timer = nil
            self?.run("sync") { [weak self] reply in
                guard let self, self.enabled else { return }
                self.retry = 0
                let time = Date.now.formatted(date: .omitted, time: .shortened)
                self.status.stringValue = reply["warning"] as? String ?? "Synced at \(time)"
                if let warning = reply["warning"] as? String {
                    self.app.problems.report(.sync, code: "warning", warning)
                } else { self.app.problems.clear(.sync) }
                self.app.drawer?.changed()
                self.schedule(reply["more"] as? Bool == true ? 2 : 60)
            }
        }
    }

    private func run(_ op: String, extra: JSON = [:], finished: @escaping (JSON) throws -> Void) {
        // A timed sync waits quietly: the running request schedules the next sync when it ends.
        guard !busy else {
            if op != "sync" { confirm("Sync is busy", "Please retry after the current request.") }
            return
        }
        busy = true
        status.stringValue = "Working…"
        network.async { [self, keys] in
            let result = Result {
                var request = extra
                request["op"] = op
                if op != "bootstrap" && op != "join" {
                    guard let config = try keys.read(.cloud) else { throw Failure("Pair this device first.") }
                    request["config"] = config
                }
                let response = try Core.call(request)
                if op == "bootstrap" || op == "join" {
                    let source = op == "bootstrap" ? response : request
                    try keys.add(.cloud, source.required("config"))
                }
                return response
            }
            DispatchQueue.main.async { [self] in
                busy = false
                guard op != "sync" || enabled else { return }
                do {
                    status.stringValue = enabled ? "Cloud Sync enabled" : "Cloud Sync is off"
                    try finished(result.get())
                    if op != "sync" { schedule(3) }
                } catch {
                    status.stringValue = error.localizedDescription
                    if op == "sync" {
                        app.problems.report(.sync, code: error.coreCode?.rawValue ?? "error", error.localizedDescription)
                    } else { app.alert(error.localizedDescription) }
                    retry = min(max(30, retry * 2), 900)
                    schedule(retry)
                }
            }
        }
    }

    func prompt(_ operation: String) {
        authenticate("Manage encrypted history sync") { [weak self] _ in
            guard let self else { return }
            do { try self.manage(operation) }
            catch { self.app.alert(error.localizedDescription) }
        }
    }

    private static func details(_ config: String) throws -> JSON {
        guard config.utf8.count <= 4096,
              let info = try JSONSerialization.jsonObject(with: Data(config.utf8)) as? JSON,
              let components = URLComponents(string: info.string("url")), components.scheme == "https",
              components.host != nil, components.user == nil, components.password == nil,
              components.query == nil, components.fragment == nil, ["", "/"].contains(components.path)
        else { throw Failure("A valid pairing configuration with an HTTPS origin is required.") }
        return info
    }

    private func manage(_ op: String) throws {
        if op == "disable" {
            guard confirm("Turn off Cloud Sync?", "An in-flight request may finish. Local history and credentials are kept.", action: "Turn off") else { return }
            if enabled { try keys.delete(.cloudEnabled) }
            enabled = false
            timer?.invalidate()
            timer = nil
            status.stringValue = "Cloud Sync is off"
            return
        }
        guard !busy else { throw Failure("A request is in progress. Try again shortly.") }
        let config = try keys.read(.cloud)
        if op == "bootstrap" || op == "join" {
            guard config == nil else { throw Failure("Already paired. Use Enable to resume this account.") }
            let joining = op == "join"
            let frame = NSRect(x: 0, y: 0, width: 420, height: 24)
            let input = joining ? NSSecureTextField(frame: frame) : NSTextField(frame: frame)
            guard confirm(joining ? "Enter private pairing configuration" : "Enter self-hosted Worker URL",
                          joining ? "Use a fresh private configuration issued for this device." : "Use the HTTPS origin only.",
                          action: "Continue", accessory: input) else { return }
            let value = input.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            input.stringValue = ""
            let endpoint = joining ? try Self.details(value).required("url") : value
            guard confirm(joining ? "Join this history?" : "Create the first device?",
                          "\(endpoint)\n\nSync remains off until explicitly enabled.", action: joining ? "Join" : "Create") else { return }
            run(op, extra: [joining ? "config" : "url": value]) { reply in
                if !joining {
                    let identifier = try reply.required("deviceId")
                    let fingerprint = label(try reply.required("digest"), 13)
                    fingerprint.isSelectable = true
                    fingerprint.sizeToFit()
                    confirm("Enroll this device", "Run npm run enroll -- \(identifier) in your Worker project. Supply this enrollment fingerprint on standard input.", accessory: fingerprint)
                }
                else { confirm("Device joined", "Choose Enable to sync history.") }
            }
            return
        }
        guard let config else { throw Failure("Create the first device or join an existing history.") }
        let info = try Self.details(config)
        let endpoint = try info.required("url")
        switch op {
        case "enable":
            guard confirm("Enable Cloud Sync?", "Sync eligible history and retention policy with \(endpoint). Live clipboards stay local.", action: "Enable") else { return }
            if !enabled { try keys.add(.cloudEnabled, "enabled") }
            enabled = true
            schedule(0)
        case "pair":
            guard confirm("Issue a device credential?", "A new device will have access to encrypted history at \(endpoint).", action: "Pair") else { return }
            run(op) { [weak self] reply in try self?.showPrivate(reply.required("config")) }
        case "revoke":
            let input = NSTextField(frame: NSRect(x: 0, y: 0, width: 350, height: 24))
            guard confirm("Revoke another device", "Enter its device UUID.", action: "Continue", accessory: input) else { return }
            let id = input.stringValue.lowercased()
            guard UUID(uuidString: id) != nil, id != info.string("deviceId") else { throw Failure("Invalid or local device ID.") }
            guard confirm("Revoke \(id)?", "Access at \(endpoint) will stop. Previously downloaded data remains on the device.", action: "Revoke") else { return }
            run(op, extra: ["deviceId": id]) { _ in confirm("Device revoked", endpoint) }
        case "forget":
            guard !enabled else { throw Failure("Disable Cloud Sync before forgetting credentials.") }
            guard confirm("Forget credentials on this Mac?", "Ensure a recovery copy exists. History remains bound to this account. Server access is not revoked.", action: "Forget") else { return }
            try keys.delete(.cloud)
        case "recovery": try showPrivate(config)
        default: throw Failure("Unknown cloud action")
        }
    }

    private func showPrivate(_ config: String) throws {
        let info = try Self.details(config)
        let value = config
        let image = NSImageView()
        let field = NSTextField(wrappingLabelWithString: "")
        field.isSelectable = true
        field.lineBreakMode = .byCharWrapping
        field.preferredMaxLayoutWidth = 460
        field.widthAnchor.constraint(equalToConstant: 460).isActive = true
        image.widthAnchor.constraint(equalToConstant: 300).isActive = true
        image.heightAnchor.constraint(equalToConstant: 300).isActive = true
        let qr = CIFilter.qrCodeGenerator()
        qr.message = Data(value.utf8)
        guard let code = qr.outputImage else { throw Failure("Could not encode the pairing code.") }
        let scaled = code.transformed(by: CGAffineTransform(scaleX: 6, y: 6))
        let rep = NSCIImageRep(ciImage: scaled)
        let picture = NSImage(size: rep.size)
        picture.addRepresentation(rep)
        let reveal = ActionButton("Reveal for 30 seconds") {
            field.stringValue = value
            image.image = picture
            DispatchQueue.main.asyncAfter(deadline: .now()+30) { field.stringValue = ""; image.image = nil }
        }
        let panel = column([reveal, image, field])
        panel.setFrameSize(NSSize(width: 460, height: 472))
        let instructions = "Keep this private. Anyone with this code can access history. Never use your own recovery code to pair another device."
        let id = label(try info.required("deviceId"), 13, .labelColor, .medium)
        id.isSelectable = true
        panel.insertArrangedSubview(id, at: 0)
        confirm("Private configuration", instructions, accessory: panel)
        image.image = nil
        field.stringValue = ""
    }
}
