import Foundation

enum Pesty {
    struct Summary {
        /// Ordinary history, possible secrets kept on this Mac, and Sensitive Vault entries.
        var saved = 0, kept = 0, vault = 0
        var duplicates = 0, excluded = 0, failed = 0
        var firstFailure: String?
        var boardConflicts = 0

        mutating func reject(_ message: String) {
            failed += 1
            if firstFailure == nil { firstFailure = message }
        }
        var message: String {
            var result = "\(saved) added • \(kept) kept on this Mac as possible secrets • "
                + "\(vault) moved to the Sensitive Vault • \(duplicates) already imported • "
                + "\(excluded) from excluded apps • \(failed) failed"
            if boardConflicts > 0 { result += "\n\(boardConflicts) shared IDs on multiple boards. Resolve those in Pesty before importing again." }
            if let firstFailure { result += "\nFirst failure • \(firstFailure)" }
            return result
        }

        mutating func count(_ reply: JSON) throws {
            if reply["duplicate"] as? Bool == true { duplicates += 1; return }
            switch reply.string("class") {
            case "ordinary": saved += 1
            case "private": kept += 1
            case "secret": vault += 1
            default: throw Failure("Unexpected capture reply")
            }
        }
    }

    private struct Store: Decodable {
        let history: [Entry]
        let pinboards: [Board]
    }
    private struct Board: Decodable {
        let name: String
        let items: [Entry]
    }

    /// Retain the identity of even a broken pin. Its copy in history must
    /// never be imported with weaker retention or a different classification.
    private struct Entry: Decodable {
        let id: String?
        let clip: Clip?

        private enum CodingKeys: CodingKey { case id }

        init(from decoder: Decoder) throws {
            do {
                let item = try Clip(from: decoder)
                id = item.id
                clip = item
            } catch is DecodingError {
                clip = nil
                id = try? decoder.container(keyedBy: CodingKeys.self).decode(String.self, forKey: .id)
            }
        }
    }
    private struct Clip: Decodable {
        let id, type: String
        let createdAt: Date
        let text, sourceBundleID, sourceAppName, imageFileName, rtfData, htmlData: String?
        let fileURLs: [URL]?
    }

    private static func bytes(_ url: URL, max: Int) throws -> Data {
        let info = try url.resourceValues(forKeys: [.fileSizeKey, .isRegularFileKey, .isSymbolicLinkKey])
        guard info.isRegularFile == true, info.isSymbolicLink != true, let count = info.fileSize, count <= max else {
            throw Failure("Unsafe or oversized Pesty file")
        }
        let file = try FileHandle(forReadingFrom: url)
        defer { file.closeFile() }
        guard let bytes = try file.read(upToCount: max + 1), bytes.count == count else {
            throw Failure("Incomplete Pesty file")
        }
        return bytes
    }

    static func migrate(from root: URL, denied: Set<String>, ocr: (Data) throws -> String,
                        capture: (JSON) throws -> JSON) throws -> Summary {
        let store = try JSONDecoder().decode(Store.self, from: bytes(root.appending(path: "store.json"), max: 64 << 20))
        var summary = Summary()
        func save(_ clip: Clip, board: String?) {
            if let bundle = clip.sourceBundleID, denied.contains(bundle) { summary.excluded += 1; return }
            do {
                let source = clip.sourceAppName ?? clip.sourceBundleID ?? "Pesty"
                let seconds = clip.createdAt.timeIntervalSince1970
                guard !clip.id.isEmpty, seconds.isFinite, (0...253_402_300_799).contains(seconds) else {
                    throw Failure("Invalid Pesty identifier or date")
                }
                let created = Int(seconds)
                var request: JSON = ["op": "capture", "created": created, "source": source, "kind": "text", "text": clip.text ?? ""]
                switch clip.type {
                case "image":
                    guard let name = clip.imageFileName, !name.contains("/"), ![".", "..", ""].contains(name)
                    else { throw Failure("Invalid Pesty image reference") }
                    let directory = root.appending(path: "images", directoryHint: .isDirectory)
                    guard try directory.resourceValues(forKeys: [.isSymbolicLinkKey]).isSymbolicLink != true
                    else { throw Failure("Linked image directory refused") }
                    let data = try bytes(directory.appending(path: name), max: Images.maxInputBytes)
                    guard data.starts(with: [137, 80, 78, 71, 13, 10, 26, 10]) else {
                        throw Failure("Unsupported Pesty image format")
                    }
                    // As a copy is saved: with a preview, and kept as private when its text cannot be checked.
                    request = try Clipboard.Clip("png", clip.text ?? "", data: data)
                        .request(source: source, remote: false, created: created, ocr: ocr)
                case "link": request["kind"] = "url"
                case "color": request["kind"] = "color"
                case "richText":
                    if let rtf = clip.rtfData { request["kind"] = "rtf"; request["data"] = rtf }
                    else if let html = clip.htmlData { request["kind"] = "html"; request["data"] = html }
                case "file":
                    request["kind"] = "file"
                    if let paths = clip.fileURLs, !paths.isEmpty {
                        request["text"] = paths.map { $0.isFileURL ? $0.path : $0.absoluteString }.joined(separator: "\n")
                    }
                case "text": break
                default: throw Failure("Unsupported Pesty clip type")
                }
                request["importId"] = "pesty:\(clip.id)"
                request["pinned"] = board != nil
                request["label"] = board
                try summary.count(capture(request))
            } catch {
                summary.reject((error as? Failure)?.errorDescription
                               ?? (error as? CoreError)?.message ?? "Cannot read source item")
            }
        }
        var memberships: [String: Set<String>] = [:]
        for board in store.pinboards {
            for entry in board.items {
                if let id = entry.id { memberships[id, default: []].insert(board.name) }
            }
        }
        for labels in memberships.values where labels.count > 1 {
            summary.boardConflicts += 1
            summary.reject("A pinned item belongs to multiple boards.")
        }
        for board in store.pinboards {
            for entry in board.items {
                guard let clip = entry.clip, !board.name.isEmpty else { summary.reject("Malformed Pesty pin"); continue }
                if memberships[clip.id]?.count == 1 { autoreleasepool { save(clip, board: board.name) } }
            }
        }
        for entry in store.history.reversed() {
            guard let clip = entry.clip else { summary.reject("Malformed Pesty history item"); continue }
            if memberships[clip.id] != nil { summary.duplicates += 1; continue }
            autoreleasepool { save(clip, board: nil) }
        }
        return summary
    }
}
