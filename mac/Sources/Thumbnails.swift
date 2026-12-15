import Foundation

/// Card previews. A clip's stored thumbnail, or, for an image that arrived
/// by sync without one, a thumbnail made once from the original and stored
/// with `setThumbnail`. The work runs on its own queue, so previews never hold
/// up a paste. Recent previews are kept, so scrolling and reopening the drawer
/// do not fetch them again, and so are images that cannot be previewed, so
/// their originals are not fetched again.
final class Thumbnails {
    typealias Call = (JSON) throws -> JSON
    /// Previews kept, at most 96 KiB each.
    static let capacity = 200
    private let call: Call
    private let queue = DispatchQueue(label: "Draupnir.thumbnails", qos: .utility)
    // Main thread only.
    private var kept: [String: Data] = [:]
    private var order: [String] = []
    private var unusable: [String: Images.Failure] = [:]
    private var waiting: [String: [(Result<Data, Error>) -> Void]] = [:]

    init(call: @escaping Call = Core.call) { self.call = call }

    /// The preview of an image clip as `list` describes it. Call on the main
    /// thread; `completion` runs on the main thread.
    func preview(of clip: JSON, completion: @escaping (Result<Data, Error>) -> Void) {
        let id = clip.string("id")
        if let data = kept[id] { return completion(.success(data)) }
        if let failure = unusable[id] { return completion(.failure(failure)) }
        if waiting[id] != nil { waiting[id]?.append(completion); return }
        waiting[id] = [completion]
        let stored = clip["thumb"] as? Bool == true
        queue.async { [weak self, call] in
            let result = autoreleasepool { Result { try Thumbnails.load(id: id, stored: stored, call: call) } }
            DispatchQueue.main.async { self?.finish(id, result) }
        }
    }

    private func finish(_ id: String, _ result: Result<Data, Error>) {
        switch result {
        case .success(let data):
            kept[id] = data
            order.append(id)
            if order.count > Self.capacity { kept[order.removeFirst()] = nil }
        case .failure(let failure as Images.Failure):
            unusable[id] = failure
        case .failure:
            break // Other failures, such as image storage that is not connected, are tried again next time.
        }
        waiting.removeValue(forKey: id)?.forEach { $0(result) }
    }

    /// The stored thumbnail, or one made from the original and stored.
    static func load(id: String, stored: Bool, call: Call) throws -> Data {
        if stored { return try decoded(call(["op": "thumbnail", "id": id]).required("data")) }
        let original = try decoded(call(["op": "get", "id": id]).item().required("data"))
        let thumbnail = try Images.thumbnail(original)
        _ = try call(["op": "setThumbnail", "id": id, "data": thumbnail.base64EncodedString()])
        return thumbnail
    }

    private static func decoded(_ base64: String) throws -> Data {
        guard let data = Data(base64Encoded: base64) else { throw Failure("Invalid image data") }
        return data
    }
}
