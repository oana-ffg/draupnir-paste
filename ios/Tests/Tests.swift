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

    static func main() throws {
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
        print("Draupnir outbox and pairing checks passed")
    }
}
