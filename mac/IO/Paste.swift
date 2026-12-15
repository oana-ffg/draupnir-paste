import AppKit
import ApplicationServices
import Carbon

/// The window a paste goes to: the focused window of the frontmost app.
struct PasteTarget: Equatable {
    struct Window: Equatable {
        let id: CGWindowID
        let bounds: CGRect
        let layer: Int
    }

    let pid: pid_t
    let bundle: String
    let window: CGWindowID
    /// Known to fill a display: Accessibility reports native full screen, or
    /// the window covers a display exactly. Unknown counts as not full screen.
    let fullscreen: Bool
    var name: String { "\(bundle)#\(window)" }

    static func current() -> Self? {
        guard let app = NSWorkspace.shared.frontmostApplication, let bundle = app.bundleIdentifier,
              app.processIdentifier != getpid() else { return nil }
        let pid = app.processIdentifier
        let focused = FocusedWindow(pid)
        guard let window = choose(focused: focused?.frame, among: windows(of: pid)) else { return nil }
        let fullscreen = focused?.fullscreen == true || displays().contains(window.bounds)
        return Self(pid: pid, bundle: bundle, window: window.id, fullscreen: fullscreen)
    }

    /// The Accessibility focused window, matched to the window list by its
    /// frame, so panels, popovers and menu-bar apps work. Without
    /// Accessibility, the app's frontmost normal window. The window list is
    /// front to back.
    static func choose(focused: CGRect?, among windows: [Window]) -> Window? {
        guard let focused else { return windows.first { $0.layer == 0 } }
        func near(_ a: CGFloat, _ b: CGFloat) -> Bool { abs(a - b) <= 1 }
        return windows.first {
            near($0.bounds.minX, focused.minX) && near($0.bounds.minY, focused.minY)
                && near($0.bounds.width, focused.width) && near($0.bounds.height, focused.height)
        }
    }

    private static func windows(of pid: pid_t) -> [Window] {
        let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID)
            as? [[String: Any]] ?? []
        return list.compactMap { info in
            guard info[kCGWindowOwnerPID as String] as? pid_t == pid,
                  (info[kCGWindowAlpha as String] as? Double ?? 0) > 0,
                  let id = info[kCGWindowNumber as String] as? CGWindowID,
                  let raw = info[kCGWindowBounds as String] as? NSDictionary,
                  let bounds = CGRect(dictionaryRepresentation: raw) else { return nil }
            return Window(id: id, bounds: bounds, layer: info[kCGWindowLayer as String] as? Int ?? 0)
        }
    }

    private static func displays() -> [CGRect] {
        var ids = [CGDirectDisplayID](repeating: 0, count: 16)
        var count: UInt32 = 0
        guard CGGetActiveDisplayList(UInt32(ids.count), &ids, &count) == .success else { return [] }
        return ids.prefix(Int(count)).map(CGDisplayBounds)
    }
}

/// The focused window of an app, read through Accessibility.
private struct FocusedWindow {
    let frame: CGRect
    let fullscreen: Bool

    init?(_ pid: pid_t) {
        guard AXIsProcessTrusted() else { return nil }
        let app = AXUIElementCreateApplication(pid)
        // A hung app must not stall the paste queue for the default six seconds.
        AXUIElementSetMessagingTimeout(app, 0.3)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, kAXFocusedWindowAttribute as CFString, &value) == .success,
              let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        let window = value as! AXUIElement // Checked by type ID above.
        func attribute(_ name: String) -> CFTypeRef? {
            var result: CFTypeRef?
            return AXUIElementCopyAttributeValue(window, name as CFString, &result) == .success ? result : nil
        }
        var origin = CGPoint.zero, size = CGSize.zero
        guard let position = attribute(kAXPositionAttribute), CFGetTypeID(position) == AXValueGetTypeID(),
              AXValueGetValue(position as! AXValue, .cgPoint, &origin),
              let extent = attribute(kAXSizeAttribute), CFGetTypeID(extent) == AXValueGetTypeID(),
              AXValueGetValue(extent as! AXValue, .cgSize, &size) else { return nil }
        frame = CGRect(origin: origin, size: size)
        fullscreen = attribute("AXFullScreen") as? Bool == true
    }
}

/// Keys by the characters they type in the current keyboard layout, so ⌘V
/// and the drawer shortcut work on Dvorak, AZERTY and "⌘ QWERTY" layouts alike.
enum KeyLayout {
    /// The key that types "v" with Command held. Call on the main thread:
    /// Text Input Sources require it.
    static func pasteKey() -> CGKeyCode { code(typing: "v", fallback: kVK_ANSI_V) }

    /// The key that types `character` with Command held: in the current
    /// layout, then the ASCII-capable one, then the ANSI position `fallback`.
    static func code(typing character: String, fallback: Int) -> CGKeyCode {
        dispatchPrecondition(condition: .onQueue(.main))
        for copy in [TISCopyCurrentKeyboardLayoutInputSource, TISCopyCurrentASCIICapableKeyboardLayoutInputSource] {
            if let source = copy()?.takeRetainedValue(), let code = keyCode(typing: character, in: source) { return code }
        }
        return CGKeyCode(fallback) // No layout data at all.
    }

    static func keyCode(typing character: String, in source: TISInputSource) -> CGKeyCode? {
        (0..<128).first { self.character(of: CGKeyCode($0), in: source, command: true) == character }.map { CGKeyCode($0) }
    }

    /// What `key` types in the current layout without modifiers, for showing a shortcut.
    static func character(of key: CGKeyCode) -> String? {
        dispatchPrecondition(condition: .onQueue(.main))
        guard let source = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue() else { return nil }
        return character(of: key, in: source, command: false)
    }

    static func character(of key: CGKeyCode, in source: TISInputSource, command: Bool) -> String? {
        guard let raw = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData) else { return nil }
        let data = Unmanaged<CFData>.fromOpaque(raw).takeUnretainedValue() as Data
        return data.withUnsafeBytes { bytes -> String? in
            guard let layout = bytes.baseAddress?.assumingMemoryBound(to: UCKeyboardLayout.self) else { return nil }
            var state: UInt32 = 0
            var length = 0
            var characters = [UniChar](repeating: 0, count: 4)
            let modifiers = command ? UInt32((cmdKey >> 8) & 0xFF) : 0
            let status = UCKeyTranslate(layout, key, UInt16(kUCKeyActionDown), modifiers, UInt32(LMGetKbdType()),
                                        OptionBits(kUCKeyTranslateNoDeadKeysMask), &state, characters.count, &length, &characters)
            guard status == noErr, length > 0 else { return nil }
            return String(utf16CodeUnits: characters, count: length)
        }
    }
}

/// What a paste or copy puts on the clipboard, built from a core item
/// (`kind`, `text`, `data`). Images come in the formats ordinary apps read.
struct PasteContent {
    struct Flavor {
        let type: NSPasteboard.PasteboardType
        /// Conversions run only when a reader asks for them.
        let data: () -> Data?
    }

    let flavors: [Flavor]

    init(_ item: [String: Any]) throws {
        let invalid = Paste.Abort(.invalid, "This item cannot be pasted.")
        let kind = item["kind"] as? String ?? "text"
        var flavors: [Flavor] = []
        func eager(_ type: NSPasteboard.PasteboardType, _ data: Data) -> Flavor { Flavor(type: type) { data } }
        if let encoded = item["data"] as? String, !encoded.isEmpty {
            guard let data = Data(base64Encoded: encoded), !data.isEmpty else { throw invalid }
            func converted(_ type: NSPasteboard.PasteboardType) -> Flavor {
                Flavor(type: type) { try? Images.convert(data, to: type.rawValue) }
            }
            switch kind {
            case "png": flavors = [eager(.png, data), converted(.tiff)]
            case "webp": flavors = [eager(.webp, data), converted(.png), converted(.tiff)]
            case "jpeg": flavors = [eager(.jpeg, data), converted(.tiff)]
            case "html": flavors = [eager(.html, data)]
            case "rtf": flavors = [eager(.rtf, data)]
            default: throw invalid
            }
        }
        if let text = item["text"] as? String, !text.isEmpty {
            if kind == "url" { flavors.append(eager(.URL, Data(text.utf8))) }
            flavors.append(eager(.string, Data(text.utf8)))
        }
        guard !flavors.isEmpty else { throw invalid }
        self.flavors = flavors
    }
}

enum Paste {
    /// A paste that was not sent. The code tells agents why (docs/bridge.md).
    struct Abort: LocalizedError, Equatable {
        enum Code: String {
            case invalid, expired, error
            case unrestorable, permissionRequired = "permission_required"
            case targetMismatch = "target_mismatch", clipboardChanged = "clipboard_changed"
            /// The agent hung up; there is nobody to answer.
            case disconnected
        }
        let code: Code
        let message: String
        var errorDescription: String? { message }
        init(_ code: Code, _ message: String) {
            self.code = code
            self.message = message
        }
    }

    struct Outcome: Equatable {
        enum Status: String {
            case restored, superseded
            case restoreFailed = "restore_failed"
            /// A human paste confirmed over an unrestorable clipboard: the clip stays.
            case kept
            /// Concealed content over an unrestorable clipboard: cleared after delivery.
            case cleared
        }
        let status: Status
        /// Whether the target asked for the content; nil when it stayed as a plain copy.
        let delivered: Bool?
    }

    /// A new clipboard item carrying Draupnir's transaction marker and `markers`.
    private static func item(markers: [NSPasteboard.PasteboardType]) -> NSPasteboardItem? {
        let item = NSPasteboardItem()
        guard item.setString(UUID().uuidString, forType: .transaction),
              markers.allSatisfy({ item.setData(Data(), forType: $0) }) else { return nil }
        return item
    }

    /// An explicit copy by the user. A real copy: only the transaction marker,
    /// so Draupnir does not capture it again, plus the password-manager marker
    /// for concealed content. Returns the clipboard's change count.
    static func copy(_ content: PasteContent, concealed: Bool, to board: NSPasteboard) throws -> Int {
        guard let item = item(markers: concealed ? [.concealed] : []),
              content.flavors.allSatisfy({ flavor in flavor.data().map { item.setData($0, forType: flavor.type) } ?? true })
        else { throw Abort(.invalid, "This item cannot be copied.") }
        let count = board.prepareForNewContents(with: [.currentHostOnly])
        guard board.writeObjects([item]), board.changeCount == count else {
            throw Abort(.clipboardChanged, "The clipboard changed during the copy.")
        }
        return count
    }

    /// Clear concealed content that is still the clipboard's current contents.
    /// Returns the new change count when it cleared.
    static func clear(_ board: NSPasteboard, ifStill count: Int) -> Int? {
        guard board.changeCount == count else { return nil }
        return board.clearContents()
    }

    /// Put content on the clipboard, send the paste, and put the previous
    /// clipboard back once the target has read it. Call on the pasteboard queue.
    ///
    /// - `prepared`: a snapshot taken earlier (the drawer's preflight); retaken
    ///   if the clipboard changed since.
    /// - `allowUnrestorable`: paste even when the previous clipboard cannot be
    ///   put back (a human confirmed it). Ordinary content then stays on the
    ///   clipboard as a plain copy; concealed content is cleared after delivery.
    /// - `concealed`: secret content, marked concealed and never left behind.
    /// - `restored`: receives every change count Draupnir itself produced, so
    ///   the clipboard watcher does not capture them.
    static func transaction(_ board: NSPasteboard, content: PasteContent, concealed: Bool,
                            prepared: ClipboardSnapshot? = nil, allowUnrestorable: Bool,
                            deadline: DispatchTime, timing: PasteDelivery.Timing = .init(),
                            connected: () -> Bool, verify: () -> Bool, send: () -> Void,
                            restored: (Int) -> Void) throws -> Outcome {
        let snapshot = prepared.flatMap { $0.changeCount == board.changeCount ? $0 : nil } ?? ClipboardSnapshot.take(board)
        if let reason = snapshot.unrestorable, !allowUnrestorable {
            throw reason == .noAccess
                ? Abort(.permissionRequired, "Draupnir may not read the clipboard, so it cannot put it back. "
                        + "Allow Paste from Other Apps for Draupnir in System Settings.")
                : Abort(.unrestorable, "The clipboard holds \(reason.explanation), which cannot be put back. Nothing was pasted.")
        }
        // The target check can take a moment, so the cheap checks follow it.
        func ready() throws {
            guard verify() else { throw Abort(.targetMismatch, "The target window is no longer in front. Nothing was pasted.") }
            guard connected() else { throw Abort(.disconnected, "The agent disconnected.") }
            guard DispatchTime.now() < deadline else { throw Abort(.expired, "The paste request expired.") }
        }
        try ready()
        guard board.changeCount == snapshot.changeCount else {
            throw Abort(.clipboardChanged, "The clipboard changed while the paste was prepared. Nothing was pasted.")
        }
        if case .failure = snapshot.contents, !concealed {
            // Confirmed over an unrestorable clipboard: leave the clip as a plain copy.
            let own = try copy(content, concealed: false, to: board)
            restored(own)
            send()
            return Outcome(status: .kept, delivered: nil)
        }

        let delivery = PasteDelivery(content)
        var markers: [NSPasteboard.PasteboardType] = [.transient, .injected]
        if concealed { markers.append(.concealed) }
        let own = board.prepareForNewContents(with: [.currentHostOnly])
        restored(own)
        /// Undo the write unless another copy has replaced it.
        func undo() {
            if board.changeCount == own { putBack(snapshot, on: board, concealed: concealed, restored: restored) }
        }
        guard let item = item(markers: markers), item.setDataProvider(delivery, forTypes: delivery.types),
              board.writeObjects([item]), board.changeCount == own else {
            undo()
            throw Abort(.error, "Could not write to the clipboard. Nothing was pasted.")
        }
        do { try ready() } catch {
            undo()
            throw error
        }
        delivery.arm()
        send()
        let delivered = delivery.waitForDelivery(timing)
        guard board.changeCount == own else { return Outcome(status: .superseded, delivered: delivered) }
        return Outcome(status: putBack(snapshot, on: board, concealed: concealed, restored: restored), delivered: delivered)
    }

    /// Restore the snapshot, retrying the write once. Concealed content that
    /// cannot be replaced by the previous clipboard is cleared instead.
    @discardableResult
    private static func putBack(_ snapshot: ClipboardSnapshot, on board: NSPasteboard, concealed: Bool,
                                restored: (Int) -> Void) -> Outcome.Status {
        defer { restored(board.changeCount) }
        guard case .success(let items) = snapshot.contents else {
            board.clearContents()
            return .cleared
        }
        if ClipboardSnapshot.write(items, to: board) != nil || ClipboardSnapshot.write(items, to: board) != nil {
            return .restored
        }
        if concealed { board.clearContents() }
        return .restoreFailed
    }
}
