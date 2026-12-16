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

/// Secondary text that wraps.
func note(_ text: String = "") -> NSTextField {
    let field = NSTextField(wrappingLabelWithString: text)
    field.font = .systemFont(ofSize: 12)
    field.textColor = .secondaryLabelColor
    return field
}

func column(_ views: [NSView], spacing: CGFloat = 12) -> NSStackView {
    let stack = NSStackView(views: views)
    stack.orientation = .vertical
    stack.alignment = .leading
    stack.spacing = spacing
    return stack
}

/// A column that scrolls once it is taller than `maxHeight`, so a long
/// list never stretches the window around it.
final class ScrollingColumn: NSScrollView {
    private let stack: NSStackView
    private let maxHeight: CGFloat
    private lazy var height = heightAnchor.constraint(equalToConstant: 0)

    init(width: CGFloat, maxHeight: CGFloat, spacing: CGFloat = 6) {
        stack = column([], spacing: spacing)
        self.maxHeight = maxHeight
        super.init(frame: .zero)
        hasVerticalScroller = true
        autohidesScrollers = true
        drawsBackground = false
        documentView = stack
        stack.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([widthAnchor.constraint(equalToConstant: width), height,
                                     stack.leadingAnchor.constraint(equalTo: contentView.leadingAnchor),
                                     stack.trailingAnchor.constraint(equalTo: contentView.trailingAnchor),
                                     stack.topAnchor.constraint(equalTo: contentView.topAnchor)])
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }

    /// Replace the rows and fit the height to them, up to `maxHeight`.
    func set(_ views: [NSView]) {
        stack.arrangedSubviews.forEach { $0.removeFromSuperview() }
        views.forEach(stack.addArrangedSubview)
        stack.layoutSubtreeIfNeeded()
        height.constant = min(stack.fittingSize.height, maxHeight)
    }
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
             accessory: NSView? = nil, focus: NSView? = nil) -> Bool {
    let alert = NSAlert()
    alert.messageText = title
    alert.informativeText = body
    alert.accessoryView = accessory
    alert.window.sharingType = .none
    alert.addButton(withTitle: action ?? "OK")
    if action != nil { alert.addButton(withTitle: cancel).keyEquivalent = "\u{1b}" }
    if let field = focus ?? accessory as? NSTextField { alert.window.initialFirstResponder = field }
    return alert.runModal() == .alertFirstButtonReturn
}

/// Ask for the login password or Touch ID. `cancelled` runs when the user
/// does not authenticate, after any failure was shown.
func authenticate(_ reason: String, cancelled: @escaping () -> Void = {}, completion: @escaping (LAContext) -> Void) {
    let context = LAContext()
    evaluate(context, reason) { $0 ? completion(context) : cancelled() }
}

/// Authenticate `context` for `reason`; `done` runs on the main thread. A
/// failure other than a cancellation (including the app's own) is shown first.
func evaluate(_ context: LAContext, _ reason: String, done: @escaping (Bool) -> Void) {
    context.localizedReason = reason
    context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason) { success, error in
        DispatchQueue.main.async {
            if !success, ![LAError.userCancel, .systemCancel, .appCancel].contains((error as? LAError)?.code ?? .authenticationFailed) {
                confirm("Authentication failed", error?.localizedDescription ?? "Access denied.")
            }
            done(success)
        }
    }
}

final class Card: NSView {
    /// History clips, vault entries (never shown) or archived items (no previews).
    enum Style { case history, vault, archive }
    static let imageKinds: Set<String> = ["png", "webp", "jpeg"]
    /// The preview's longest side: the content area's width at 2× scale.
    static let previewSide = 392
    let clip: JSON
    /// The number shown for ⌘1–⌘9, if any.
    let number: Int?
    /// A private clip, shown masked until revealed.
    let masked: Bool
    /// Builds the context menu each time it opens, so it shows the current state.
    var actions: (() -> NSMenu)?
    var selected = false {
        didSet { layer?.borderColor = (selected ? NSColor.gold : NSColor.clear).cgColor }
    }
    /// Whether a masked clip shows its content.
    var revealed = false { didSet { update() } }
    private let activate: () -> Void
    private let thumbnails: Thumbnails
    private let source: String, detail: String, mask: String, metadata: String
    private let text = label("", 14, .ice)
    private let preview: NSImageView?
    private var requested = false

    init(_ clip: JSON, number: Int?, style: Style, thumbnails: Thumbnails, activate: @escaping () -> Void) {
        let locked = style == .vault
        self.clip = clip
        self.number = number
        self.thumbnails = thumbnails
        self.activate = activate
        let kind = clip.string("kind")
        masked = !locked && clip["private"] as? Bool == true
        source = [clip.string("source"), clip.string("op"), clip.string("name")].first { !$0.isEmpty } ?? "Draupnir"
        mask = Card.mask(kind: kind, text: clip.string("text"))
        var detail = clip.string("text")
        if locked { detail = kind == "password" ? "Generated password" : "Protected \(kind)" }
        else if detail.isEmpty { detail = clip.string("purpose") }
        self.detail = detail
        metadata = [clip.string("label"), clip.string("agent"), clip.string("purpose") == detail ? "" : clip.string("purpose")]
            .filter { !$0.isEmpty }.joined(separator: " • ")
        if style == .history && Card.imageKinds.contains(kind) {
            let image = NSImageView()
            image.imageScaling = .scaleProportionallyDown
            image.image = NSImage(systemSymbolName: "photo", accessibilityDescription: "Image")
            preview = image
        } else { preview = nil }
        super.init(frame: .zero)
        wantsLayer = true
        layer?.backgroundColor = NSColor.tile.cgColor
        layer?.cornerRadius = 12
        layer?.borderWidth = 2
        let date = Date(timeIntervalSince1970: clip["created"] as? Double ?? 0)
        let age = RelativeDateTimeFormatter()
        age.unitsStyle = .abbreviated
        let header = row([label(source, 12, .ice, .semibold), NSView(),
                          label(age.localizedString(for: date, relativeTo: Date()), 11, .muted)])
        text.maximumNumberOfLines = 4
        text.cell?.wraps = true
        text.lineBreakMode = .byWordWrapping
        let device = clip.string("device")
        let hue = device.utf8.reduce(0) { ($0 * 31 + Int($1)) % 360 }
        let dot = NSColor(calibratedHue: CGFloat(hue) / 360, saturation: 0.55, brightness: 1, alpha: 1)
        let footer = row([label(device.isEmpty ? "" : "●", 10, dot),
                          label(device.isEmpty ? kind.capitalized : device, 11, .muted), NSView(),
                          label(number.map { "⌘\($0)" } ?? "", 12, .gold)], spacing: 5)
        let info = label((clip["pinned"] as? Bool == true ? "⚑ " : "") + metadata, 11, .gold)
        // The stack leaves out whichever of the text and the preview is hidden.
        let content = [text] + [preview].compactMap { $0 }
        let stack = column([header] + content + [info, footer], spacing: 5)
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)
        NSLayoutConstraint.activate([
            widthAnchor.constraint(equalToConstant: 222), heightAnchor.constraint(equalToConstant: 158),
            stack.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 13),
            stack.topAnchor.constraint(equalTo: topAnchor, constant: 12),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -12)
        ] + content.map { $0.heightAnchor.constraint(equalToConstant: 69) }
          + stack.arrangedSubviews.map { $0.widthAnchor.constraint(equalToConstant: 196) })
        setAccessibilityElement(true)
        setAccessibilityRole(.button)
        update()
    }

    /// What a private clip shows instead of its content. Previews stop at 512
    /// characters, so a longer clip is described as such.
    static func mask(kind: String, text: String) -> String {
        if imageKinds.contains(kind) { return "•••••• · Image · Possible secret" }
        let count = text.count < 512 ? "\(text.count)" : "512+"
        return "•••••• · \(count) characters · Possible secret"
    }

    required init?(coder: NSCoder) { fatalError() }
    override func hitTest(_ point: NSPoint) -> NSView? { super.hitTest(point) == nil ? nil : self }
    override func mouseDown(with event: NSEvent) { activate() }
    override func menu(for event: NSEvent) -> NSMenu? { actions?() }
    override func accessibilityPerformPress() -> Bool { activate(); return true }

    private func update() {
        let hidden = masked && !revealed
        let picture = preview != nil && !hidden
        if hidden {
            preview?.image = nil
            requested = false
        }
        preview?.isHidden = !picture
        text.isHidden = picture
        text.stringValue = hidden ? mask : detail
        setAccessibilityLabel("\(source) • \(hidden ? mask : detail) • \(metadata)")
        loadPreview()
    }

    /// Load the preview the first time it is on screen. It stays while the
    /// card lives, so scrolling back never fetches it again.
    func loadPreview() {
        guard let preview, !preview.isHidden, !requested, !visibleRect.isEmpty else { return }
        requested = true
        thumbnails.preview(of: clip, revealing: revealed) { [weak self, weak preview] result in
            guard let self, let preview, !preview.isHidden else { return }
            do {
                preview.image = NSImage(cgImage: try Images.preview(result.get(), side: Card.previewSide), size: .zero)
            } catch {
                preview.image = NSImage(systemSymbolName: "exclamationmark.triangle", accessibilityDescription: "Preview unavailable")
                self.toolTip = error.localizedDescription
            }
        }
    }
}
