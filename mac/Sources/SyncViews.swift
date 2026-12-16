import AppKit
import CoreImage.CIFilterBuiltins

/// A pairing code, shown once: a QR code (never as selectable text), the
/// time left, and a button that copies it concealed and clears it after a
/// minute. The dialog is excluded from screen capture like every alert.
final class PairingPanel {
    typealias Copy = (String, @escaping (Result<Void, Error>) -> Void) -> Void
    private let code: String
    private let expires: Date
    /// False once the code must leave the screen (the screen locked).
    private let showing: () -> Bool
    private let copy: Copy
    private weak var picture: NSImageView?

    func withdraw() {
        picture?.image = nil
        guard let window = picture?.window else { return }
        window.orderOut(nil)
        if NSApp.modalWindow === window { NSApp.abortModal() }
    }

    init(code: String, expires: Date, showing: @escaping () -> Bool, copy: @escaping Copy) {
        self.code = code
        self.expires = expires
        self.showing = showing
        self.copy = copy
    }

    /// The code as a QR image with whole-pixel modules.
    static func qr(_ text: String) throws -> NSImage {
        let filter = CIFilter.qrCodeGenerator()
        filter.message = Data(text.utf8)
        filter.correctionLevel = "M"
        guard let code = filter.outputImage else { throw Failure("Could not draw the pairing code.") }
        let scale = max(1, (280 / code.extent.width).rounded(.down))
        let rep = NSCIImageRep(ciImage: code.transformed(by: CGAffineTransform(scaleX: scale, y: scale)))
        let image = NSImage(size: rep.size)
        image.addRepresentation(rep)
        return image
    }

    func present() {
        let picture: NSImage
        do { picture = try Self.qr(code) } catch {
            confirm("Pairing code", error.localizedDescription)
            return
        }
        let image = NSImageView(image: picture)
        self.picture = image
        image.imageScaling = .scaleNone
        image.widthAnchor.constraint(equalToConstant: 300).isActive = true
        image.heightAnchor.constraint(equalToConstant: 300).isActive = true
        let remaining = label("", 13, .labelColor, .medium)
        let note = label("", 12, .secondaryLabelColor)
        let copyAction = ActionButton("Copy Pairing Code") { [code, copy, showing, expires] in
            guard showing(), expires > Date() else { return }
            copy(code) { result in
                switch result {
                case .success: note.stringValue = "Copied, concealed. Clears within a minute or at expiry."
                case .failure(let error): note.stringValue = error.localizedDescription
                }
            }
        }
        let panel = column([image, remaining, copyAction, note], spacing: 8)
        panel.setFrameSize(NSSize(width: 320, height: 390))
        let showing = showing
        func tick() -> Bool {
            guard showing() else {
                self.withdraw()
                return false
            }
            let left = expires.timeIntervalSinceNow
            guard left > 0 else {
                image.image = nil
                copyAction.isEnabled = false
                remaining.stringValue = "This code has expired. Make a new one."
                return false
            }
            remaining.stringValue = "Expires in \(Pairing.countdown(left))"
            return true
        }
        guard tick() else { return }
        let timer = Timer(timeInterval: 1, repeats: true) { timer in if !tick() { timer.invalidate() } }
        // The dialog's modal run loop only fires timers in the common modes.
        RunLoop.main.add(timer, forMode: .common)
        confirm("Pair another device", "Scan this code with Draupnir on iPhone (Settings › Scan pairing code). For another "
                + "computer, copy it and send it there over a private channel you trust: the copy stays on this Mac. It works "
                + "once, until the time runs out. Anyone who has it can join your history.", accessory: panel)
        timer.invalidate()
        image.image = nil
    }
}

/// Settings › Sync: what sync does, its state, the actions that state
/// allows and the devices paired with this history.
final class SyncSection {
    private unowned let cloud: Cloud
    private let status = label("", 12, .secondaryLabelColor)
    private let actions = row([])
    private let devicesTitle = label("Devices", 13, .labelColor, .semibold)
    private let devices = ScrollingColumn(width: 560, maxHeight: 180)
    /// A request belongs to one presentation and sync state only.
    private var presented = false
    private var listedFor: Cloud.State?
    private var request = 0
    let view: NSStackView
    /// Called after the section's height may have changed.
    var resized: () -> Void = {}

    init(_ cloud: Cloud) {
        self.cloud = cloud
        let explanation = NSTextField(wrappingLabelWithString: Cloud.explanation)
        for field in [explanation, status] {
            field.preferredMaxLayoutWidth = 540
            field.widthAnchor.constraint(equalToConstant: 540).isActive = true
        }
        status.lineBreakMode = .byWordWrapping
        status.maximumNumberOfLines = 3
        view = column([label("Sync", 16, .labelColor, .semibold), explanation, status, actions, devicesTitle, devices],
                      spacing: 8)
        refresh(devices: false)
    }

    /// Show the current state. With `devices`, also list the devices: at
    /// once while sync is on; while it is off only when the user asks, so
    /// Settings never contacts the relay on its own then.
    func refresh(devices load: Bool) {
        status.stringValue = cloud.status
        actions.arrangedSubviews.forEach { $0.removeFromSuperview() }
        let state = cloud.state
        func action(_ title: String, _ perform: @escaping (Cloud) -> Void) -> ActionButton {
            let button = ActionButton(title) { [weak cloud] in if let cloud { perform(cloud) } }
            button.isEnabled = !cloud.transitioning
            return button
        }
        var buttons: [ActionButton]
        switch state {
        case .unknown:
            buttons = [action("Try Again") { $0.tryAgain() }]
        case .unpaired:
            buttons = [action("Set Up First Device…") { $0.setUp() }, action("Join with Pairing Code…") { $0.join() }]
        case .off, .on:
            buttons = [state == .on ? action("Turn Off Sync…") { $0.turnOff() } : action("Turn On Sync…") { $0.turnOn() },
                       action("Pair Another Device…") { $0.pair() },
                       action("Forget Pairing on This Mac…") { $0.forget() }]
            if cloud.enrolling { buttons.insert(action("Show Enrollment Details…") { $0.showEnrollment() }, at: 1) }
        case .revoked:
            buttons = [action("Forget Pairing on This Mac…") { $0.forget() }]
        case .cleanup(.forget):
            buttons = [action("Finish Forgetting") { $0.forgetPairing() }]
        case .cleanup(.store):
            buttons = [action("Try Saving Again") { $0.storeAgain() }, action("Forget Pairing on This Mac…") { $0.forget() }]
        }
        buttons.forEach(actions.addArrangedSubview)
        let paired = state == .on || state == .off
        devicesTitle.isHidden = !paired
        devices.isHidden = !paired
        if load { presented = true }
        if load || listedFor != state {
            listedFor = nil
            request += 1
        }
        if !paired {
            show([])
        } else if presented && state == .on && listedFor == nil && !cloud.transitioning && !cloud.halted {
            loadDevices()
        } else if listedFor == nil {
            show([ActionButton("Show Devices") { [weak self] in self?.loadDevices() }])
        }
        resized()
    }

    /// The device list changed (this Mac joined, or a device was revoked).
    func devicesChanged() {
        guard presented, cloud.state == .on || cloud.state == .off else { return }
        loadDevices()
    }

    func close() {
        presented = false
        listedFor = nil
        request += 1
        show([])
    }

    private func loadDevices() {
        listedFor = cloud.state
        request += 1
        let current = request
        show([label("Loading devices…", 12, .secondaryLabelColor)])
        cloud.devices { [weak self] result in
            guard let self, request == current else { return }
            list(result)
        }
    }

    /// Show a device list reply.
    func list(_ result: Result<[SyncDevice], Error>) {
        switch result {
        case .success(let list):
            show(list.map(deviceRow) + [ActionButton("Refresh") { [weak self] in self?.loadDevices() }])
        case .failure(is Cloud.Superseded):
            // The pairing changed meanwhile; the redraw that followed decides what shows.
            listedFor = nil
            refresh(devices: false)
        case .failure(let error):
            let message = note("Could not list devices. \(error.localizedDescription)")
            message.widthAnchor.constraint(equalToConstant: 520).isActive = true
            show([message, ActionButton("Try Again") { [weak self] in self?.loadDevices() }])
        }
    }

    private func show(_ views: [NSView]) {
        devices.set(views)
        resized()
    }

    private func deviceRow(_ device: SyncDevice) -> NSView {
        let name = label(device.name, 13, .labelColor, device.current ? .semibold : .regular)
        name.widthAnchor.constraint(equalToConstant: 200).isActive = true
        let id = label(device.shortID, 12, .secondaryLabelColor)
        id.font = .monospacedSystemFont(ofSize: 12, weight: .regular)
        id.widthAnchor.constraint(equalToConstant: 80).isActive = true
        let seen = label(device.seen(now: .now), 12, .secondaryLabelColor)
        seen.widthAnchor.constraint(equalToConstant: 180).isActive = true
        let revoke = ActionButton("Revoke…") { [weak self] in self?.cloud.revoke(device) }
        return row([name, id, seen, revoke])
    }
}
