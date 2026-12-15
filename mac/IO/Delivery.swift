import AppKit

/// Serves a paste's content when the target asks for it. The first request
/// after `arm()` (which happens just before the paste keystroke is posted) is
/// the delivery signal.
///
/// Every request is served, armed or not: when a provider declines, the
/// pasteboard server records "no data" for that type and answers every later
/// reader, in any process, with nothing. An early reader would otherwise leave
/// the paste empty. AppKit calls the provider on the main thread.
final class PasteDelivery: NSObject, NSPasteboardItemDataProvider {
    struct Timing {
        /// How long the target has to ask for the content after the keystroke.
        var request: DispatchTimeInterval = .seconds(2)
        /// The target has finished reading once it has asked for nothing this long.
        var quiet: DispatchTimeInterval = .milliseconds(150)
        /// The longest the target may keep reading after its first request.
        var reading: DispatchTimeInterval = .seconds(1)
    }

    private let content: [PasteContent.Flavor]
    private let lock = NSLock()
    private var armed = false
    private let requests = DispatchSemaphore(value: 0)

    init(_ content: PasteContent) {
        self.content = content.flavors
    }

    var types: [NSPasteboard.PasteboardType] { content.map(\.type) }

    func arm() {
        lock.withLock { armed = true }
    }

    func pasteboard(_ pasteboard: NSPasteboard?, item: NSPasteboardItem,
                    provideDataForType type: NSPasteboard.PasteboardType) {
        if let data = content.first(where: { $0.type == type })?.data() {
            item.setData(data, forType: type)
        }
        if lock.withLock({ armed }) { requests.signal() }
    }

    /// Wait for the target to read the content. Returns whether it asked for it.
    func waitForDelivery(_ timing: Timing) -> Bool {
        guard requests.wait(timeout: .now() + timing.request) == .success else { return false }
        let finished = DispatchTime.now() + timing.reading
        while DispatchTime.now() < finished,
              requests.wait(timeout: min(.now() + timing.quiet, finished)) == .success {}
        return true
    }
}
