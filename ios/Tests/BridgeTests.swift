import CoreImage
import CryptoKit
import Foundation
import ImageIO
import UniformTypeIdentifiers
import SQLite3

extension Tests {
    // MARK: Through the Rust bridge

    /// The one Core of this process (the store opens once per process),
    /// with the fault and recognition hooks the tests use.
    struct Rig {
        let core: Core
        let outbox: Outbox
        let recognition: Recognition
        let faults: Faults
        let preferences: MemoryPreferences
        let database: URL
        let key: Data
    }

    static func integration(_ root: URL) async throws {
        let directory = try folder(root)
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        let outbox = Outbox(directory: try folder(root.appending(path: "outbox")), key: SymmetricKey(size: .bits256))
        try outbox.ensureGeneration()
        let recognition = Recognition()
        let faults = Faults()
        let preferences = MemoryPreferences()
        let core = Core(bridge: faults.bridge, preferences: preferences,
                        outbox: outbox.store,
                        history: HistoryStore(directory: { directory }, read: { key },
                                              create: { fatalError("Unexpected key creation") }),
                        recognize: { try recognition.recognize($0) })
        let rig = Rig(core: core, outbox: outbox, recognition: recognition, faults: faults,
                      preferences: preferences, database: directory.appending(path: "history.db"), key: key)
        expect(try await core.open() == [])
        // Opening again checks nothing, so it reports nothing either way.
        expect(try await core.open() == nil)
        try codes()
        let kept = try await migration(rig)
        let photos = try await shares(rig)
        try await legacy(rig)
        try await fenced(rig)
        try await discardedDuringImport(rig)
        try await coalesced(rig)
        try await interrupted(rig)
        try await neverSynced(rig, kept: kept, ordinary: photos)
        try await paging(core)
        try await previews(core, photos: photos)
        try await editing(core)
        try await richText(rig)
        let maintained = try await core.maintain(syncEnabled: false)
        expect(maintained.problems.isEmpty && !maintained.more)
    }

    /// The core's stable codes arrive in `CoreError`.
    static func codes() throws {
        let bridge = Bridge.native
        reject(.invalid) { try bridge.call("nonsense") }
        reject(.invalid) { try bridge.call("list", ["before": ["id": "x"]]) }
        reject(.invalidPairing) { try bridge.call("join", ["config": "{}"]) }
        reject(.invalid) { try bridge.call("sync", ["config": "not a configuration"]) }
        reject(.invalid) { try bridge.call("maintain") }
        reject(.notFound) { try bridge.call("thumbnail", ["id": UUID().uuidString]) }
        // Forgetting works without a relay and while nothing is paired.
        try bridge.call("forgetAccount")
    }

    static let secret = "-----BEGIN PRIVATE KEY-----\nMIIsynthetic\n-----END PRIVATE KEY-----"

    /// Possible secrets become private clips; nothing is dropped. Returns their IDs.
    static func migration(_ rig: Rig) async throws -> [String] {
        let (core, outbox) = (rig.core, rig.outbox)
        let text = "**Hello** from a café"
        try outbox.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: .paste)
        let ordinary = try outbox.entries()[0]
        let stored = try Data(contentsOf: ordinary)
        try outbox.enqueue(InputStream(data: Data(secret.utf8)), kind: .text, source: .share)
        let report = try await core.drain()
        expect(report.saved == 1 && report.kept == 1 && report.failed.isEmpty && report.cleanup == nil)
        expect(try outbox.entries().isEmpty)
        // A share captured before its file could be removed is not captured twice.
        try stored.write(to: ordinary)
        let replay = try await core.drain()
        expect(try replay.saved == 0 && replay.kept == 0 && replay.failed.isEmpty && outbox.entries().isEmpty)
        let all = try await core.page(query: "", board: .all, after: nil)
        expect(all.filter { $0.text == text }.count == 1)
        let hidden = try await core.page(query: "", board: .private, after: nil)
        expect(hidden.count == 1 && hidden[0].isPrivate && hidden[0].masked.hasPrefix("••••••"))
        expect(!hidden[0].masked.contains("PRIVATE"))
        // Searches never show possible secrets.
        expect(try await core.page(query: "PRIVATE", board: .all, after: nil).isEmpty)
        for word in ["M", "PRIVATE"] {
            expect(try await core.page(query: word, board: .private, after: nil).isEmpty)
        }
        return hidden.map(\.id)
    }

    /// Photos through the whole share path: outbox, conversion, text
    /// recognition and capture. Returns the stored clips.
    static func shares(_ rig: Rig) async throws -> [Clip] {
        let (core, outbox) = (rig.core, rig.outbox)
        // The default 24 MP photo of current iPhones, which earlier versions refused.
        let large = try encode(gradient(width: 5712, height: 4284), as: .jpeg)
        expect(facts(large).width * facts(large).height > ImageCapture.maxPixels)
        // A noisy 12 MP camera photo, which earlier versions turned into a PNG over 25 MiB.
        let noisy = try encode(noise(width: 4032, height: 3024), as: .heic)
        for photo in [large, noisy] {
            try outbox.enqueue(InputStream(data: photo), kind: .image, source: .share)
        }
        let report = try await core.drain()
        expect(report.failed.isEmpty && report.saved + report.kept == 2, "\(report)")
        expect(try outbox.entries().isEmpty)
        let photos = try await core.page(query: "", board: .all, after: nil, limit: 2)
        expect(photos.count == 2 && photos.allSatisfy { $0.kind == "jpeg" && $0.isImage })
        for photo in photos {
            try Bridge.native.call("thumbnail", ["id": photo.id])
            rig.faults.failNext("get", CoreError(code: .error, message: "Must not use JSON to read images"))
            guard let data = try await core.item(photo, mode: "original").data else { fatalError("Missing image") }
            expect(data.count <= ImageCapture.maxBytes)
            let stored = facts(data)
            expect(stored.type == UTType.jpeg.identifier && stored.width * stored.height <= ImageCapture.maxPixels)
            expect(stored.width * stored.height <= 12_500_000, "Conversion exceeded the working pixel budget")
            expect(stored.width > 3900 && stored.height > 2900)
        }
        rig.faults.clear("get")
        return photos
    }

    // MARK: Import fences

    /// Every clip in history, private ones included (the `all` board shows
    /// them without a query).
    static func everything(_ core: Core) async throws -> [Clip] {
        try await core.page(query: "", board: .all, after: nil, limit: 200)
    }

    /// Delete what a test added, so later tests start from the same history.
    static func removeAdded(_ core: Core, keeping before: [Clip]) async throws {
        let kept = Set(before.map(\.id))
        for clip in try await everything(core) where !kept.contains(clip.id) {
            expect(try await core.delete(clip.id).isEmpty)
        }
    }

    static func shareIDs(_ outbox: Outbox) throws -> [String] {
        try outbox.entries().map(Outbox.id(of:)).sorted()
    }

    static func attempts(_ rig: Rig) throws -> [String: Int] {
        try rig.preferences.decoded([String: Int].self, forKey: "ImportAttempts") ?? [:]
    }

    static func photo() throws -> Data {
        try encode(gradient(width: 64, height: 48), as: .jpeg)
    }

    /// Shares written by format 1 (commit e7ad4fc) never recorded the
    /// extension's verdict, so they arrive as private clips, keeping their
    /// import ID and date, and people review them once.
    static func legacy(_ rig: Rig) async throws {
        let (core, outbox) = (rig.core, rig.outbox)
        let start = try await everything(core)
        let writer = LegacyOutbox(directory: outbox.directory, key: outbox.key)
        // Format 1 flagged these; today's checks find them ordinary.
        let texts = ["https://example.org/share/Ks4BjYVn7QwxTmP2dL8cR5zZ", "reference eyJabcdefghijklm",
                     "https://example.org/?key=Km84vdcL5ioQN93fReXj"]
        let written = Int64(Date.now.timeIntervalSince1970)
        for text in texts { try writer.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: .share) }
        try writer.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let finished = Int64(Date.now.timeIntervalSince1970)
        let files = try outbox.entries()
        let stored = try files.map { try Data(contentsOf: $0) }
        // Text recognition now finds nothing sensitive in the image.
        rig.recognition.script(.success("Coffee 4.50"))
        let report = try await core.drain()
        expect(report.kept == 4 && report.saved == 0 && report.failed.isEmpty && report.held.isEmpty, "\(report)")
        expect(try outbox.entries().isEmpty)
        let known = Set(start.map(\.id))
        let imported = try await everything(core).filter { !known.contains($0.id) }
        expect(imported.count == 4 && imported.allSatisfy { $0.isPrivate && $0.source == "Share Sheet" })
        expect(imported.allSatisfy { (written...finished).contains($0.created) })
        expect(imported.filter(\.isImage).count == 1)
        var found: [String] = []
        for clip in imported where !clip.isImage { found.append(try await core.item(clip, mode: "original").text) }
        expect(found.sorted() == texts.sorted())
        // The import ID is kept: the same files again add nothing.
        for (file, bytes) in zip(files, stored) { try bytes.write(to: file) }
        let replay = try await core.drain()
        let replayed = try await everything(core)
        expect(replay.kept == 0 && replay.saved == 0 && replay.failed.isEmpty && replayed.count == start.count + 4)

        // A new import ID still reconciles against the private copy.
        for text in texts { try outbox.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: .share) }
        try outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let duplicates = try await core.drain()
        expect(duplicates.kept == 4 && duplicates.saved == 0 && duplicates.failed.isEmpty)
        expect(try await everything(core).count == start.count + 4)
        try await removeAdded(core, keeping: start)

        // Positive control without the protected duplicates.
        for text in texts { try outbox.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: .share) }
        try outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let current = try await core.drain()
        expect(current.saved == 4 && current.kept == 0 && current.failed.isEmpty, "\(current)")
        rig.recognition.script(nil)
        try await removeAdded(core, keeping: start)
    }

    /// A pairing change fences imports: shares begun before it, including
    /// one whose import is under way, wait for review instead of joining the
    /// next account's history.
    static func fenced(_ rig: Rig) async throws {
        let (core, outbox) = (rig.core, rig.outbox)
        let start = try await everything(core)
        let text = "Written before the pairing changed"
        try outbox.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: .share)
        let first = try shareIDs(outbox)
        rig.faults.failNext("capture", CoreError(code: .error, message: "Injected capture failure"))
        let failed = try await core.drain()
        expect(failed.failed.map(\.id) == first && failed.failed[0].reason == "Injected capture failure")
        expect(failed.saved + failed.kept == 0 && failed.held.isEmpty)
        try await core.beginPairingChange()
        let held = try await core.drain()
        expect(held.held.map(\.id) == first && held.failed.isEmpty && held.saved + held.kept == 0)
        expect(held.held[0].kind == .text && held.held[0].created != nil)
        // It waits for a decision, also on the next import.
        expect(try await core.drain().held.map(\.id) == first)
        expect(try await everything(core).count == start.count)
        let kept = try await core.keepAsPrivate(Set(first))
        expect(try kept.kept == 1 && kept.held.isEmpty && outbox.entries().isEmpty)
        let known = Set(start.map(\.id))
        let added = try await everything(core).filter { !known.contains($0.id) }
        expect(added.count == 1 && added[0].isPrivate)
        expect(try await core.item(added[0], mode: "original").text == text)

        // A change while a share's import is under way.
        rig.recognition.script(.success("Coffee 4.50"))
        rig.recognition.hold()
        try outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let racing = Task { try await core.drain() }
        try await rig.recognition.held()
        try await core.beginPairingChange()
        rig.recognition.release()
        let raced = try await racing.value
        expect(raced.held.count == 1 && raced.saved + raced.kept == 0 && raced.failed.isEmpty, "\(raced)")
        expect(try await everything(core).count == start.count + 1)
        // Discarding removes exactly the chosen shares.
        try outbox.enqueue(InputStream(data: Data("Written after the change".utf8)), kind: .text, source: .share)
        let racedID = raced.held[0].id
        try await core.discard([racedID])
        let remaining = try shareIDs(outbox)
        expect(remaining.count == 1 && remaining[0] != racedID)
        let after = try await core.drain()
        expect(try after.saved == 1 && after.held.isEmpty && outbox.entries().isEmpty)

        // Written while the generation could not be read: held as well.
        try FileManager.default.removeItem(at: outbox.directory.appending(path: "generation"))
        try outbox.enqueue(InputStream(data: Data("Written before setup".utf8)), kind: .text, source: .share)
        try outbox.ensureGeneration()
        let unset = try await core.drain()
        expect(unset.held.count == 1 && unset.held[0].reason == "Saved while sharing was not fully set up.")
        // Only the app repairs the fence. Both the missing generation
        // and a share from immediately before the damage must wait.
        let prior = try outbox.generation()
        try outbox.enqueue(InputStream(data: Data("Before damage".utf8)), kind: .text, source: .share)
        try Data("damaged".utf8).write(to: outbox.directory.appending(path: "generation"))
        reject { try outbox.enqueue(InputStream(data: Data("Refused".utf8)), kind: .text, source: .share) }
        try outbox.ensureGeneration()
        let repaired = try outbox.generation()
        expect(repaired != nil && repaired != prior)
        try outbox.ensureGeneration()
        expect(try outbox.generation() == repaired)
        let fenced = try await core.drain()
        expect(fenced.held.count == 2 && fenced.failed.isEmpty)
        try await core.discard(Set(fenced.held.map(\.id)))
        expect(try outbox.entries().isEmpty)
        rig.recognition.script(nil)
        try await removeAdded(core, keeping: start)
    }

    /// A discard during OCR must prevent the later capture, even though
    /// preparation has already read the complete share.
    static func discardedDuringImport(_ rig: Rig) async throws {
        let start = try await everything(rig.core)
        rig.recognition.script(.success(""))
        rig.recognition.hold()
        try rig.outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let id = try shareIDs(rig.outbox)[0]
        let drain = Task { try await rig.core.drain() }
        try await rig.recognition.held()
        try await rig.core.discard([id])
        rig.recognition.release()
        let report = try await drain.value
        expect(try await everything(rig.core).count == start.count, "Discarded image reached history")
        expect(report.failed.isEmpty && report.saved + report.kept == 0)
        expect(try attempts(rig).isEmpty)
        rig.recognition.script(nil)
    }

    /// Overlapping imports share passes: each reports the shares its request
    /// saw, none twice. Cancelling the only waiter stops the pass after the
    /// share in progress, which a later import picks up.
    static func coalesced(_ rig: Rig) async throws {
        let (core, outbox) = (rig.core, rig.outbox)
        let start = try await everything(core)
        rig.recognition.script(.success("Coffee 4.50"))
        rig.recognition.hold()
        try outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let alreadyCancelled = Task {
            withUnsafeCurrentTask { $0?.cancel() }
            return try await core.drain()
        }
        do {
            _ = try await alreadyCancelled.value
            fatalError("A cancelled request started an import")
        } catch is CancellationError { /* Expected. */ }
        expect(try attempts(rig).isEmpty && outbox.entries().count == 1)

        let first = Task { try await core.drain() }
        try await rig.recognition.held()
        let withdrawing = Task { try await core.drain() }
        while await !core.hasFollowUp { await Task.yield() }
        withdrawing.cancel()
        do {
            _ = try await withdrawing.value
            fatalError("A cancelled follow-up returned a report")
        } catch is CancellationError { /* The original waiter is unaffected. */ }
        expect(await !core.hasFollowUp)
        try outbox.enqueue(InputStream(data: Data("Shared during an import".utf8)), kind: .text, source: .share)
        let second = Task { try await core.drain() }
        while await !core.hasFollowUp { await Task.yield() }
        rig.recognition.release()
        let (one, two) = (try await first.value, try await second.value)
        expect(one.saved == 1 && one.kept == 0 && two.saved == 1 && two.kept == 0, "\(one) \(two)")
        let both = try await everything(core)
        expect(try outbox.entries().isEmpty && both.count == start.count + 2)

        rig.recognition.hold()
        try outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let cancelled = Task { try await core.drain() }
        try await rig.recognition.held()
        cancelled.cancel()
        // The waiter must finish even while synchronous OCR remains blocked.
        do {
            _ = try await cancelled.value
            fatalError("A cancelled import returned a report")
        } catch is CancellationError { /* Expected. */ }
        expect(try outbox.entries().count == 1)
        rig.recognition.release()
        let recovered = try await core.drain()
        expect(try attempts(rig).isEmpty)
        expect(try await everything(core).count == start.count + 2)
        expect(try recovered.saved == 1 && outbox.entries().isEmpty)
        rig.recognition.script(nil)
        try await removeAdded(core, keeping: start)
    }

    /// The attempt is recorded before the work, so an import iOS ends
    /// counts; after two such attempts the share waits for an explicit retry.
    static func interrupted(_ rig: Rig) async throws {
        let (core, outbox) = (rig.core, rig.outbox)
        let start = try await everything(core)
        rig.recognition.script(.success("Coffee 4.50"))
        rig.recognition.hold()
        try outbox.enqueue(InputStream(data: photo()), kind: .image, source: .share)
        let id = try shareIDs(outbox)[0]
        let running = Task { try await core.drain() }
        try await rig.recognition.held()
        expect(try attempts(rig) == [id: 1])
        rig.recognition.release()
        expect(try await running.value.saved == 1 && attempts(rig).isEmpty)

        // Interrupted once: imported as usual.
        try outbox.enqueue(InputStream(data: Data("Interrupted once".utf8)), kind: .text, source: .share)
        try rig.preferences.encode([try shareIDs(outbox)[0]: 1], forKey: "ImportAttempts")
        expect(try await core.drain().saved == 1 && attempts(rig).isEmpty)

        try outbox.enqueue(InputStream(data: Data("Interrupted twice".utf8)), kind: .text, source: .share)
        let stuck = try shareIDs(outbox)[0]
        try rig.preferences.encode([stuck: Core.attemptLimit], forKey: "ImportAttempts")
        for _ in 0..<2 {
            let report = try await core.drain()
            expect(report.interrupted.map(\.id) == [stuck] && report.saved == 0 && report.failed.isEmpty)
            expect(try report.interrupted[0].kind == .text && shareIDs(outbox) == [stuck])
        }
        let retried = try await core.retry([stuck])
        expect(try retried.saved == 1 && retried.interrupted.isEmpty && outbox.entries().isEmpty)
        expect(try attempts(rig).isEmpty)
        rig.recognition.script(nil)
        try await removeAdded(core, keeping: start)
    }

    /// Private clips never enter the sync queue; the core enforces it.
    /// Checked in the encrypted database itself, since no relay is reachable here.
    static func neverSynced(_ rig: Rig, kept: [String], ordinary: [Clip]) async throws {
        let (core, database, key) = (rig.core, rig.database, rig.key)
        // An image whose text could not be checked arrives as a private clip.
        rig.recognition.script(.failure(Problem("Vision failed")))
        try rig.outbox.enqueue(InputStream(data: encode(gradient(width: 64, height: 48), as: .jpeg)),
                               kind: .image, source: .share)
        let report = try await core.drain()
        rig.recognition.script(nil)
        expect(report.kept == 1 && report.saved == 0 && report.failed.isEmpty)
        guard let image = try await core.page(query: "", board: .private, after: nil).first(where: \.isImage)
        else { fatalError("Missing unchecked image") }
        let hidden = kept + [image.id]
        let queue = try queued(database, key: key)
        for id in hidden { expect(queue.syncable[id] == false && !queue.pending.contains(id), id) }
        // Positive control: ordinary shares are queued for the relay.
        for clip in ordinary { expect(queue.syncable[clip.id] == true && queue.pending.contains(clip.id)) }
        // "Not a secret" makes it ordinary history that syncs.
        try await core.declassify(image.id)
        let after = try queued(database, key: key)
        expect(after.syncable[image.id] == true && after.pending.contains(image.id))
        for id in kept { expect(!after.pending.contains(id)) }
        let listed = try await core.page(query: "", board: .all, after: nil).first { $0.id == image.id }
        expect(listed?.isPrivate == false)
    }

    /// The sync queue and each clip's syncable flag, read with SQLCipher
    /// from the core library itself.
    static func queued(_ database: URL, key: Data) throws -> (pending: Set<String>, syncable: [String: Bool]) {
        var handle: OpaquePointer?
        guard sqlite3_open_v2(database.path, &handle, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let db = handle
        else { throw Problem("Cannot open the test database.") }
        defer { sqlite3_close(db) }
        let hex = key.map { String(format: "%02x", $0) }.joined()
        guard sqlite3_exec(db, "PRAGMA key = \"x'\(hex)'\";", nil, nil, nil) == SQLITE_OK
        else { throw Problem("Cannot key the test database.") }
        func rows(_ sql: String) throws -> [(String, Int64)] {
            var statement: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &statement, nil) == SQLITE_OK else {
                throw Problem("Cannot read the test database: \(String(cString: sqlite3_errmsg(db)))")
            }
            defer { sqlite3_finalize(statement) }
            var result: [(String, Int64)] = []
            var step = sqlite3_step(statement)
            while step == SQLITE_ROW {
                result.append((String(cString: sqlite3_column_text(statement, 0)), sqlite3_column_int64(statement, 1)))
                step = sqlite3_step(statement)
            }
            guard step == SQLITE_DONE else { throw Problem("Incomplete queue query.") }
            return result
        }
        // SQLCipher, not the system SQLite, answers.
        expect(try rows("PRAGMA cipher_version").first.map { !$0.0.isEmpty } == true)
        let pending = Set(try rows("SELECT id, 0 FROM pending").map(\.0))
        let syncable = Dictionary(uniqueKeysWithValues: try rows("SELECT id, syncable FROM clips").map { ($0.0, $0.1 != 0) })
        return (pending, syncable)
    }

    /// Paging through the production `Pager`: every clip once, in order,
    /// also when the clip under the cursor is deleted between pages.
    static func paging(_ core: Core) async throws {
        let base = Int64(Date.now.timeIntervalSince1970) - 100_000
        // Pairs share a capture time, so paging also orders by insertion.
        for index in 0..<130 {
            try Bridge.native.call("capture", ["kind": "text", "text": "Paging clip \(index)", "source": "Test",
                                               "label": "Paging", "created": base + Int64(index / 2)])
        }
        func fetch(_ cursor: Clip?, _ limit: Int) async throws -> [Clip] {
            try await core.page(query: "", board: .label("Paging"), after: cursor, limit: limit)
        }
        var all = Pager()
        while all.more { try await all.load(Core.pageSize, fetch: fetch) }
        expect(all.clips.count == 130 && Set(all.clips.map(\.id)).count == 130)
        expect(all.clips.map(\.text) == (0..<130).reversed().map { "Paging clip \($0)" })
        var reloaded = Pager()
        try await reloaded.load(100, fetch: fetch)
        expect(reloaded.clips.map(\.id) == Array(all.clips.prefix(100)).map(\.id) && reloaded.more)

        // The clip under the cursor goes; "Load more" still reaches the rest.
        var shown = Pager()
        try await shown.load(100, fetch: fetch)
        guard let anchor = shown.cursor else { fatalError("No cursor after a full page") }
        expect(try await core.delete(anchor.id).isEmpty)
        while shown.more { try await shown.load(Core.pageSize, fetch: fetch) }
        expect(shown.clips.count == 130 && Set(shown.clips.map(\.id)).count == 130)
        expect(Set(shown.clips.map(\.id)) == Set(all.clips.map(\.id)))

        // Many clips of the same second, the cursor deleted after 100.
        let second = base - 1000
        for index in 0..<115 {
            try Bridge.native.call("capture", ["kind": "text", "text": "Same second \(index)", "source": "Test",
                                               "label": "Second", "created": second])
        }
        func same(_ cursor: Clip?, _ limit: Int) async throws -> [Clip] {
            try await core.page(query: "", board: .label("Second"), after: cursor, limit: limit)
        }
        var crowded = Pager()
        try await crowded.load(100, fetch: same)
        guard let cursor = crowded.cursor else { fatalError("No cursor after a full page") }
        expect(try await core.delete(cursor.id).isEmpty)
        for _ in 0..<3 where crowded.more { try await crowded.load(Core.pageSize, fetch: same) }
        let remaining = Set(try await core.page(query: "", board: .label("Second"), after: nil, limit: 200).map(\.id))
        expect(remaining.count == 114 && remaining.isSubset(of: Set(crowded.clips.map(\.id))))
        expect(Set(crowded.clips.map(\.id)).count == crowded.clips.count && !crowded.more)
        for clip in all.clips + crowded.clips where clip.id != anchor.id && clip.id != cursor.id {
            expect(try await core.delete(clip.id).isEmpty)
        }
    }

    static func previews(_ core: Core, photos: [Clip]) async throws {
        let thumbnails = Thumbnails(bridge: .native)
        for photo in photos {
            let image = try await thumbnails.image(for: photo)
            expect(max(image.width, image.height) <= ImageCapture.thumbnailSide)
        }
        // An image without a stored preview, as from another device: one is
        // made from the original once, stored, and then served from memory.
        let png = try encode(solid(width: 800, height: 1600), as: .png)
        struct Captured: Decodable { let id: String }
        let id = try Bridge.native.call("capture", ["kind": "png", "source": "Test", "data": png.base64EncodedString()],
                                 as: Captured.self).id
        guard let clip = try await core.page(query: "", board: .all, after: nil).first(where: { $0.id == id })
        else { fatalError("Missing image clip") }
        reject(.notFound) { try Bridge.native.call("thumbnail", ["id": id]) }
        let made = try await thumbnails.image(for: clip)
        expect(made.width == 256 && made.height == 512)
        try Bridge.native.call("thumbnail", ["id": id])
        expect(try await core.item(clip, mode: "original").data == png)
        // A row predates the thumbnail. A re-fetch must use the stored
        // preview even when getting the original is impossible.
        let faults = Faults()
        faults.failNext("attachment", CoreError(code: .storageUnavailable, message: "No original"))
        let stale = Thumbnails(bridge: faults.bridge)
        expect(try await stale.image(for: clip).width == 256)
        await stale.clear()
        expect(try await stale.image(for: clip).width == 256)
        // The core can make the same ID private on a duplicate capture.
        try Bridge.native.call("capture", ["kind": "png", "source": "Test", "data": png.base64EncodedString(), "private": true])
        for loader in [thumbnails, Thumbnails(bridge: .native)] {
            do {
                _ = try await loader.image(for: clip)
                fatalError("A stale card exposed a private preview")
            } catch let error as CoreError { expect(error.code == .refused) }
        }
        expect(try await core.delete(id).isEmpty)
        do {
            _ = try await stale.image(for: clip)
            fatalError("A stale card exposed a deleted preview")
        } catch let error as CoreError { expect(error.code == .notFound) }
        // A damaged original is reported, and remembered rather than fetched again.
        let damaged = try Bridge.native.call("capture", ["kind": "png", "source": "Test",
                                                  "data": Data(png.prefix(64)).base64EncodedString()],
                                      as: Captured.self).id
        guard let broken = try await core.page(query: "", board: .all, after: nil).first(where: { $0.id == damaged })
        else { fatalError("Missing damaged clip") }
        for _ in 0..<2 {
            do {
                _ = try await thumbnails.image(for: broken)
                fatalError("A damaged image cannot be previewed")
            } catch is Problem { /* Expected. */ }
        }
        let repaired = try ImageCapture.thumbnail(original: png)
        try Bridge.native.call("setThumbnail", ["id": damaged, "data": repaired.base64EncodedString()])
        await thumbnails.clear()
        expect(try await thumbnails.image(for: broken).width == 256)
        expect(try await core.delete(damaged).isEmpty)
        for photo in photos { expect(try await core.delete(photo.id).isEmpty) }
    }

    /// Rich text has both a text fallback and an independently stored
    /// attachment. Text-only modes remain usable with storage disconnected.
    static func richText(_ rig: Rig) async throws {
        struct Captured: Decodable { let id: String }
        let markup = Data("<b>example</b>".utf8)
        let id = try Bridge.native.call("capture", ["kind": "html", "source": "Test", "text": "**example**"],
                                        attachment: markup, as: Captured.self).id
        guard let clip = try await rig.core.page(query: "", board: .all, after: nil).first(where: { $0.id == id })
        else { fatalError("Missing HTML clip") }
        let full = try await rig.core.item(clip, mode: "original")
        expect(full.kind == "html" && full.text == "**example**" && full.data == markup)
        let blob = rig.database.deletingLastPathComponent().appending(path: "Images").appending(path: id)
        let offline = blob.appendingPathExtension("offline")
        try FileManager.default.moveItem(at: blob, to: offline)
        expect(try await rig.core.item(clip, mode: "plain").text == "**example**")
        expect(try await rig.core.item(clip, mode: "strip").text == "example")
        do {
            _ = try await rig.core.item(clip, mode: "original")
            fatalError("Unavailable HTML must not silently become plain text")
        } catch let error as CoreError { expect(error.code == .storageUnavailable) }
        try FileManager.default.moveItem(at: offline, to: blob)
        expect(try await rig.core.delete(id).isEmpty)
    }

    static func editing(_ core: Core) async throws {
        let text = "**Hello** from a café"
        guard let id = try await core.page(query: "", board: .all, after: nil).first(where: { $0.text == text })?.id
        else { fatalError("Missing text clip") }
        try await core.edit(id, pinned: true, label: "Examples")
        let found = try await core.page(query: "café", board: .label("Examples"), after: nil)
        expect(try await core.labels().contains("Examples") && found.count == 1 && found[0].pinned)
        try await core.edit(id, pinned: false, label: "private")
        expect(try await core.page(query: "", board: .label("private"), after: nil).map(\.id) == [id])
        expect(try await core.page(query: "", board: .private, after: nil).allSatisfy(\.isPrivate))
        reject(.refused) { try Bridge.native.call("edit", ["id": id, "pinned": true, "label": secret]) }
        reject(.invalid) { _ = try Bridge.native.attachment(id) }
        reject(.notFound) { _ = try Bridge.native.attachment(UUID().uuidString) }
        let plain = try await core.item(found[0], mode: "plain")
        let stripped = try await core.item(found[0], mode: "strip")
        expect(plain.text == text && stripped.text == "Hello from a café")
        expect(try await core.delete(id).isEmpty)
        expect(try await core.page(query: "café", board: .all, after: nil).isEmpty)
    }
}

extension Tests {
    @MainActor
    static func cleanupAfterKeep(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        try rig.outbox.enqueue(InputStream(data: Data("held".utf8)), kind: .text, source: .share)
        try Outbox.rotateGeneration(in: rig.outbox.directory)
        await model.activate()
        expect(model.waiting.held.count == 1)
        let id = model.waiting.held[0].id
        try rig.calls.reply("capture", ["class": "private", "id": "kept"])
        let manager = FileManager.default
        // Simulate transient removal failure after validation and before
        // the successful capture reply. Restore the exact encrypted file.
        let share = try rig.outbox.entries()[0]
        let hidden = share.appendingPathExtension("saved")
        let capture = rig.calls.hold("capture")
        let keep = Task { await model.keepAsPrivate([id]) }
        await capture.entered()
        try manager.moveItem(at: share, to: hidden)
        capture.release()
        await keep.value
        try manager.moveItem(at: hidden, to: share)
        expect(try model.waiting.cleanup != nil && rig.outbox.entries().count == 1)
        try rig.calls.reply("capture", ["class": "private", "duplicate": true])
        await model.retryImports()
        expect(try model.waiting.held.isEmpty && rig.outbox.entries().isEmpty)
        expect(model.waiting.kept == 0 && model.waiting.saved == 0 && model.waiting.cleanup == nil)
    }
}

extension Tests {
    @MainActor
    static func swappedShareDirectory(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let model = rig.model()
        try rig.outbox.enqueue(InputStream(data: Data("sample".utf8)), kind: .text, source: .share)
        let share = try rig.outbox.entries()[0]
        try rig.calls.reply("capture", ["class": "ordinary", "id": "sample"])
        let capture = rig.calls.hold("capture")
        let startup = Task { await model.activate() }
        await capture.entered()
        // The encrypted file passed preflight. Replace it before cleanup.
        let manager = FileManager.default
        try manager.moveItem(at: share, to: share.appendingPathExtension("saved"))
        let child = try folder(share).appending(path: "child")
        let contents = Data("preserve".utf8)
        try contents.write(to: child)
        capture.release()
        await startup.value
        expect(manager.fileExists(atPath: child.path), "Cleanup descended into a replacement directory")
        expect(try Data(contentsOf: child) == contents && model.waiting.cleanup != nil)
        expect(model.waiting.saved == 1)
    }
}
