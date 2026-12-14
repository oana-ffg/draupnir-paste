import CoreImage
import CryptoKit
import Foundation

@main
struct Tests {
    static func reject(_ action: () throws -> Void) {
        do {
            try action()
            fatalError("Expected data to be rejected")
        } catch { /* The rejection is the test assertion. */ }
    }

    static func main() async throws {
        let directory = URL(filePath: CommandLine.arguments[1], directoryHint: .isDirectory)
        let outbox = Outbox(directory: directory, key: SymmetricKey(size: .bits256))
        let input = Data(repeating: 0x41, count: 300 * 1024)
        try outbox.enqueue(InputStream(data: input), kind: .text, source: .share)
        let entries = try outbox.entries()
        precondition(entries.count == 1)
        let url = entries[0]
        let (header, bytes) = try outbox.read(url)
        precondition(header.kind == .text && bytes == input)
        let encrypted = try Data(contentsOf: url)
        precondition(!encrypted.contains(input.prefix(50)))
        reject { _ = try Outbox(directory: directory, key: SymmetricKey(size: .bits256)).read(url) }
        let renamed = directory.appending(path: UUID().uuidString + ".share")
        try encrypted.write(to: renamed)
        reject { _ = try outbox.read(renamed) }
        var modified = encrypted
        modified[modified.count/2] ^= 0x01
        for broken in [modified, encrypted.dropLast(32), encrypted.dropLast(1), encrypted + Data([1])] {
            try broken.write(to: url)
            reject { _ = try outbox.read(url) }
        }
        reject { try outbox.enqueue(InputStream(data: Data()), kind: .url, source: .paste) }
        reject { try outbox.enqueue(InputStream(data: Data(count: 1024*1024+1)), kind: .text, source: .share) }
        try outbox.enqueue(InputStream(data: Data(count: 25*1024*1024)), kind: .image, source: .share)
        reject { try outbox.enqueue(InputStream(data: Data(count: 25*1024*1024+1)), kind: .image, source: .share) }
        let files = try FileManager.default.contentsOfDirectory(atPath: directory.path)
        precondition(files.count == 3 && files.allSatisfy { $0.hasSuffix(".share") })
        try scanQR()
        try await refresh()
        try await integration(directory)
        print("Draupnir outbox, pairing, background refresh and Rust bridge checks passed")
    }

    static func scanQR() throws {
        func randomKey() -> String {
            SymmetricKey(size: .bits256).withUnsafeBytes { Data($0).base64EncodedString() }
        }
        var config = ["url": "https://sync.example.org:8443/", "deviceId": UUID().uuidString.lowercased(),
                      "root": randomKey(), "token": randomKey()]
        let data = try JSONEncoder().encode(config)
        let context = CIContext(options: [.useSoftwareRenderer: true])
        guard let qr = CIFilter(name: "CIQRCodeGenerator", parameters: ["inputMessage": data])?.outputImage,
              let scanner = CIDetector(ofType: CIDetectorTypeQRCode, context: context),
              let code = (scanner.features(in: qr.transformed(by: CGAffineTransform(scaleX: 8, y: 8))).first as? CIQRCodeFeature)?.messageString
        else { throw Problem("Failed to scan synthetic pairing QR.") }
        precondition(Data(code.utf8) == data)
        let verified = try Pairing(code)
        precondition(verified.endpoint == "https://sync.example.org:8443")
        for value in ["http://localhost", "https://domain@another.org", "https://example.org/a", "https://example.org?x", "https://example.org#other", "https://.org:65536", "https://example.org\\@another.org"] {
            config["url"] = value
            reject { _ = try Pairing(String(decoding: JSONEncoder().encode(config), as: UTF8.self)) }
        }
        config["url"] = verified.endpoint
        for field in ["root", "token", "deviceId"] {
            var broken = config
            broken[field] = "invalid"
            reject { _ = try Pairing(String(decoding: JSONEncoder().encode(broken), as: UTF8.self)) }
        }
    }

    @MainActor
    static func refresh() async throws {
        for unlocked in [false, true] {
            for enabled in [false, true] {
                var operations: [String] = []
                try await RefreshCycle.run(
                    available: { unlocked }, optedIn: { enabled },
                    reschedule: { operations.append("schedule") },
                    drain: { operations.append("import") },
                    sync: { operations.append("sync") })
                let expected = unlocked ? (enabled ? ["schedule", "import", "sync"] : ["import"]) : ["schedule"]
                precondition(operations == expected)
            }
        }
        for change in ["lock", "disable", "expire"] {
            let job = Task { @MainActor in
                var unlocked = true
                var consent = true
                var drained = false
                do {
                    try await RefreshCycle.run(
                        available: { unlocked }, optedIn: { consent }, reschedule: {},
                        drain: {
                            drained = true
                            switch change {
                            case "lock": unlocked = false
                            case "disable": consent = false
                            default: withUnsafeCurrentTask { $0?.cancel() }
                            }
                        },
                        sync: { fatalError("Refresh lost permission during import") })
                    precondition(change != "expire")
                } catch is CancellationError { precondition(change == "expire") }
                precondition(drained)
            }
            try await job.value
        }
    }

    static func integration(_ root: URL) async throws {
        let directory = root.appending(path: "integration")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        let core = Core()
        let key = SymmetricKey(size: .bits256)
        try await core.open(directory: directory, key: key.withUnsafeBytes { Data($0) })
        let outbox = Outbox(directory: directory, key: SymmetricKey(size: .bits256))
        let text = "**Hello** from a café"
        try outbox.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: .paste)
        let url = try outbox.entries()[0]
        let stored = try Data(contentsOf: url)
        try outbox.enqueue(InputStream(data: Data("TOKEN=synthetic".utf8)), kind: .text, source: .share)
        let report = try await core.drain(outbox)
        precondition(report.saved == 1 && report.flagged.count == 1 && report.failed.isEmpty)
        let waiting = try outbox.entries()
        precondition(waiting == [report.flagged[0].id])
        let review = try await core.drain(outbox)
        precondition(review.flagged.count == 1 && review.saved == 0)
        try outbox.discard([review.flagged[0].id])
        let empty = try outbox.entries()
        precondition(empty.isEmpty)
        try stored.write(to: url)
        let replay = try await core.drain(outbox)
        precondition(replay.saved == 0 && replay.failed.isEmpty)
        let (items, _) = try await core.list(query: "", board: "all", offset: 0)
        precondition(items.count == 1 && items[0].text == text)
        let id = items[0].id
        try await core.edit(id, pinned: true, label: "Examples")
        let (found, labels) = try await core.list(query: "café", board: "Examples", offset: 0)
        precondition(labels == ["Examples"] && found.count == 1 && found[0].pinned)
        let plain = try await core.item(id, mode: "plain")
        let stripped = try await core.item(id, mode: "strip")
        precondition(plain.text == text && stripped.text == "Hello from a café")
        do {
            _ = try await core.thumbnail(id)
            fatalError("A text clip cannot produce an image preview.")
        } catch is Problem { /* Expected for a text clip. */ }
        try await core.delete(id)
        let (afterDeletion, _) = try await core.list(query: "", board: "all", offset: 0)
        precondition(afterDeletion.isEmpty)
        try await imagePreview(core)
        _ = try await core.maintain()
    }

    static func imagePreview(_ core: Core) async throws {
        let context = CIContext(options: [.useSoftwareRenderer: true])
        let canvas = CIImage(color: .blue).cropped(to: CGRect(x: 0, y: 0, width: 800, height: 1600))
        guard let png = context.pngRepresentation(of: canvas, format: .RGBA8, colorSpace: CGColorSpaceCreateDeviceRGB())
        else { throw Problem("Cannot create test image.") }
        // Start with a stored image, without depending on Vision's OCR models.
        let fields = ["op": "capture", "kind": "png", "source": "Test", "data": png.base64EncodedString()]
        let json = String(decoding: try JSONEncoder().encode(fields), as: UTF8.self)
        guard let response = json.withCString({ draupnir_call($0) }) else { throw Problem("Capture failed.") }
        defer { draupnir_free(response) }
        let result = try JSONSerialization.jsonObject(with: Data(bytes: response, count: strlen(response))) as? [String: Any]
        precondition(result?["ok"] as? Bool == true)
        let (items, _) = try await core.list(query: "", board: "all", offset: 0)
        precondition(items.count == 1 && items[0].isImage && items[0].data == nil)
        let id = items[0].id
        let preview = try await core.thumbnail(id)
        precondition(preview.width == 320 && preview.height == 640)
        let original = try await core.item(id, mode: "original")
        precondition(original.data == png)
        // A 100 × 50 solid blue lossless WebP, encoded with cwebp.
        guard let webp = Data(base64Encoded: "UklGRiIAAABXRUJQVlA4TBUAAAAvY0AMAAcQ0f/+B4CE8H++FNH/FBEA")
        else { throw Problem("Invalid WebP fixture.") }
        let small = try ImageCapture.thumbnail(webp)
        precondition(small.width == 100 && small.height == 50)
        reject { _ = try ImageCapture.thumbnail(Data(png.prefix(12))) }
        try await core.delete(id)
    }
}
