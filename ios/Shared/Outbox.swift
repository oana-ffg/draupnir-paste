import CryptoKit
import Darwin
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
    /// Authenticated with the share. Shares written before versioning
    /// (format 1) have neither `version` nor `generation`: their verdict was
    /// never recorded, so they import as private clips.
    struct Header: Codable, Sendable {
        let version: Int?
        let source: Source
        let kind: Kind
        let created: Int64
        /// The local pairing generation when the write began, or nil when the
        /// extension could not read it. Shares whose generation is not the
        /// current one are held for review instead of imported.
        let generation: String?
    }
    static let version = 2

    let directory: URL
    let key: SymmetricKey
    private let frameSize = 128 * 1024
    private let invalid = Problem("Incomplete or corrupt encrypted share.")
    /// The extension may still be writing a newer partial file.
    static let partialLifetime: TimeInterval = 3600

    /// The pairing generation lives next to the shares, where the extension
    /// can read it. The app replaces it before every pairing change.
    private var generationFile: URL { directory.appending(path: "generation") }

    /// The current pairing generation, or nil before the app first set one.
    func generation(repairing: Bool = false) throws -> String? {
        let data: Data
        do { data = try Data(contentsOf: generationFile) }
        catch CocoaError.fileReadNoSuchFile { return nil }
        let value = String(decoding: data, as: UTF8.self)
        guard value.utf8.count == 32, value.allSatisfy(\.isHexDigit) else {
            if repairing { return nil }
            throw Problem("The sharing setup is damaged. Open Draupnir to repair it.")
        }
        return value
    }

    /// Start a new pairing generation. Shares begun before it are held.
    static func rotateGeneration(in directory: URL) throws {
        let value = SymmetricKey(size: .bits128).withUnsafeBytes { $0.map { String(format: "%02x", $0) }.joined() }
        try Data(value.utf8).write(to: directory.appending(path: "generation"), options: [.atomic, .completeFileProtection])
    }

    /// Only the app repairs missing or malformed fences. A fresh value
    /// keeps every share from before the damage out of automatic import.
    func ensureGeneration() throws {
        if try generation(repairing: true) == nil { try Self.rotateGeneration(in: directory) }
    }

    func entries() throws -> [URL] {
        try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "share" }
    }

    static func id(of url: URL) -> String { url.deletingPathExtension().lastPathComponent }

    /// Check the entire selection before changing the queue.
    static func validateFiles(_ urls: [URL]) throws {
        for url in urls {
            let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
            guard attributes[.type] as? FileAttributeType == .typeRegular else {
                throw Problem("An unexpected item was found in the sharing queue.")
            }
        }
    }

    /// A directory can replace a file after preflight. unlink never
    /// descends into it, even when the path still ends in .share.
    static func removeFile(_ url: URL) throws {
        try url.withUnsafeFileSystemRepresentation { path in
            guard let path else { throw POSIXError(.EINVAL) }
            guard unlink(path) == 0 else {
                let code = errno
                throw NSError(domain: NSPOSIXErrorDomain, code: Int(code))
            }
        }
    }

    /// Remove exactly the shares with these IDs.
    func discard(_ ids: Set<String>) throws {
        let files = try entries().filter { ids.contains(Self.id(of: $0)) }
        try Self.validateFiles(files)
        for url in files { try Self.removeFile(url) }
    }

    /// Remove partial files the extension left behind when iOS stopped it
    /// mid-share.
    static func removeStalePartials(in directory: URL) throws {
        let key = URLResourceKey.contentModificationDateKey
        let entries = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: [key])
        let stale = try entries.filter { url in
            guard url.pathExtension == "partial" else { return false }
            guard let modified = try url.resourceValues(forKeys: [key]).contentModificationDate
            else { throw Problem("Cannot read the age of an incomplete share.") }
            return Date.now.timeIntervalSince(modified) > Self.partialLifetime
        }
        try validateFiles(stale)
        for url in stale { try removeFile(url) }
    }

    func enqueue(_ input: InputStream, kind: Kind, source: Source, generation: String?) throws {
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
            let header = Header(version: Self.version, source: source, kind: kind,
                                created: Int64(Date.now.timeIntervalSince1970), generation: generation)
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
        } catch let failure {
            // Report the original failure. A partial file that cannot be
            // removed now is removed by the app later (removeStalePartials).
            do { try Self.removeFile(temporary) }
            catch { throw Problem(Self.describe(failure) + " Draupnir removes the incomplete copy later.") }
            throw failure
        }
    }

    /// Only the authenticated header, for listing shares that wait.
    func header(_ url: URL) throws -> Header {
        var frames = try Frames(url, outbox: self)
        let header = try frames.header()
        try frames.close()
        return header
    }

    func read(_ url: URL) throws -> (Header, Data) {
        var frames = try Frames(url, outbox: self)
        let header = try frames.header()
        var bytes = Data()
        while true {
            let chunk = try frames.next()
            if chunk.isEmpty { break }
            guard bytes.count + chunk.count <= header.kind.limit else { throw invalid }
            bytes.append(chunk)
        }
        guard !bytes.isEmpty, try frames.atEnd() else { throw invalid }
        try frames.close()
        return (header, bytes)
    }

    /// Reads and authenticates one share's frames in order.
    private struct Frames {
        let file: FileHandle
        let id: String
        let outbox: Outbox
        var index = 0

        init(_ url: URL, outbox: Outbox) throws {
            file = try FileHandle(forReadingFrom: url)
            id = Outbox.id(of: url)
            self.outbox = outbox
        }

        mutating func next() throws -> Data {
            guard let length = try file.read(upToCount: 4), length.count == 4 else { throw outbox.invalid }
            let count = Int(length.withUnsafeBytes { $0.loadUnaligned(as: UInt32.self).bigEndian })
            guard (28...(outbox.frameSize + 28)).contains(count),
                  let data = try file.read(upToCount: count), data.count == count else { throw outbox.invalid }
            let box = try AES.GCM.SealedBox(combined: data)
            let opened = try AES.GCM.open(box, using: outbox.key, authenticating: outbox.aad(id, index))
            index += 1
            return opened
        }

        mutating func header() throws -> Header {
            let header = try JSONDecoder().decode(Header.self, from: next())
            switch header.version {
            case nil:
                guard header.generation == nil else { throw outbox.invalid }
            case Outbox.version?:
                break
            case let version? where version > Outbox.version:
                throw Problem("This share was saved by a newer version of Draupnir. Update Draupnir to import it.")
            default:
                throw outbox.invalid
            }
            return header
        }

        func atEnd() throws -> Bool { try file.read(upToCount: 1) == nil }
        func close() throws { try file.close() }
    }

    /// A message for people. Only Draupnir's own messages are shown; system
    /// errors can name file paths.
    static func describe(_ error: Error) -> String {
        (error as? Problem)?.message ?? (error as? KeychainReadError)?.message
            ?? "Could not write the encrypted share."
    }

    private func aad(_ id: String, _ index: Int) -> Data {
        Data("draupnir-share-v1/\(id)/\(index)".utf8)
    }
}
