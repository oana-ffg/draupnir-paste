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
        let verified = try Pairing(#"{"url":"https://sync.example.org:8443/"}"#)
        precondition(verified.endpoint == "https://sync.example.org:8443")
        for value in ["http://localhost", "https://domain@another.org", "https://example.org/a", "https://example.org?x", "https://example.org#other", "https://.org:65536", "https://example.org\\@another.org"] {
            reject { _ = try Pairing(String(decoding: JSONEncoder().encode(["url": value]), as: UTF8.self)) }
        }
        try await integration(directory)
        print("Draupnir outbox, pairing and Rust bridge checks passed")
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
        precondition(report.saved == 1 && report.sensitive == 1 && report.failed.isEmpty)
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
        try await core.delete(id)
        let (afterDeletion, _) = try await core.list(query: "", board: "all", offset: 0)
        precondition(afterDeletion.isEmpty)
        _ = try await core.maintain()
    }
}
