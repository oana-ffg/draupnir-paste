import CoreGraphics
import CryptoKit
import Foundation
import Security

extension Outbox {
    var store: OutboxStore {
        OutboxStore(directory: { directory }, read: { key.withUnsafeBytes { Data($0) } },
                    create: { fatalError("Unexpected outbox key creation") })
    }

    func enqueue(_ input: InputStream, kind: Kind, source: Source) throws {
        try enqueue(input, kind: kind, source: source, generation: generation())
    }
}

/// Preferences in memory, so tests never touch the user's defaults.
final class MemoryPreferences: Preferences, @unchecked Sendable {
    private let lock = NSLock()
    private var values: [String: Any] = [:]

    func data(forKey key: String) -> Data? { lock.withLock { values[key] as? Data } }
    func bool(forKey key: String) -> Bool { lock.withLock { values[key] as? Bool ?? false } }
    func set(_ value: Any?, forKey key: String) { lock.withLock { values[key] = value } }
}

/// Text recognition under the test's control: Vision unless a result is
/// scripted, and optionally held until released, to model slow OCR.
final class Recognition: @unchecked Sendable {
    private let lock = NSLock()
    private var scripted: Result<String, Problem>?
    private var gate: DispatchSemaphore?
    private var waiting = false
    private var ready: CheckedContinuation<Void, Never>?

    func recognize(_ image: CGImage) throws -> String {
        let gate = lock.withLock {
            waiting = self.gate != nil
            if waiting {
                ready?.resume()
                ready = nil
            }
            return self.gate
        }
        gate?.wait()
        let scripted = lock.withLock { self.scripted }
        if let scripted { return try scripted.get() }
        return try ImageCapture.recognize(image)
    }

    func script(_ result: Result<String, Problem>?) { lock.withLock { scripted = result } }

    /// Recognition waits from now on, until `release`.
    func hold() { lock.withLock { gate = DispatchSemaphore(value: 0) } }

    func release() {
        let gate = lock.withLock {
            defer { self.gate = nil; waiting = false }
            return self.gate
        }
        gate?.signal()
    }

    /// Wait until a recognition is held.
    func held() async throws {
        await withCheckedContinuation { continuation in
            lock.withLock {
                if waiting { continuation.resume() }
                else { ready = continuation }
            }
        }
    }
}

/// The real Rust bridge, with one-off failures injected by operation.
final class Faults: @unchecked Sendable {
    private let lock = NSLock()
    private var planned: [String: CoreError] = [:]

    var bridge: Bridge {
        Bridge(send: { [self] request, attachment in
            let fields = try JSONSerialization.jsonObject(with: request) as? [String: Any]
            let op = fields?["op"] as? String ?? ""
            if op == "capture", let kind = fields?["kind"] as? String, Clip.imageKinds.contains(kind) {
                Tests.expect(fields?["data"] == nil && attachment != nil, "Capture duplicated an image as JSON")
            }
            if let failure = lock.withLock({ planned.removeValue(forKey: op) }) { throw failure }
            return try Bridge.native.send(request, attachment)
        }, attachment: { [self] id in
            if let failure = lock.withLock({ planned.removeValue(forKey: "attachment") }) { throw failure }
            return try Bridge.native.attachment(id)
        })
    }

    func clear(_ op: String) { lock.withLock { planned[op] = nil } }

    /// The next call of `op` fails with this error.
    func failNext(_ op: String, _ failure: CoreError) { lock.withLock { planned[op] = failure } }
}

/// A share with any header, sealed in the outbox's frame format, for
/// headers no writer of this version produces.
func sealShare(in outbox: Outbox, header: [String: Any], body: Data) throws -> URL {
    let id = UUID().uuidString
    var file = Data()
    for (index, frame) in [try JSONSerialization.data(withJSONObject: header), body, Data()].enumerated() {
        let box = try AES.GCM.seal(frame, using: outbox.key, authenticating: Data("draupnir-share-v1/\(id)/\(index)".utf8))
        guard let combined = box.combined else { throw Problem("Cannot seal a test frame.") }
        file.append(contentsOf: withUnsafeBytes(of: UInt32(combined.count).bigEndian) { Data($0) })
        file.append(combined)
    }
    let url = outbox.directory.appending(path: id + ".share")
    try file.write(to: url)
    return url
}

/// The pairing in memory, so tests never touch the Keychain.
final class MemoryPairing: PairingStore, @unchecked Sendable {
    private let lock = NSLock()
    private var stored: Data?
    private var readStatus: OSStatus?
    func failReads(_ status: OSStatus?) { lock.withLock { readStatus = status } }
    private var readGate: Turnstile?

    func holdRead() -> Turnstile {
        let gate = Turnstile()
        lock.withLock { readGate = gate }
        return gate
    }

    enum Operation { case read, save, forget }
    private var next: Operation?
    func fail(_ op: Operation) { lock.withLock { next = op } }

    func read() throws -> Data? {
        let gate = lock.withLock { let gate = readGate; readGate = nil; return gate }
        gate?.enter()
        return try lock.withLock {
            if next == .read { next = nil; throw Problem("Reading failed") }
            if stored != nil, let readStatus { return try Secret.readResult(readStatus, item: nil) }
            return stored
        }
    }

    func save(_ data: Data) throws {
        try lock.withLock {
            if next == .save { next = nil; throw Problem("Saving failed") }
            guard stored == nil else { throw Problem("A pairing is already saved.") }
            stored = data
        }
    }

    func forget() throws {
        try lock.withLock {
            if next == .forget { next = nil; throw Problem("Removal failed") }
            stored = nil
        }
    }
}
