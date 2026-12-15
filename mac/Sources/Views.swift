import AppKit
import LocalAuthentication

extension NSColor {
    convenience init(rgb: Int) {
        self.init(srgbRed: CGFloat(rgb >> 16) / 255, green: CGFloat((rgb >> 8) & 255) / 255,
                  blue: CGFloat(rgb & 255) / 255, alpha: 1)
    }
    static let gold = NSColor(rgb: 0xFFCE73)
    static let ice = NSColor(rgb: 0xF2F5FF)
    static let muted = NSColor(rgb: 0xA9B6CE)
    static let midnight = NSColor(rgb: 0x101726)
    static let tile = NSColor(rgb: 0x202D43)
}

func label(_ text: String, _ size: CGFloat = 13, _ color: NSColor = .labelColor,
           _ weight: NSFont.Weight = .regular) -> NSTextField {
    let field = NSTextField(labelWithString: text)
    field.font = .systemFont(ofSize: size, weight: weight)
    field.textColor = color
    field.lineBreakMode = .byTruncatingTail
    field.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
    return field
}

func row(_ views: [NSView], spacing: CGFloat = 10) -> NSStackView {
    let stack = NSStackView(views: views)
    stack.spacing = spacing
    stack.alignment = .centerY
    return stack
}

func column(_ views: [NSView], spacing: CGFloat = 12) -> NSStackView {
    let stack = NSStackView(views: views)
    stack.orientation = .vertical
    stack.alignment = .leading
    stack.spacing = spacing
    return stack
}

final class ActionButton: NSButton {
    private let performAction: () -> Void
    init(_ title: String, symbol: String? = nil, action: @escaping () -> Void) {
        self.performAction = action
        super.init(frame: .zero)
        self.title = title
        bezelStyle = .rounded
        if let symbol { image = NSImage(systemSymbolName: symbol, accessibilityDescription: title); imagePosition = .imageLeading }
        target = self
        self.action = #selector(run)
    }
    required init?(coder: NSCoder) { fatalError() }
    @objc private func run() { performAction() }
}

final class ActionItem: NSMenuItem {
    private let performAction: () -> Void
    init(_ title: String, key: String = "", action: @escaping () -> Void) {
        performAction = action
        super.init(title: title, action: #selector(run), keyEquivalent: key)
        target = self
    }
    required init(coder: NSCoder) { fatalError() }
    @objc private func run() { performAction() }
}

@discardableResult
func confirm(_ title: String, _ body: String, action: String? = nil, cancel: String = "Cancel",
             accessory: NSView? = nil) -> Bool {
    let alert = NSAlert()
    alert.messageText = title
    alert.informativeText = body
    alert.accessoryView = accessory
    alert.window.sharingType = .none
    alert.addButton(withTitle: action ?? "OK")
    if action != nil { alert.addButton(withTitle: cancel).keyEquivalent = "\u{1b}" }
    if let field = accessory as? NSTextField { alert.window.initialFirstResponder = field }
    return alert.runModal() == .alertFirstButtonReturn
}

func authenticate(_ reason: String, completion: @escaping (LAContext) -> Void) {
    let context = LAContext()
    context.localizedReason = reason
    context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason) { success, error in
        DispatchQueue.main.async {
            if success { completion(context) }
            else if ![LAError.userCancel, .systemCancel, .appCancel].contains((error as? LAError)?.code ?? .authenticationFailed) {
                confirm("Authentication failed", error?.localizedDescription ?? "Access denied.")
            }
        }
    }
}

final class Card: NSView {
    var selected = false {
        didSet { layer?.borderColor = (selected ? NSColor.gold : NSColor.clear).cgColor }
    }
    let activate: () -> Void
    private var preview: NSImageView?
    private var loading = false
    private let id: String

    init(_ clip: JSON, index: Int, locked: Bool, activate: @escaping () -> Void) {
        self.activate = activate
        id = clip.string("id")
        super.init(frame: .zero)
        wantsLayer = true
        layer?.backgroundColor = NSColor.tile.cgColor
        layer?.cornerRadius = 12
        layer?.borderWidth = 2
        let date = Date(timeIntervalSince1970: clip["created"] as? Double ?? 0)
        let age = RelativeDateTimeFormatter()
        age.unitsStyle = .abbreviated
        let source = [clip.string("source"), clip.string("op"), clip.string("name")].first { !$0.isEmpty } ?? "Draupnir"
        let header = row([label(source, 12, .ice, .semibold), NSView(),
                          label(age.localizedString(for: date, relativeTo: Date()), 11, .muted)])
        let kind = clip.string("kind")
        let masked = clip["private"] as? Bool == true
        var detail = clip.string("text")
        if locked { detail = kind == "password" ? "Generated password" : "Protected \(kind)" }
        else if masked { detail = Card.mask(kind: kind, text: detail) }
        else if detail.isEmpty { detail = clip.string("purpose") }
        let content: NSView
        if !locked && !masked && ["png", "webp", "jpeg"].contains(kind) {
            let image = NSImageView()
            image.imageScaling = .scaleProportionallyDown
            image.image = NSImage(systemSymbolName: "photo", accessibilityDescription: "Image")
            preview = image
            content = image
        } else {
            let text = label(detail, 14, .ice)
            text.maximumNumberOfLines = 4
            text.cell?.wraps = true
            text.lineBreakMode = .byWordWrapping
            content = text
        }
        let metadata = [clip.string("label"), clip.string("agent"), clip.string("purpose") == detail ? "" : clip.string("purpose")]
            .filter { !$0.isEmpty }.joined(separator: " • ")
        let device = clip.string("device")
        let hue = device.utf8.reduce(0) { ($0 * 31 + Int($1)) % 360 }
        let dot = NSColor(calibratedHue: CGFloat(hue) / 360, saturation: 0.55, brightness: 1, alpha: 1)
        let footer = row([label(device.isEmpty ? "" : "●", 10, dot),
                          label(device.isEmpty ? kind.capitalized : device, 11, .muted), NSView(),
                          label(!id.isEmpty && index < 9 ? "⌘\(index + 1)" : "", 12, .gold)], spacing: 5)
        let info = label((clip["pinned"] as? Bool == true ? "⚑ " : "") + metadata, 11, .gold)
        let stack = column([header, content, info, footer], spacing: 5)
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)
        NSLayoutConstraint.activate([
            widthAnchor.constraint(equalToConstant: 222), heightAnchor.constraint(equalToConstant: 158),
            stack.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 13),
            stack.topAnchor.constraint(equalTo: topAnchor, constant: 12),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -12),
            content.heightAnchor.constraint(equalToConstant: 69)
        ] + stack.arrangedSubviews.map { $0.widthAnchor.constraint(equalToConstant: 196) })
        setAccessibilityElement(true)
        setAccessibilityRole(.button)
        setAccessibilityLabel("\(source) • \(detail) • \(metadata)")
    }

    /// What a private clip shows instead of its content. Previews stop at 512
    /// characters, so a longer clip is described as such.
    static func mask(kind: String, text: String) -> String {
        if ["png", "webp", "jpeg"].contains(kind) { return "•••••• · Image · Possible secret" }
        let count = text.count < 512 ? "\(text.count)" : "512+"
        return "•••••• · \(count) characters · Possible secret"
    }

    required init?(coder: NSCoder) { fatalError() }
    override func hitTest(_ point: NSPoint) -> NSView? { super.hitTest(point) == nil ? nil : self }
    override func mouseDown(with event: NSEvent) { activate() }
    override func accessibilityPerformPress() -> Bool { activate(); return true }

    func updateImage() {
        guard let preview, !loading else { return }
        guard !visibleRect.isEmpty else { preview.image = nil; return }
        guard preview.image == nil || preview.image?.isTemplate == true else { return }
        loading = true
        Core.background({ [weak self, id] () -> CGImage? in
            guard self != nil else { return nil }
            let item = try Core.call(["op": "get", "id": id]).item()
            guard let data = Data(base64Encoded: item.string("data")),
                  let source = CGImageSourceCreateWithData(data as CFData, nil),
                  let image = CGImageSourceCreateThumbnailAtIndex(source, 0,
                    [kCGImageSourceCreateThumbnailFromImageAlways: true,
                     kCGImageSourceCreateThumbnailWithTransform: true,
                     kCGImageSourceThumbnailMaxPixelSize: 384] as CFDictionary)
            else { throw Failure("Preview unavailable") }
            return image
        }) { [weak self] result in
            guard let self else { return }
            self.loading = false
            guard !self.visibleRect.isEmpty else { preview.image = nil; return }
            switch result {
            case .success(let image):
                if let image { preview.image = NSImage(cgImage: image, size: .zero) }
            case .failure(let error):
                preview.image = NSImage(systemSymbolName: "exclamationmark.triangle", accessibilityDescription: "Unavailable")
                self.toolTip = error.localizedDescription
            }
        }
    }
}
