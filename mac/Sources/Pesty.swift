import Foundation

enum Pesty {
    struct Summary {
        var saved = 0, sensitive = 0, ignored = 0, failed = 0
        var firstFailure: String?
        var message: String {
            var result = "\(saved) added • \(sensitive) quarantined • \(ignored) duplicates or expired • \(failed) failed"
            if let firstFailure { result += "\nFirst failure • \(firstFailure)" }
            return result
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
        func save(_ clip: Clip, board: String?) {
            if let bundle = clip.sourceBundleID, denied.contains(bundle) { summary.ignored += 1; return }
            do {
                var request: JSON = [
                    "op": "capture", "created": Int(clip.createdAt.timeIntervalSince1970),
                    "importId": "pesty:\(clip.id)", "source": clip.sourceAppName ?? clip.sourceBundleID ?? "Pesty",
                    "kind": "text", "text": clip.text ?? "", "label": board ?? "", "pinned": board != nil
                ]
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
                    request["kind"] = "png"
                    request["ocr"] = try ocr(data)
                    request["data"] = data.base64EncodedString()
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
                let response = try capture(request)
                if response["ignored"] as? Bool == true { summary.ignored += 1 }
                else if response["sensitive"] as? Bool == true { summary.sensitive += 1 }
                else { summary.saved += 1 }
            } catch {
                summary.failed += 1
                if summary.firstFailure == nil { summary.firstFailure = (error as? Failure)?.errorDescription ?? "Cannot read source item" }
            }
        }
        // Import pinned copies first so a repeated history ID cannot discard the label.
        for board in store.pinboards { for clip in board.items { autoreleasepool { save(clip, board: board.name) } } }
        for clip in store.history.reversed() { autoreleasepool { save(clip, board: nil) } }
        return summary
    }
}
