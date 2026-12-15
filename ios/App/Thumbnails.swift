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

    mutating func remove(_ id: String) {
        guard let image = images.removeValue(forKey: id) else { return }
        order.removeAll { $0 == id }
        cost -= Self.cost(of: image)
    }
}

/// Serialize preview work off the main actor. A list snapshot can be
/// stale even when the ID is unchanged: a duplicate can turn private.
actor Thumbnails {
    static let budget = 32 * 1024 * 1024
    private let bridge: Bridge
    private var cache = PreviewCache(limit: budget)
    private var unusable: [(id: String, problem: Problem)] = []
    private let masked = CoreError(code: .refused, message: "Possible secret. Refresh history to review it.")

    init(bridge: Bridge) { self.bridge = bridge }

    func image(for clip: Clip) throws -> CGImage {
        try Task.checkCancellation()
        guard !clip.isPrivate else {
            cache.remove(clip.id)
            throw masked
        }
        if let image = cache.image(clip.id) {
            do {
                try checkPrivacy(clip.id)
                return image
            } catch {
                cache.remove(clip.id)
                throw error
            }
        }
        if let entry = unusable.first(where: { $0.id == clip.id }) { throw entry.problem }
        do {
            let image = try autoreleasepool { try ImageCapture.preview(preview(clip.id)) }
            try Task.checkCancellation()
            cache.insert(image, for: clip.id)
            return image
        } catch let problem as Problem {
            // Cache damaged images, never a transient storage or identity error.
            if unusable.count == 64 { unusable.removeFirst() }
            unusable.append((clip.id, problem))
            throw problem
        }
    }

    /// Memory pressure and leaving the app also allow a repaired image to retry.
    func clear() {
        cache.removeAll()
        unusable.removeAll()
    }

    private func checkPrivacy(_ id: String) throws {
        struct Privacy: Decodable { let `private`: Bool }
        if try bridge.call("privacy", ["id": id], as: Privacy.self).private { throw masked }
    }

    private func preview(_ id: String) throws -> Data {
        struct Encoded: Decodable { let data: Data; let `private`: Bool }
        do {
            let stored = try bridge.call("thumbnail", ["id": id], as: Encoded.self)
            guard !stored.private else { throw masked }
            return stored.data
        } catch let failure as CoreError where failure.code == .notFound {
            // The preview really is missing. Only now fetch the original.
            struct Fetched: Decodable { let item: Clip }
            let item = try bridge.call("get", ["id": id], as: Fetched.self).item
            guard item.id == id, !item.isPrivate else { throw masked }
            guard let original = item.data else { throw Problem("This clip contains no image.") }
            let thumbnail = try ImageCapture.thumbnail(original: original)
            try Task.checkCancellation()
            try bridge.call("setThumbnail", ["id": id, "data": thumbnail.base64EncodedString()])
            try checkPrivacy(id)
            return thumbnail
        }
    }
}
