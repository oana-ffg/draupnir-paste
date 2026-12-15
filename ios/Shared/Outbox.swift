import CryptoKit
import Foundation

/// Only a completed, authenticated file is visible to the importer.
/// Each sealed frame binds its file ID and position. A final empty frame
/// prevents accepting a share truncated at a valid frame boundary.
struct Outbox: Sendable {
    enum Kind: String, Codable {
        case image, text, url
        /// Images are converted in the app, so a share may be larger than
        /// the 25 MiB a stored image keeps (a 48 MP JPEG, for example).
        var limit: Int { (self == .image ? 64 : 1) * 1024 * 1024 }
    }
    enum Source: String, Codable {
        case share = "Share Sheet"
        case paste = "Paste"
    }
    struct Header: Codable {
        let source: Source
        let kind: Kind
        let created: Int64
    }

    let directory: URL
    let key: SymmetricKey
    private let frameSize = 128 * 1024
    private let invalid = Problem("Incomplete or corrupt encrypted share.")
    /// The extension may still be writing a newer partial file.
    static let partialLifetime: TimeInterval = 3600

    func entries() throws -> [URL] {
        try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "share" }
    }

    func discard(_ selected: [URL]) throws {
        for url in try entries() where selected.contains(url) {
            try FileManager.default.removeItem(at: url)
        }
    }

    /// Remove partial files the extension left behind when iOS stopped it
    /// mid-share. Returns how many were removed.
    @discardableResult
    func removeStalePartials(now: Date = .now) throws -> Int {
        let key = URLResourceKey.contentModificationDateKey
        var removed = 0
        for url in try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: [key])
        where url.pathExtension == "partial" {
            guard let modified = try url.resourceValues(forKeys: [key]).contentModificationDate
            else { throw Problem("Cannot read the age of an incomplete share.") }
            if now.timeIntervalSince(modified) > Self.partialLifetime {
                try FileManager.default.removeItem(at: url)
                removed += 1
            }
        }
        return removed
    }

    func enqueue(_ input: InputStream, kind: Kind, source: Source) throws {
        let id = UUID().uuidString
        let temporary = directory.appending(path: id + ".partial")
        let final = directory.appending(path: id + ".share")
        try Data().write(to: temporary, options: [.withoutOverwriting, .completeFileProtection])
        do {
            let file = try FileHandle(forWritingTo: temporary)
            var index = 0
            func write(_ data: Data) throws {
                let box = try AES.GCM.seal(data, using: key, authenticating: aad(id, index))
                guard let combined = box.combined else { throw invalid }
                let length = UInt32(combined.count).bigEndian
                try file.write(contentsOf: withUnsafeBytes(of: length) { Data($0) })
                try file.write(contentsOf: combined)
                index += 1
            }
            let header = Header(source: source, kind: kind, created: Int64(Date.now.timeIntervalSince1970))
            try write(JSONEncoder().encode(header))
            input.open()
            defer { input.close() }
            var buffer = [UInt8](repeating: 0, count: frameSize)
            var count = 0
            while true {
                let n = input.read(&buffer, maxLength: frameSize)
                guard n >= 0 else { throw Problem("Cannot read the shared attachment.") }
                if n == 0 { break }
                count += n
                guard count <= kind.limit else {
                    throw Problem(kind == .image ? "Images can be shared up to 64 MiB." : "Text can be shared up to 1 MiB.")
                }
                try write(Data(buffer.prefix(n)))
            }
            guard count > 0 else { throw Problem("The shared attachment is empty.") }
            try write(Data())
            try file.synchronize()
            try file.close()
            try FileManager.default.moveItem(at: temporary, to: final)
        } catch {
            // Report the original failure. A partial file that cannot be
            // removed now is removed by the app later (removeStalePartials).
            do { try FileManager.default.removeItem(at: temporary) }
            catch {
                throw Problem(Self.describe(error) + " The incomplete copy is removed the next time Draupnir opens.")
            }
            throw error
        }
    }

    func read(_ url: URL) throws -> (Header, Data) {
        let id = url.deletingPathExtension().lastPathComponent
        let file = try FileHandle(forReadingFrom: url)
        var index = 0
        func next() throws -> Data {
            guard let length = try file.read(upToCount: 4), length.count == 4 else { throw invalid }
            let count = Int(length.withUnsafeBytes { $0.loadUnaligned(as: UInt32.self).bigEndian })
            guard (28...(frameSize + 28)).contains(count),
                  let data = try file.read(upToCount: count), data.count == count else { throw invalid }
            let box = try AES.GCM.SealedBox(combined: data)
            let opened = try AES.GCM.open(box, using: key, authenticating: aad(id, index))
            index += 1
            return opened
        }
        let header = try JSONDecoder().decode(Header.self, from: next())
        var bytes = Data()
        while true {
            let chunk = try next()
            if chunk.isEmpty { break }
            guard bytes.count + chunk.count <= header.kind.limit else { throw invalid }
            bytes.append(chunk)
        }
        guard !bytes.isEmpty, try file.read(upToCount: 1) == nil else { throw invalid }
        try file.close()
        return (header, bytes)
    }

    /// A message for people. Only Draupnir's own messages are shown; system
    /// errors can name file paths.
    static func describe(_ error: Error) -> String {
        (error as? Problem)?.message ?? "Could not write the encrypted share."
    }

    private func aad(_ id: String, _ index: Int) -> Data {
        Data("draupnir-share-v1/\(id)/\(index)".utf8)
    }
}
