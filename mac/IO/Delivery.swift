import AppKit

/// Serves a paste's content when an app asks for it, and tells when that
/// happened. The provider is a timing hint, not proof of delivery: it cannot
/// tell which app asked, an app may read once and paste many times or read
/// from a cache, and any app reading the shared clipboard after the
/// keystroke counts. A delivery is a request that began after `arm()` (just
/// before the keystroke is posted) and was answered.
///
/// An ordinary request before arming is served but not counted: when a
/// provider declines, the pasteboard server records "no data" for that type
/// and answers every later reader, in any process, with nothing. A secret
/// is never served before arming: the request is declined and `arm()` then
/// fails, so the paste is undone instead of sent. AppKit calls the provider
/// on the main thread.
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
    private let secret: Bool
    private let lock = NSLock()
    private var armed = false
    /// A secret was asked for before arming.
    private var withdrawn = false
    private let requests = DispatchSemaphore(value: 0)

    init(_ content: PasteContent, secret: Bool) {
        self.content = content.flavors
        self.secret = secret
    }

    var types: [NSPasteboard.PasteboardType] { content.map(\.type) }

    /// Start counting requests. False when a secret was withdrawn.
    func arm() -> Bool {
        lock.withLock {
            guard !withdrawn else { return false }
            armed = true
            return true
        }
    }

    func pasteboard(_ pasteboard: NSPasteboard?, item: NSPasteboardItem,
                    provideDataForType type: NSPasteboard.PasteboardType) {
        // Decided when the request began, before any work.
        let counted = lock.withLock { () -> Bool? in
            if secret && (withdrawn || !armed) {
                withdrawn = true
                return nil
            }
            return armed
        }
        guard let counted, let flavor = content.first(where: { $0.type == type }) else { return }
        if item.setData(flavor.data, forType: type) && counted { requests.signal() }
    }

    /// Wait for the target to read the content. Returns whether a counted request arrived.
    func waitForDelivery(_ timing: Timing) -> Bool {
        guard requests.wait(timeout: .now() + timing.request) == .success else { return false }
        let finished = DispatchTime.now() + timing.reading
        while DispatchTime.now() < finished,
              requests.wait(timeout: min(.now() + timing.quiet, finished)) == .success {}
        return true
    }
}
