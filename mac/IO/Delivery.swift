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
    /// The offer was read too early, cancelled or completed.
    private var withdrawn = false
    private var delivered = false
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
        lock.withLock {
            guard !withdrawn else { return }
            if secret && !armed {
                withdrawn = true
                return
            }
            guard let flavor = content.first(where: { $0.type == type }) else { return }
            if item.setData(flavor.data, forType: type) && armed {
                delivered = true
                requests.signal()
            }
        }
    }

    /// Close the offer under the same lock as publication. A cancellation
    /// wakes the board queue but cannot count as a successful read.
    @discardableResult
    func withdraw() -> Bool {
        lock.withLock {
            guard !withdrawn else { return delivered }
            withdrawn = true
            armed = false
            requests.signal()
            return delivered
        }
    }

    func waitForDelivery(_ timing: Timing) -> Bool {
        if requests.wait(timeout: .now() + timing.request) == .success {
            let finished = DispatchTime.now() + timing.reading
            while !lock.withLock({ withdrawn }), DispatchTime.now() < finished,
                  requests.wait(timeout: min(.now() + timing.quiet, finished)) == .success {}
        }
        return withdraw()
    }
}
