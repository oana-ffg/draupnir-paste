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

/// Draupnir's own concealed copy, cleared when it expires if it is still on
/// the clipboard. A paste that puts it back passes on the remaining lifetime.
struct ConcealedCopy: Equatable {
    let transaction: String
    /// The clipboard generation that holds it.
    var generation: Int
    var expires: Date
}

/// A provider may never return. Keep at most one read outstanding per
/// reader, never wait twice for it, and never use a late result. Snapshots
/// and local capture have separate readers so either can still make progress.
final class PasteboardReader {
    private let queue: DispatchQueue
    private let available = DispatchSemaphore(value: 1)

    init(_ label: String) {
        queue = DispatchQueue(label: label, qos: .userInitiated)
    }

    private final class Read<Value> {
        let done = DispatchSemaphore(value: 0)
        var value: Value?
    }

    func run<Value>(within seconds: TimeInterval, _ body: @escaping () -> Value) -> Value? {
        guard available.wait(timeout: .now()) == .success else { return nil }
        let read = Read<Value>()
        queue.async { [available] in
            read.value = autoreleasepool(invoking: body)
            available.signal()
            read.done.signal()
        }
        guard read.done.wait(timeout: .now() + seconds) == .success else { return nil }
        return read.value
    }
}

/// The clipboard as it was before a paste, so it can be put back. Each flavour
/// is judged by whether it can be restored, never by its type name: anything
/// readable within the budgets is kept verbatim, including other apps'
/// markers. Content another app protects (`Clipboard.protected`, or flagged
/// not to be saved) is unrestorable: its owner's cleanup cannot be recreated,
/// and it must never come back without its marker.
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
        case changed
        /// Paste from Other Apps is not set to Allow for Draupnir.
        case noAccess
        /// Another app marked it concealed, transient or not to be saved.
        case protected

        var explanation: String {
            switch self {
            case .promise: return "a file promise"
            case .providerGone: return "data from an app that no longer provides it"
            case .tooLarge: return "more than 64 MB of data"
            case .tooSlow: return "data that took too long to read"
            case .changed: return "a different copy"
            case .noAccess: return "content Draupnir is not allowed to read"
            case .protected: return "a password or other content another app marked as private or temporary"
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
    /// Set when the clipboard is Draupnir's own concealed copy.
    let concealedCopy: ConcealedCopy?

    init(changeCount: Int, contents: Result<[[Flavor]], Unrestorable>, concealedCopy: ConcealedCopy? = nil) {
        self.changeCount = changeCount
        self.contents = contents
        self.concealedCopy = concealedCopy
    }

    var unrestorable: Unrestorable? {
        if case .failure(let reason) = contents { return reason }
        return nil
    }

    /// Read every restorable flavour. Call on the pasteboard queue. `own` is
    /// Draupnir's current concealed copy, which may be put back while it is
    /// still on the clipboard.
    ///
    /// The read runs on a reader queue of its own and the caller waits at most
    /// the time budget plus a margin, so a provider that never answers cannot
    /// hold the pasteboard queue. Reading cannot be cancelled: while a stalled
    /// read is still waiting, later snapshots are too slow at once.
    static func take(_ board: NSPasteboard, access: ClipboardAccess? = nil, own: ConcealedCopy? = nil,
                     byteBudget: Int = byteBudget, timeBudget: TimeInterval = timeBudget) -> Self {
        let changeCount = board.changeCount
        guard (access ?? .of(board)) == .allowed else { return Self(changeCount: changeCount, contents: .failure(.noAccess)) }
        let current = own.flatMap { $0.generation == changeCount ? $0 : nil }
        // A little room for calls around the final flavour read.
        let result = reader.run(within: timeBudget + 0.25, {
            Result { try read(board.name, own: current, byteBudget: byteBudget, timeBudget: timeBudget) }
                .mapError { $0 as? Unrestorable ?? .providerGone }
        })
        let latest = board.changeCount
        guard latest == changeCount else { return Self(changeCount: latest, contents: .failure(.changed)) }
        guard let result else { return Self(changeCount: changeCount, contents: .failure(.tooSlow)) }
        var isOwn = false
        if case .success(let read) = result { isOwn = read.own }
        return Self(changeCount: changeCount, contents: result.map(\.items), concealedCopy: isOwn ? current : nil)
    }

    private static let reader = PasteboardReader("Draupnir.snapshot")

    private typealias Listing = [(id: PasteboardItemID, flavors: [(name: String, flags: PasteboardFlavorFlags)])]

    /// Every item's flavours and their flags, without reading any data.
    private static func list(_ reference: Pasteboard) throws -> Listing {
        var count = 0
        guard PasteboardGetItemCount(reference, &count) == noErr else { throw Unrestorable.providerGone }
        return try (0..<count).map { index in
            var id: PasteboardItemID?
            var list: CFArray?
            guard PasteboardGetItemIdentifier(reference, index + 1, &id) == noErr, let id,
                  PasteboardCopyItemFlavors(reference, id, &list) == noErr, let names = list as? [String]
            else { throw Unrestorable.providerGone }
            return (id, try names.map { name in
                var flags = PasteboardFlavorFlags()
                guard PasteboardGetItemFlavorFlags(reference, id, name as CFString, &flags) == noErr else {
                    throw Unrestorable.providerGone
                }
                return (name, flags)
            })
        }
    }

    /// Whether a flavour is a protection marker. Plain AppKit text advertises a
    /// translated flavour flagged SystemTranslated and Promised (0x300); macOS
    /// makes those itself, so their flags say nothing about the copy.
    private static func protects(_ flavor: (name: String, flags: PasteboardFlavorFlags)) -> Bool {
        Clipboard.protected.contains(.init(flavor.name))
            || (!flavor.flags.contains(.systemTranslated) && flavor.flags.contains(.notSaved))
    }

    /// Whether protected content is exactly Draupnir's own concealed copy `own`.
    private static func isOwn(_ listing: Listing, _ own: ConcealedCopy?, in reference: Pasteboard) -> Bool {
        guard let own, listing.count == 1, let item = listing.first,
              item.flavors.filter(protects).map(\.name) == [NSPasteboard.PasteboardType.concealed.rawValue],
              [NSPasteboard.PasteboardType.concealed, .transaction].allSatisfy({ marker in
                  item.flavors.contains { $0.name == marker.rawValue && $0.flags.isEmpty }
              }) else { return false }
        var data: CFData?
        guard PasteboardCopyItemFlavorData(reference, item.id, NSPasteboard.PasteboardType.transaction.rawValue as CFString,
                                           &data) == noErr, let data else { return false }
        return String(data: data as Data, encoding: .utf8) == own.transaction
    }

    private static func inspect(_ name: NSPasteboard.Name) throws -> (Pasteboard, Listing, protected: Bool) {
        var reference: Pasteboard?
        guard PasteboardCreate(name.rawValue as CFString, &reference) == noErr, let reference else {
            throw Unrestorable.providerGone
        }
        PasteboardSynchronize(reference)
        let listing = try list(reference)
        // Before any data is read, so a protected copy's provider is never asked.
        let protected = listing.contains { $0.flavors.contains(where: protects) }
        return (reference, listing, protected)
    }

    /// A generation can be reused. Check the original transaction without
    /// requesting any promised data or reading the concealed content.
    static func owns(_ copy: ConcealedCopy, on board: NSPasteboard) throws -> Bool {
        let (reference, listing, _) = try inspect(board.name)
        return isOwn(listing, copy, in: reference)
    }

    /// Check every item's Carbon flags before capture reads even a source marker.
    static func isProtected(_ name: NSPasteboard.Name) throws -> Bool {
        try inspect(name).protected
    }

    /// The restorable flavours, and whether they are Draupnir's own concealed copy `own`.
    private static func read(_ name: NSPasteboard.Name, own: ConcealedCopy?, byteBudget: Int,
                             timeBudget: TimeInterval) throws -> (items: [[Flavor]], own: Bool) {
        let (reference, listing, protected) = try inspect(name)
        if protected && !isOwn(listing, own, in: reference) { throw Unrestorable.protected }
        let started = DispatchTime.now()
        var remaining = byteBudget
        var items: [[Flavor]] = []
        for (id, listed) in listing {
            var flavors: [Flavor] = []
            for (name, flags) in listed {
                // Made by macOS itself, or meant only for the app that wrote it.
                if flags.contains(.systemTranslated) || flags.contains(.senderOnly) { continue }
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
        return (items, protected)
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
        guard board.changeCount == count else { return .superseded }
        let written = objects.isEmpty || board.writeObjects(objects)
        guard board.changeCount == count else { return .superseded }
        return written ? .written(count) : .failed(owner: count)
    }
}
