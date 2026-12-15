import Foundation

enum Pesty {
    struct Summary {
        /// Ordinary history, possible secrets kept on this Mac, and Sensitive Vault entries.
        var saved = 0, kept = 0, vault = 0
        var duplicates = 0, excluded = 0, failed = 0
        var firstFailure: String?
        var message: String {
            var result = "\(saved) added • \(kept) kept on this Mac as possible secrets • "
                + "\(vault) moved to the Sensitive Vault • \(duplicates) already imported • "
                + "\(excluded) from excluded apps • \(failed) failed"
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
        let history: [Clip]
        let pinboards: [Board]
    }
    private struct Board: Decodable {
        let name: String
        let items: [Clip]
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
        // Pesty board name → the label the core accepted for it.
        var labels: [String: String] = [:]
        func submit(_ request: JSON, board: String?) throws -> JSON {
            guard let board else { return try capture(request) }
            var labelled = request
            labelled["label"] = labels[board] ?? board
            do {
                return try capture(labelled)
            } catch let error as CoreError where error.code == .invalid && labels[board] == nil {
                // A board named like a built-in one ("Pinned", "Vault", …) keeps
                // its clips under a label of its own instead of failing.
                let renamed = "\(board) (Pesty)"
                labelled["label"] = renamed
                let reply = try capture(labelled)
                labels[board] = renamed
                return reply
            }
        }
        func save(_ clip: Clip, board: String?) {
            if let bundle = clip.sourceBundleID, denied.contains(bundle) { summary.excluded += 1; return }
            do {
                let source = clip.sourceAppName ?? clip.sourceBundleID ?? "Pesty"
                let created = Int(clip.createdAt.timeIntervalSince1970)
                var request: JSON = ["op": "capture", "created": created, "source": source, "kind": "text", "text": clip.text ?? ""]
                switch clip.type {
                case "image":
                    guard let name = clip.imageFileName, !name.contains("/"), ![".", "..", ""].contains(name)
                    else { throw Failure("Invalid Pesty image reference") }
                    let directory = root.appending(path: "images", directoryHint: .isDirectory)
                    guard try directory.resourceValues(forKeys: [.isSymbolicLinkKey]).isSymbolicLink != true
                    else { throw Failure("Linked image directory refused") }
                    let data = try bytes(directory.appending(path: name), max: 25 << 20)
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
                try summary.count(submit(request, board: board))
            } catch {
                summary.failed += 1
                // Only our own and the core's messages, which never name files or content.
                if summary.firstFailure == nil {
                    summary.firstFailure = (error as? Failure)?.errorDescription
                        ?? (error as? CoreError)?.message ?? "Cannot read source item"
                }
            }
        }
        // Import pinned copies first so a repeated history ID cannot discard the label.
        for board in store.pinboards { for clip in board.items { autoreleasepool { save(clip, board: board.name) } } }
        for clip in store.history.reversed() { autoreleasepool { save(clip, board: nil) } }
        return summary
    }
}
