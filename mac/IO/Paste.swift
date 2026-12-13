import AppKit
import ApplicationServices

struct Foreground {
    let pid: pid_t
    let bundle: String
    let id: CGWindowID
    let bounds: CGRect
    var target: String { "\(bundle)#\(id)" }
    var fullscreen: Bool {
        var display = CGDirectDisplayID(), count: UInt32 = 0
        guard CGGetDisplaysWithRect(bounds, 1, &display, &count) == .success, count == 1 else { return true }
        return bounds.contains(CGDisplayBounds(display))
    }

    static func current() -> Self? {
        guard let app = NSWorkspace.shared.frontmostApplication, let bundle = app.bundleIdentifier,
              app.processIdentifier != getpid(),
              let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements],
                                                     kCGNullWindowID) as? [[String: Any]],
              let window = list.first(where: { ($0[kCGWindowLayer as String] as? Int) == 0 &&
                  ($0[kCGWindowAlpha as String] as? Double ?? 0) > 0 }),
              window[kCGWindowOwnerPID as String] as? pid_t == app.processIdentifier,
              let id = window[kCGWindowNumber as String] as? CGWindowID,
              let raw = window[kCGWindowBounds as String] as? NSDictionary,
              let bounds = CGRect(dictionaryRepresentation: raw) else { return nil }
        return Self(pid: app.processIdentifier, bundle: bundle, id: id, bounds: bounds)
    }
}

enum Paste {
    struct Aborted: LocalizedError {
        let errorDescription: String?
        init(_ text: String) { errorDescription = text }
    }

    /// NSPasteboardItem does not expose a lazy provider flag. Check the
    /// underlying flavors before requesting any bytes from the owner.
    static func snapshot(_ board: NSPasteboard) throws -> [NSPasteboardItem] {
        let unsafe = Aborted("Clipboard cannot be safely restored. Copy ordinary text and retry.")
        if #available(macOS 15.4, *), board.accessBehavior == .alwaysDeny { throw unsafe }
        var ref: Pasteboard?
        guard PasteboardCreate(board.name.rawValue as CFString, &ref) == noErr, let ref else { throw unsafe }
        PasteboardSynchronize(ref)
        var count: Int = 0
        guard PasteboardGetItemCount(ref, &count) == noErr, count <= 128 else { throw unsafe }
        let allowed: Set<NSPasteboard.PasteboardType> = [
            .string, .URL, .fileURL, .rtf, .html, .png, .tiff, .webp, .init("public.jpeg"),
            .init("com.apple.traditional-mac-plain-text"), .init("public.utf16-plain-text"), .init("public.utf16-external-plain-text")
        ]
        var originals: [(PasteboardItemID, [String])] = []
        for index in 0..<count {
            var id: PasteboardItemID?
            var flavors: CFArray?
            guard PasteboardGetItemIdentifier(ref, Int(index) + 1, &id) == noErr, let id,
                  PasteboardCopyItemFlavors(ref, id, &flavors) == noErr,
                  let names = flavors as? [String], !names.isEmpty else { throw unsafe }
            var formats = [String]()
            for name in names {
                var flags = PasteboardFlavorFlags()
                let type = NSPasteboard.PasteboardType(name)
                guard PasteboardGetItemFlavorFlags(ref, id, name as CFString, &flags) == noErr
                else { throw unsafe }
                // macOS advertises lazily translated aliases even for plain
                // UTF-8. These are regenerated from the original on restore.
                if flags.contains(.systemTranslated) { continue }
                guard allowed.contains(type), flags.isEmpty else { throw unsafe }
                formats.append(name)
            }
            guard !formats.isEmpty else { throw unsafe }
            originals.append((id, formats))
        }
        // Some AppKit data providers do not advertise a promise flag. All
        // original formats must materialize successfully before any swap.
        var remaining = 32 * 1024 * 1024
        guard board.pasteboardItems?.count == originals.count else { throw unsafe }
        return try originals.map { id, formats in
            let copy = NSPasteboardItem()
            for name in formats {
                var data: CFData?
                let type = NSPasteboard.PasteboardType(name)
                guard PasteboardCopyItemFlavorData(ref, id, name as CFString, &data) == noErr,
                      let data, CFDataGetLength(data) <= remaining,
                      copy.setData(data as Data, forType: type) else { throw unsafe }
                remaining -= CFDataGetLength(data)
            }
            return copy
        }
    }

    static func makeItem(_ item: [String: Any], sensitive: Bool) throws -> NSPasteboardItem {
        let result = NSPasteboardItem()
        let invalid = Aborted("This format cannot be pasted.")
        let formats: [String: NSPasteboard.PasteboardType] = ["png": .png, "webp": .webp, "html": .html, "rtf": .rtf]
        let kind = item["kind"] as? String ?? "text"
        if let format = formats[kind], let encoded = item["data"] as? String, !encoded.isEmpty {
            guard let data = Data(base64Encoded: encoded), !data.isEmpty,
                  result.setData(data, forType: format) else { throw invalid }
        }
        if let text = item["text"] as? String, !text.isEmpty {
            if kind == "url" && !result.setString(text, forType: .URL) { throw invalid }
            guard result.setString(text, forType: .string) else { throw invalid }
        }
        guard !result.types.isEmpty,
              result.setString(UUID().uuidString, forType: .transaction),
              result.setData(Data(), forType: .transient),
              result.setData(Data(), forType: .injected),
              !sensitive || result.setData(Data(), forType: .concealed) else { throw invalid }
        return result
    }

    /// Explicit user copy only. Never invoked by an agent or a failed paste.
    static func copy(_ item: [String: Any], to board: NSPasteboard) throws -> Int {
        let copy = try makeItem(item, sensitive: false)
        let generation = board.prepareForNewContents(with: [.currentHostOnly])
        guard board.writeObjects([copy]), board.changeCount == generation else {
            throw Aborted("Clipboard changed during copy.")
        }
        return generation
    }

    /// Call on the single paste queue. NSPasteboard has no compare-and-swap
    /// operation, so re-check ownership immediately before restoring.
    static func swap(_ board: NSPasteboard, item: NSPasteboardItem, target: String,
                     deadline: DispatchTime, connected: () -> Bool, restored: (Int) -> Void) throws -> String {
        guard AXIsProcessTrusted() else { throw Aborted("Allow Accessibility access for Draupnir to paste.") }
        guard let before = Foreground.current(), before.target == target else { throw Aborted("Target window changed.") }
        guard let down = CGEvent(keyboardEventSource: nil, virtualKey: 9, keyDown: true),
              let up = CGEvent(keyboardEventSource: nil, virtualKey: 9, keyDown: false)
        else { throw Aborted("Could not prepare paste events.") }
        down.flags = .maskCommand
        up.flags = .maskCommand
        return try transaction(board, item: item, deadline: deadline, connected: connected, verify: {
            guard let current = Foreground.current() else { return false }
            return current.target == target && current.pid == before.pid
        }, send: {
            down.postToPid(before.pid)
            up.postToPid(before.pid)
            Thread.sleep(forTimeInterval: 0.25)
        }, restored: restored)
    }

    static func transaction(_ board: NSPasteboard, item: NSPasteboardItem, deadline: DispatchTime,
                            connected: () -> Bool, verify: () -> Bool, send: () -> Void, restored: (Int) -> Void) throws -> String {
        let count = board.changeCount
        let original = try snapshot(board)
        guard DispatchTime.now() + .milliseconds(350) < deadline,
              verify(), board.changeCount == count, connected()
        else { throw Aborted("Clipboard or target changed, or paste request expired.") }

        let own = board.prepareForNewContents(with: [.currentHostOnly])
        let wrote = board.writeObjects([item])
        let inject = wrote && verify() && board.changeCount == own && DispatchTime.now() < deadline && connected()
        if inject { send() }
        if board.changeCount == own {
            let newCount = board.prepareForNewContents(with: [.currentHostOnly])
            guard original.isEmpty || board.writeObjects(original)
            else { throw Aborted("Clipboard restoration failed after transient paste.") }
            restored(newCount)
        } else if inject {
            return "superseded"
        }
        guard inject else { throw Aborted("Paste aborted before sending events.") }
        return "restored"
    }
}
