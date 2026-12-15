import Foundation

/// Previews live for one drawer opening. A cached image still needs a fresh
/// privacy check, and a deliberately revealed Private image never enters the cache.
final class Thumbnails {
    typealias Call = (JSON) throws -> JSON
    static let capacity = 200
    private let call: Call
    private let queue = DispatchQueue(label: "Draupnir.thumbnails", qos: .utility)
    private struct Request: Hashable {
        let id: String
        let reveal: Bool
    }
    private var kept: [String: Result<Data, Images.Failure>] = [:]
    private var order: [String] = []
    private var waiting: [Request: [(Result<Data, Error>) -> Void]] = [:]
    private var generation = 0

    init(call: @escaping Call = Core.call) { self.call = call }

    func purge() {
        generation += 1
        kept.removeAll()
        order.removeAll()
        waiting.removeAll()
    }

    /// Call on the main thread. A purge cancels pending callbacks too.
    func preview(of clip: JSON, revealing: Bool = false, completion: @escaping (Result<Data, Error>) -> Void) {
        let id = clip.string("id")
        let request = Request(id: id, reveal: revealing && clip["private"] as? Bool == true)
        if waiting[request] != nil { waiting[request]?.append(completion); return }
        if case .failure(let failure) = kept[id] { return completion(.failure(failure)) }
        waiting[request] = [completion]
        let stored = clip["thumb"] as? Bool == true, current = generation
        var cached: Data?
        if case .success(let data) = kept[id] { cached = data }
        queue.async { [weak self, call, cached] in
            let result = autoreleasepool { Result {
                try Self.load(request, stored: stored, cached: cached, call: call)
            } }
            DispatchQueue.main.async {
                guard let self, self.generation == current else { return }
                self.finish(request, result)
            }
        }
    }

    private func finish(_ request: Request, _ result: Result<Data, Error>) {
        let id = request.id
        kept[id] = nil
        order.removeAll { $0 == id }
        if !request.reveal {
            switch result {
            case .success(let data): kept[id] = .success(data)
            case .failure(let failure as Images.Failure): kept[id] = .failure(failure)
            case .failure: break // Missing storage or changed privacy must be checked again.
            }
            if kept[id] != nil {
                order.append(id)
                if order.count > Self.capacity { kept[order.removeFirst()] = nil }
            }
        }
        waiting.removeValue(forKey: request)?.forEach { $0(result) }
    }

    private static func load(_ request: Request, stored: Bool, cached: Data?, call: Call) throws -> Data {
        let id = request.id
        func check(_ reply: JSON) throws {
            guard let masked = reply["private"] as? Bool, !masked || request.reveal else {
                throw CoreError(.refused, "This preview is private. Reload the drawer to review it.")
            }
        }
        if let cached {
            try check(call(["op": "privacy", "id": id]))
            return cached
        }
        if stored {
            let reply = try call(["op": "thumbnail", "id": id])
            try check(reply)
            return try decoded(reply.required("data"))
        }
        let item = try call(["op": "get", "id": id]).item()
        try check(item)
        let thumbnail = try Images.thumbnail(decoded(item.required("data")))
        _ = try call(["op": "setThumbnail", "id": id, "data": thumbnail.base64EncodedString()])
        try check(call(["op": "privacy", "id": id]))
        return thumbnail
    }

    private static func decoded(_ base64: String) throws -> Data {
        guard let data = Data(base64Encoded: base64) else { throw Failure("Invalid image data") }
        return data
    }
}
