import CoreGraphics
import Foundation

/// Decoded previews by clip ID within a byte budget. The least recently
/// used preview goes first.
struct PreviewCache {
    let limit: Int
    private(set) var cost = 0
    private var images: [String: CGImage] = [:]
    /// Least recently used first.
    private var order: [String] = []

    init(limit: Int) { self.limit = limit }

    static func cost(of image: CGImage) -> Int { image.bytesPerRow * image.height }

    mutating func image(_ id: String) -> CGImage? {
        guard let image = images[id] else { return nil }
        order.removeAll { $0 == id }
        order.append(id)
        return image
    }

    mutating func insert(_ image: CGImage, for id: String) {
        remove(id)
        let added = Self.cost(of: image)
        guard added <= limit else { return }
        while cost + added > limit, let oldest = order.first { remove(oldest) }
        images[id] = image
        order.append(id)
        cost += added
    }

    mutating func removeAll() {
        images.removeAll()
        order.removeAll()
        cost = 0
    }

    private mutating func remove(_ id: String) {
        guard let image = images.removeValue(forKey: id) else { return }
        order.removeAll { $0 == id }
        cost -= Self.cost(of: image)
    }
}

/// Card previews, made off the main actor and off `Core`, so history stays
/// responsive. A clip's stored preview, or, for an image without one (from
/// another device, or captured before previews were stored), a preview made
/// once from the original and stored with `setThumbnail`. Previews stay
/// cached, so scrolling back never fetches them again, and so does the
/// reason an image cannot be previewed, so its original is not fetched again.
actor Thumbnails {
    /// About 32 decoded previews of the largest size.
    static let budget = 32 * 1024 * 1024
    private let bridge: Bridge
    private var cache = PreviewCache(limit: budget)
    private var unusable: [String: String] = [:]

    init(bridge: Bridge) { self.bridge = bridge }

    func image(for clip: Clip) throws -> CGImage {
        if let image = cache.image(clip.id) { return image }
        if let reason = unusable[clip.id] { throw Problem(reason) }
        try Task.checkCancellation()
        let image: CGImage
        do {
            image = try ImageCapture.preview(clip.hasThumbnail ? stored(clip.id) : made(clip.id))
        } catch let problem as Problem {
            // The image itself cannot be previewed. Failures of the core,
            // such as storage that is not connected, are tried again.
            unusable[clip.id] = problem.message
            throw problem
        }
        cache.insert(image, for: clip.id)
        return image
    }

    /// Free memory when iOS asks or the app leaves the screen.
    func clear() { cache.removeAll() }

    private func stored(_ id: String) throws -> Data {
        try bridge.call("thumbnail", ["id": id], as: Encoded.self).data
    }

    private func made(_ id: String) throws -> Data {
        guard let original = try bridge.call("get", ["id": id], as: Fetched.self).item.data
        else { throw Problem("This clip contains no image.") }
        let thumbnail = try ImageCapture.thumbnail(original: original)
        try bridge.call("setThumbnail", ["id": id, "data": thumbnail.base64EncodedString()])
        return thumbnail
    }

    private struct Encoded: Decodable { let data: Data }
    private struct Fetched: Decodable { let item: Clip }
}
