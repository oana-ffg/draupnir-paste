import AppKit
import Carbon

/// Whether Draupnir may read what other apps put on a pasteboard
/// (System Settings › Privacy & Security › Paste from Other Apps).
enum ClipboardAccess {
    case allowed, ask, denied
    /// The general pasteboard before its first access alert: the next read
    /// asks, after which the setting is Ask and Draupnir is listed in System Settings.
    case undecided

    static func of(_ board: NSPasteboard) -> Self {
        guard #available(macOS 15.4, *) else { return .allowed }
        switch board.accessBehavior {
        case .alwaysAllow: return .allowed
        case .alwaysDeny: return .denied
        case .ask: return .ask
        // Other pasteboards allow by default.
        case .default: return board.name == .general ? .undecided : .allowed
        @unknown default: return .ask
        }
    }
}

/// The clipboard as it was before a paste, so it can be put back. Each flavour
/// is judged by whether it can be restored, never by its type name: anything
/// readable within the budgets is kept verbatim, including other apps' markers,
/// so a restored password stays concealed.
struct ClipboardSnapshot {
    struct Flavor {
        let type: NSPasteboard.PasteboardType
        let data: Data
    }

    /// Why the clipboard cannot be put back. Describes the kind of content, never the content.
    enum Unrestorable: Error, Equatable {
        /// A file or data promise: the source app produces it only when pasted.
        case promise
        /// An app promised data and did not supply it, usually because it quit.
        case providerGone
        case tooLarge
        case tooSlow
        /// Paste from Other Apps is not set to Allow for Draupnir.
        case noAccess

        var explanation: String {
            switch self {
            case .promise: return "a file promise"
            case .providerGone: return "data from an app that no longer provides it"
            case .tooLarge: return "more than 64 MB of data"
            case .tooSlow: return "data that took too long to read"
            case .noAccess: return "content Draupnir is not allowed to read"
            }
        }
    }

    static let byteBudget = 64 * 1024 * 1024
    static let timeBudget: TimeInterval = 1

    /// File promises are recognised by their types: AppKit writes them without a promise flag.
    private static let promiseTypes: Set<String> = [
        "com.apple.NSFilePromiseItemMetaData", "com.apple.pasteboard.NSFilePromiseID",
        "com.apple.pasteboard.promised-file-url", "com.apple.pasteboard.promised-file-content-type",
        "com.apple.pasteboard.promised-file-name", "com.apple.pasteboard.promised-suggested-file-name"
    ]

    let changeCount: Int
    let contents: Result<[[Flavor]], Unrestorable>

    var unrestorable: Unrestorable? {
        if case .failure(let reason) = contents { return reason }
        return nil
    }

    /// Read every restorable flavour. Call on the pasteboard queue.
    static func take(_ board: NSPasteboard, access: ClipboardAccess? = nil,
                     byteBudget: Int = byteBudget, timeBudget: TimeInterval = timeBudget) -> Self {
        let changeCount = board.changeCount
        guard (access ?? .of(board)) == .allowed else { return Self(changeCount: changeCount, contents: .failure(.noAccess)) }
        return Self(changeCount: changeCount, contents: Result {
            try read(board, byteBudget: byteBudget, timeBudget: timeBudget)
        }.mapError { $0 as? Unrestorable ?? .providerGone })
    }

    private static func read(_ board: NSPasteboard, byteBudget: Int, timeBudget: TimeInterval) throws -> [[Flavor]] {
        var reference: Pasteboard?
        guard PasteboardCreate(board.name.rawValue as CFString, &reference) == noErr, let reference else {
            throw Unrestorable.providerGone
        }
        PasteboardSynchronize(reference)
        var count = 0
        guard PasteboardGetItemCount(reference, &count) == noErr else { throw Unrestorable.providerGone }
        let started = DispatchTime.now()
        var remaining = byteBudget
        var items: [[Flavor]] = []
        for index in 0..<count {
            var id: PasteboardItemID?
            var list: CFArray?
            guard PasteboardGetItemIdentifier(reference, index + 1, &id) == noErr, let id,
                  PasteboardCopyItemFlavors(reference, id, &list) == noErr, let names = list as? [String]
            else { throw Unrestorable.providerGone }
            var flavors: [Flavor] = []
            for name in names {
                var flags = PasteboardFlavorFlags()
                guard PasteboardGetItemFlavorFlags(reference, id, name as CFString, &flags) == noErr else {
                    throw Unrestorable.providerGone
                }
                // Checked first: plain AppKit text advertises a translated
                // flavour flagged SystemTranslated and Promised (0x300).
                if flags.contains(.systemTranslated) { continue }
                // Not meant to outlive the sender or to be saved.
                if flags.contains(.senderOnly) || flags.contains(.notSaved) { continue }
                if flags.contains(.promised) || promiseTypes.contains(name) { throw Unrestorable.promise }
                // AppKit's lazy providers carry no flag: only a read tells whether they still answer.
                var data: CFData?
                guard PasteboardCopyItemFlavorData(reference, id, name as CFString, &data) == noErr, let data else {
                    throw Unrestorable.providerGone
                }
                remaining -= CFDataGetLength(data)
                guard remaining >= 0 else { throw Unrestorable.tooLarge }
                guard DispatchTime.now().uptimeNanoseconds - started.uptimeNanoseconds
                        <= UInt64(timeBudget * 1_000_000_000) else { throw Unrestorable.tooSlow }
                flavors.append(Flavor(type: NSPasteboard.PasteboardType(name), data: data as Data))
            }
            if !flavors.isEmpty { items.append(flavors) }
        }
        return items
    }

    /// What writing a snapshot back did.
    enum WriteResult: Equatable {
        /// Written as this generation, which Draupnir still owns.
        case written(Int)
        /// Another copy replaced Draupnir's: there is nothing of Draupnir's left to undo or retry.
        case superseded
        /// The write failed while Draupnir still owns this generation, which may be empty or partly written.
        case failed(owner: Int)
    }

    /// Put the snapshot back over generation `owner`, kept to this Mac. Fresh
    /// items are built before anything is cleared (an item written once cannot
    /// be written again), and ownership is checked immediately before the
    /// clear. `produced` receives the generation the clear creates. Between
    /// that check and the clear another app can still copy: no pasteboard
    /// operation compares and swaps.
    static func write(_ items: [[Flavor]], to board: NSPasteboard, over owner: Int,
                      produced: (Int) -> Void) -> WriteResult {
        var objects: [NSPasteboardItem] = []
        for flavors in items {
            let item = NSPasteboardItem()
            for flavor in flavors where !item.setData(flavor.data, forType: flavor.type) {
                return .failed(owner: owner)
            }
            objects.append(item)
        }
        guard board.changeCount == owner else { return .superseded }
        let count = board.prepareForNewContents(with: [.currentHostOnly])
        produced(count)
        let written = objects.isEmpty || board.writeObjects(objects)
        guard board.changeCount == count else { return .superseded }
        return written ? .written(count) : .failed(owner: count)
    }
}
