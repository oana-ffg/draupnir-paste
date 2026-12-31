import AppKit
import ApplicationServices
import Carbon

/// Permission to read the focused window of other apps and send them ⌘V.
/// macOS 27.3 moved it from Accessibility to System & App Protection Override,
/// where people can allow single apps, and no longer lets apps ask for it.
enum PasteAccess {
    static let refusal = Paste.Abort(.permissionRequired, "macOS does not allow Draupnir to paste into this app. "
                                     + "Use Paste Permission… in Draupnir's Settings.")

    static var explanation: String {
        if #available(macOS 27.3, *) {
            return "To paste into other apps, add Draupnir to System & App Protection Override. "
                + "Allow every app, or only the apps you paste into."
        }
        return "Lets Draupnir paste into other apps."
    }

    static func request() {
        if #available(macOS 27.3, *) {
            NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!)
        } else {
            _ = AXIsProcessTrustedWithOptions(["AXTrustedCheckOptionPrompt": true] as CFDictionary)
        }
    }
}

/// The window a paste goes to: the focused window of the frontmost app,
/// identified only from current, positive and unique evidence. The keystroke
/// itself goes to the process, so this never guarantees a particular field.
struct PasteTarget: Equatable {
    struct Window: Equatable {
        let id: CGWindowID
        let bounds: CGRect
        let layer: Int
    }

    /// Where the target is read from: the system, or a test.
    struct System {
        /// The frontmost app other than Draupnir.
        var frontmost: () -> (pid: pid_t, bundle: String)?
        /// The frame of the app's Accessibility focused window; nil without an
        /// answer. Throws when macOS does not allow Draupnir to ask this app.
        var focusedFrame: (pid_t) throws(Paste.Abort) -> CGRect?
        /// The app's on-screen windows, front to back.
        var windows: (pid_t) -> [Window]

        static let live = System(frontmost: {
            guard let app = NSWorkspace.shared.frontmostApplication, let bundle = app.bundleIdentifier,
                  app.processIdentifier != getpid() else { return nil }
            return (app.processIdentifier, bundle)
        }, focusedFrame: { pid throws(Paste.Abort) in try FocusedWindow(pid)?.frame() }, windows: PasteTarget.windows(of:))
    }

    let pid: pid_t
    let bundle: String
    let window: CGWindowID
    var name: String { "\(bundle)#\(window)" }

    /// Nil unless Accessibility names a focused window that matches exactly
    /// one listed window and the same app is still in front afterwards.
    ///
    /// `name` and `pid` limit it to an earlier target. Another app in front is
    /// then never asked, so macOS cannot refuse or prompt for the wrong app.
    static func current(_ system: System = .live, named name: String? = nil, pid: pid_t? = nil) throws(Paste.Abort) -> Self? {
        guard let app = system.frontmost(), app.pid == pid ?? app.pid, name?.hasPrefix("\(app.bundle)#") ?? true,
              let focused = try system.focusedFrame(app.pid),
              let window = choose(focused: focused, among: system.windows(app.pid)),
              let after = system.frontmost(), after.pid == app.pid else { return nil }
        let target = Self(pid: app.pid, bundle: app.bundle, window: window.id)
        return target.name == name ?? target.name ? target : nil
    }

    /// The listed window with the Accessibility focused window's frame, so
    /// panels, popovers and menu-bar apps work. Nil when none or several match.
    static func choose(focused: CGRect, among windows: [Window]) -> Window? {
        func near(_ a: CGFloat, _ b: CGFloat) -> Bool { abs(a - b) <= 1 }
        let matches = windows.filter {
            near($0.bounds.minX, focused.minX) && near($0.bounds.minY, focused.minY)
                && near($0.bounds.width, focused.width) && near($0.bounds.height, focused.height)
        }
        return matches.count == 1 ? matches[0] : nil
    }

    /// Whether the front window is known to fill a display: Accessibility
    /// reports native full screen, or the front app's frontmost normal window
    /// covers a display exactly. Unknown or not allowed counts as not full screen.
    static func frontIsFullscreen() -> Bool {
        guard let app = System.live.frontmost() else { return false }
        if (try? FocusedWindow(app.pid)?.fullscreen()) == true { return true }
        guard let front = windows(of: app.pid).first(where: { $0.layer == 0 }) else { return false }
        return displays().contains(front.bounds)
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

/// The focused window of an app, read through Accessibility. Every read throws
/// when macOS does not allow Draupnir to ask the app, which can change at any time.
struct FocusedWindow {
    typealias Read = (AXUIElement, String) -> (AXError, CFTypeRef?)

    private let element: AXUIElement
    private let read: Read

    /// A hung app must not stall the paste queue for the default six seconds.
    /// The timeout is per element, so the app and the window each get one.
    static let live: Read = { element, name in
        guard AXIsProcessTrusted() else { return (.apiDisabled, nil) }
        AXUIElementSetMessagingTimeout(element, 0.3)
        var value: CFTypeRef?
        return (AXUIElementCopyAttributeValue(element, name as CFString, &value), value)
    }

    init?(_ pid: pid_t, read: @escaping Read = live) throws(Paste.Abort) {
        guard let value = try Self.value(kAXFocusedWindowAttribute, of: AXUIElementCreateApplication(pid), read),
              CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        element = value as! AXUIElement // Checked by type ID above.
        self.read = read
    }

    /// Nil when the app does not say.
    func frame() throws(Paste.Abort) -> CGRect? {
        var origin = CGPoint.zero, size = CGSize.zero
        guard let position = try Self.value(kAXPositionAttribute, of: element, read), CFGetTypeID(position) == AXValueGetTypeID(),
              AXValueGetValue(position as! AXValue, .cgPoint, &origin),
              let extent = try Self.value(kAXSizeAttribute, of: element, read), CFGetTypeID(extent) == AXValueGetTypeID(),
              AXValueGetValue(extent as! AXValue, .cgSize, &size) else { return nil }
        return CGRect(origin: origin, size: size)
    }

    func fullscreen() throws(Paste.Abort) -> Bool {
        try Self.value("AXFullScreen", of: element, read) as? Bool == true
    }

    /// The app's own answer decides, because `AXIsProcessTrusted` is also true
    /// when macOS allows only other apps.
    private static func value(_ name: String, of element: AXUIElement, _ read: Read) throws(Paste.Abort) -> CFTypeRef? {
        let (error, value) = read(element, name)
        guard error != .apiDisabled else { throw PasteAccess.refusal }
        return error == .success ? value : nil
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
/// (`kind`, `text`, `data`). Images come in the formats ordinary apps read,
/// converted before anything is written so a failure refuses the paste up front.
struct PasteContent {
    struct Flavor {
        let type: NSPasteboard.PasteboardType
        let data: Data
    }

    let flavors: [Flavor]

    init(_ item: [String: Any]) throws {
        let invalid = Paste.Abort(.invalid, "This item cannot be pasted.")
        let kind = item["kind"] as? String ?? "text"
        var flavors: [Flavor] = []
        if let encoded = item["data"] as? String, !encoded.isEmpty {
            guard let data = Data(base64Encoded: encoded), !data.isEmpty else { throw invalid }
            func converted(_ type: NSPasteboard.PasteboardType) throws -> Flavor {
                do { return Flavor(type: type, data: try Images.convert(data, to: type.rawValue)) } catch {
                    throw Paste.Abort(.invalid, "This image cannot be pasted: \(error.localizedDescription)")
                }
            }
            switch kind {
            case "png": flavors = [Flavor(type: .png, data: data), try converted(.tiff)]
            case "webp": flavors = [Flavor(type: .webp, data: data), try converted(.png), try converted(.tiff)]
            case "jpeg": flavors = [Flavor(type: .jpeg, data: data), try converted(.tiff)]
            case "html": flavors = [Flavor(type: .html, data: data)]
            case "rtf": flavors = [Flavor(type: .rtf, data: data)]
            default: throw invalid
            }
        }
        if let text = item["text"] as? String, !text.isEmpty {
            if kind == "url" { flavors.append(Flavor(type: .URL, data: Data(text.utf8))) }
            flavors.append(Flavor(type: .string, data: Data(text.utf8)))
        }
        guard !flavors.isEmpty else { throw invalid }
        self.flavors = flavors
    }
}

enum Paste {
    /// A paste that was not sent. The code tells agents why (docs/bridge.md).
    struct Abort: LocalizedError, Equatable {
        enum Code: String {
            case invalid, expired, refused, error
            case unrestorable, permissionRequired = "permission_required"
            case targetMismatch = "target_mismatch", clipboardChanged = "clipboard_changed"
            /// The agent hung up; there is nobody to answer.
            case disconnected
        }
        let code: Code
        let message: String
        /// Nothing was pasted, but the clipboard no longer holds what it held
        /// before: undoing the write failed, or a confirmed paste had already
        /// given up the unrestorable previous content.
        var previousLost = false
        var errorDescription: String? {
            previousLost ? message + " The previous clipboard could not be put back." : message
        }
        var refusal: [String: Any] {
            var reply: [String: Any] = ["ok": false, "status": "aborted", "code": code.rawValue,
                                        "error": errorDescription ?? message]
            if previousLost { reply["clipboard"] = "restore_failed" }
            return reply
        }

        init(_ code: Code, _ message: String) {
            self.code = code
            self.message = message
        }
    }

    /// How a paste's content is protected while it is on the clipboard.
    enum Protection {
        /// A human paste of an ordinary clip.
        case ordinary
        /// Marked concealed and never left on the clipboard: every agent paste.
        case concealed
        /// Concealed, and withdrawn when another app reads it before the
        /// keystroke: Vault and Private clips, and agent text marked concealed.
        case secret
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

    /// A clipboard generation Draupnir produced during a paste. Generations
    /// made by anyone else are never reported.
    enum Change: Equatable {
        /// Draupnir's own write or clear, which is not a copy.
        case own(Int)
        /// The previous clipboard, written back verbatim as this generation.
        case restored(Int, from: Int)
    }

    private static let changedMessage = "The clipboard changed while the paste was prepared. Nothing was pasted."

    /// A new clipboard item carrying a fresh transaction ID and `markers`.
    private static func item(markers: [NSPasteboard.PasteboardType]) -> (item: NSPasteboardItem, transaction: String)? {
        let item = NSPasteboardItem(), transaction = UUID().uuidString
        guard item.setString(transaction, forType: .transaction),
              markers.allSatisfy({ item.setData(Data(), forType: $0) }) else { return nil }
        return (item, transaction)
    }

    /// A real copy of `content`: every flavour written at once, so nothing lazy outlives Draupnir.
    private static func copyItem(_ content: PasteContent, concealed: Bool) throws -> (item: NSPasteboardItem, transaction: String) {
        guard let written = item(markers: concealed ? [.concealed] : []),
              content.flavors.allSatisfy({ written.item.setData($0.data, forType: $0.type) })
        else { throw Abort(.invalid, "This item cannot be copied.") }
        return written
    }

    /// Whether the clipboard is still exactly Draupnir's write.
    private static func owns(_ board: NSPasteboard, _ generation: Int, _ transaction: String) -> Bool {
        board.changeCount == generation && board.string(forType: .transaction) == transaction && board.changeCount == generation
    }

    /// The clipboard generation an explicit copy produced, and its transaction ID.
    struct Copied {
        let generation: Int
        let transaction: String
    }

    /// An explicit copy by the user. A real copy: only the transaction marker,
    /// so Draupnir does not capture it again, plus the password-manager marker
    /// for concealed content.
    static func copy(_ content: PasteContent, concealed: Bool, to board: NSPasteboard) throws -> Copied {
        let written = try copyItem(content, concealed: concealed)
        let count = board.prepareForNewContents(with: [.currentHostOnly])
        guard board.writeObjects([written.item]), board.changeCount == count else {
            throw Abort(.clipboardChanged, "The clipboard changed during the copy.")
        }
        return Copied(generation: count, transaction: written.transaction)
    }

    /// A remote copy may temporarily hide an expired or withdrawn generation.
    /// Keep its original identity for the next poll. Never clear a reused count.
    static func withdraw(_ tracked: inout ConcealedCopy?, from board: NSPasteboard) throws -> Int? {
        guard let copy = tracked else { return nil }
        tracked?.expires = .distantPast
        guard board.changeCount == copy.generation else { return nil }
        let owned = try ClipboardSnapshot.owns(copy, on: board)
        guard board.changeCount == copy.generation else { return nil }
        guard owned else {
            tracked = nil
            return nil
        }
        guard let cleared = clear(board, ifStill: copy.generation) else { return nil }
        tracked = nil
        return cleared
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
    /// - `prepared`: a snapshot taken earlier (the drawer's preflight).
    ///   A newer generation cancels that paste.
    /// - `own`: Draupnir's current concealed copy, which is put back with its
    ///   remaining lifetime, and cleared instead once it has expired.
    /// - `allowUnrestorable`: paste even when the previous clipboard cannot be
    ///   put back (a human confirmed it). Ordinary content then stays on the
    ///   clipboard as a plain copy; concealed content is cleared after delivery.
    /// - `protection`: see `Protection`.
    /// - `verify`: the target check, which throws when macOS no longer allows
    ///   it. It may block, so ownership of the clipboard is checked after it,
    ///   immediately before `send`.
    /// - `changed`: every generation Draupnir itself produced, so the
    ///   clipboard watcher does not capture them.
    static func transaction(_ board: NSPasteboard, content: PasteContent, protection: Protection,
                            prepared: ClipboardSnapshot? = nil, own: ConcealedCopy? = nil, allowUnrestorable: Bool,
                            deadline: DispatchTime, timing: PasteDelivery.Timing = .init(),
                            track: (PasteDelivery) -> Void = { _ in },
                            connected: () -> Bool, verify: () throws(Abort) -> Bool, send: () -> Void,
                            changed: (Change) -> Void) throws -> Outcome {
        // A drawer confirmation covers one generation only. Never transfer it
        // to a new snapshot when a copy arrives during a fetch or unlock.
        if let prepared, prepared.changeCount != board.changeCount { throw Abort(.clipboardChanged, changedMessage) }
        let snapshot = prepared ?? ClipboardSnapshot.take(board, own: own)
        guard snapshot.unrestorable != .changed else { throw Abort(.clipboardChanged, changedMessage) }
        if let reason = snapshot.unrestorable, !allowUnrestorable || prepared == nil {
            throw reason == .noAccess
                ? Abort(.permissionRequired, "Draupnir may not read the clipboard, so it cannot put it back. "
                        + "Allow Paste from Other Apps for Draupnir in System Settings.")
                : Abort(.unrestorable, "The clipboard holds \(reason.explanation), which cannot be put back. Nothing was pasted.")
        }
        // The target check can take a moment, so the cheap checks follow it.
        func ready() throws(Abort) {
            guard try verify() else { throw Abort(.targetMismatch, "The target window is no longer in front. Nothing was pasted.") }
            guard connected() else { throw Abort(.disconnected, "The agent disconnected.") }
            guard DispatchTime.now() < deadline else { throw Abort(.expired, "The paste request expired.") }
        }
        // Everything that can fail is prepared before the clipboard is touched.
        let delivery = PasteDelivery(content, secret: protection == .secret)
        track(delivery)
        defer { delivery.withdraw() }
        let written: (item: NSPasteboardItem, transaction: String)
        let keep = snapshot.unrestorable != nil && protection == .ordinary
        if keep {
            // Confirmed over an unrestorable clipboard: the clip stays as a plain copy.
            written = try copyItem(content, concealed: false)
        } else {
            guard let lazy = item(markers: [.transient, .injected] + (protection == .ordinary ? [] : [.concealed])),
                  lazy.item.setDataProvider(delivery, forTypes: delivery.types)
            else { throw Abort(.error, "Could not prepare the clipboard. Nothing was pasted.") }
            written = lazy
        }
        try ready()
        guard board.changeCount == snapshot.changeCount else { throw Abort(.clipboardChanged, changedMessage) }

        let own = board.prepareForNewContents(with: [.currentHostOnly])
        changed(.own(own))
        /// Undo the write before anything was sent, and say when that failed.
        func undo(_ abort: Abort) -> Abort {
            delivery.withdraw()
            var abort = abort
            if keep {
                abort.previousLost = true // Confirmed: the clip stays, the previous content is gone.
            } else {
                abort.previousLost = [.restoreFailed, .cleared].contains(putBack(snapshot, on: board, over: own, changed: changed))
            }
            return abort
        }
        guard board.changeCount == own, board.writeObjects([written.item]), board.changeCount == own else {
            if board.changeCount != own { throw Abort(.clipboardChanged, changedMessage) }
            throw undo(Abort(.error, "Could not write to the clipboard. Nothing was pasted."))
        }
        do { try ready() } catch { throw undo(error) }
        // After the last check that can block: a newer copy stays and is never pasted.
        guard owns(board, own, written.transaction) else { throw Abort(.clipboardChanged, changedMessage) }
        if keep {
            send()
            return Outcome(status: .kept, delivered: nil)
        }
        // A secret another app read before this point is withdrawn: the paste is undone, never sent.
        guard delivery.arm() else {
            throw undo(Abort(.error, "Another app read the clipboard before the paste, so the content was withdrawn. "
                             + "Nothing was pasted."))
        }
        send()
        let delivered = delivery.waitForDelivery(timing)
        return Outcome(status: putBack(snapshot, on: board, over: own, changed: changed), delivered: delivered)
    }

    /// Restore the snapshot over Draupnir's write `own`. A write that failed
    /// while Draupnir still owns the clipboard is retried once; a newer copy
    /// ends it. Draupnir's write is never left behind: content over an
    /// unrestorable clipboard is cleared instead, and so is a write the
    /// snapshot could not replace. Draupnir's own concealed copy is never put
    /// back after it expired: it is cleared as its timer would have, which
    /// counts as restored.
    private static func putBack(_ snapshot: ClipboardSnapshot, on board: NSPasteboard, over own: Int,
                                changed: (Change) -> Void) -> Outcome.Status {
        func clearOwn() -> Bool {
            guard let cleared = clear(board, ifStill: own) else { return false }
            changed(.own(cleared))
            return true
        }
        guard case .success(let items) = snapshot.contents else { return clearOwn() ? .cleared : .superseded }
        if let copy = snapshot.concealedCopy, copy.expires <= Date() { return clearOwn() ? .restored : .superseded }
        var owner = own
        for _ in 0..<2 {
            switch ClipboardSnapshot.write(items, to: board, over: owner, produced: { changed(.own($0)) }) {
            case .written(let count):
                changed(.restored(count, from: snapshot.changeCount))
                return .restored
            case .superseded:
                return .superseded
            case .failed(let count):
                owner = count
            }
        }
        // A failed restore can itself have left a partial copy, including a secret.
        guard let cleared = clear(board, ifStill: owner) else { return .superseded }
        changed(.own(cleared))
        return .restoreFailed
    }
}
