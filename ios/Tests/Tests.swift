import CoreImage
import CryptoKit
import Foundation
import ImageIO
import SQLite3
import UniformTypeIdentifiers

@main
struct Tests {
    /// Like `precondition`, but evaluated eagerly, so conditions may `try` and `await`.
    static func expect(_ condition: Bool, _ message: @autoclosure () -> String = "",
                       file: StaticString = #fileID, line: UInt = #line) {
        if !condition { fatalError(message(), file: file, line: line) }
    }

    static func reject(_ action: () throws -> Void) {
        do {
            try action()
            fatalError("Expected data to be rejected")
        } catch { /* The rejection is the test assertion. */ }
    }

    /// The core fails with exactly this code.
    static func reject(_ code: CoreError.Code, _ action: () throws -> Void) {
        do {
            try action()
            fatalError("Expected the core to fail with \(code.rawValue)")
        } catch let error as CoreError {
            expect(error.code == code, "Expected \(code.rawValue), got \(error.code.rawValue)")
        } catch { fatalError("Expected a core failure, got \(error)") }
    }

    static func main() async throws {
        let directory = URL(filePath: CommandLine.arguments[1], directoryHint: .isDirectory)
        try outbox(directory.appending(path: "outbox"))
        try await input(directory.appending(path: "input"))
        try pairing()
        schedule()
        cache()
        try images()
        try await refresh()
        try await integration(directory.appending(path: "integration"))
        print("Draupnir iOS outbox, share, image, pairing, sync policy, preview and Rust bridge checks passed")
    }

    static func folder(_ url: URL) throws -> URL {
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: false)
        return url
    }

    static func outbox(_ root: URL) throws {
        let directory = try folder(root)
        let outbox = Outbox(directory: directory, key: SymmetricKey(size: .bits256))
        let input = Data(repeating: 0x41, count: 300 * 1024)
        try outbox.enqueue(InputStream(data: input), kind: .text, source: .share)
        let entries = try outbox.entries()
        expect(entries.count == 1)
        let url = entries[0]
        let (header, bytes) = try outbox.read(url)
        expect(header.kind == .text && bytes == input)
        let encrypted = try Data(contentsOf: url)
        expect(!encrypted.contains(input.prefix(50)))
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
        // A 48 MP JPEG can exceed the 25 MiB a stored image keeps, so shares may be larger.
        try outbox.enqueue(InputStream(data: Data(count: 64*1024*1024)), kind: .image, source: .share)
        reject { try outbox.enqueue(InputStream(data: Data(count: 64*1024*1024+1)), kind: .image, source: .share) }
        let files = try FileManager.default.contentsOfDirectory(atPath: directory.path)
        expect(files.count == 3 && files.allSatisfy { $0.hasSuffix(".share") })

        // Partial files the extension left behind are removed once they are an hour old.
        let stale = directory.appending(path: "stale.partial")
        let fresh = directory.appending(path: "fresh.partial")
        try Data([1]).write(to: stale)
        try Data([1]).write(to: fresh)
        try FileManager.default.setAttributes([.modificationDate: Date.now.addingTimeInterval(-2 * 3600)],
                                              ofItemAtPath: stale.path)
        expect(try outbox.removeStalePartials() == 1)
        expect(!FileManager.default.fileExists(atPath: stale.path))
        expect(try FileManager.default.fileExists(atPath: fresh.path) && outbox.entries().count == 3)
    }

    // MARK: Share extension input

    @MainActor
    static func input(_ root: URL) async throws {
        expect(try Input.imageType(in: [.heic, .jpeg]) == .heic)
        expect(try Input.imageType(in: [.gif, .png]) == .png)
        expect(try Input.imageType(in: [.plainText]) == nil)
        expect(try Input.imageType(in: [.url, .plainText]) == nil)
        for refused: UTType in [.gif, .svg, UTType("public.camera-raw-image")!] {
            reject { _ = try Input.imageType(in: [refused]) }
        }
        // The extension refuses a GIF before saving anything, and keeps the rest of the share.
        let outbox = Outbox(directory: try folder(root), key: SymmetricKey(size: .bits256))
        let gif = NSItemProvider()
        let gifData = try encode(solid(width: 8, height: 8), as: .gif)
        gif.registerDataRepresentation(for: .gif) { completion in
            completion(gifData, nil)
            return nil
        }
        let text = NSItemProvider(object: "Shared alongside a GIF" as NSString)
        let (saved, refusal) = await Input.enqueue([gif, text], outbox: outbox, source: .share)
        expect(saved == 1 && refusal == Input.unsupported)
        let entries = try outbox.entries()
        expect(try entries.count == 1 && outbox.read(entries[0]).0.kind == .text)
        let (none, limit) = await Input.enqueue([], outbox: outbox, source: .share)
        expect(none == 0 && limit != nil)
    }

    // MARK: Pairing

    static func randomKey() -> String {
        SymmetricKey(size: .bits256).withUnsafeBytes { Data($0).base64EncodedString() }
    }

    static func json(_ object: [String: String]) throws -> String {
        String(decoding: try JSONEncoder().encode(object), as: UTF8.self)
    }

    static func pairing() throws {
        // A one-time pairing code, as the desktop shows it.
        var code = ["url": "https://sync.example.org:8443/", "root": randomKey(), "ticket": randomKey()]
        let data = try JSONEncoder().encode(code)
        let context = CIContext(options: [.useSoftwareRenderer: true])
        guard let qr = CIFilter(name: "CIQRCodeGenerator", parameters: ["inputMessage": data])?.outputImage,
              let scanner = CIDetector(ofType: CIDetectorTypeQRCode, context: context),
              let scanned = (scanner.features(in: qr.transformed(by: CGAffineTransform(scaleX: 8, y: 8))).first as? CIQRCodeFeature)?.messageString
        else { throw Problem("Failed to scan synthetic pairing QR.") }
        expect(Data(scanned.utf8) == data)
        let verified = try Pairing(scanned)
        expect(verified.endpoint == "https://sync.example.org:8443")
        let reencoded = try JSONSerialization.jsonObject(with: Data(verified.config.utf8)) as? [String: String]
        expect(reencoded == code)
        for value in ["http://localhost", "https://domain@another.org", "https://example.org/a", "https://example.org?x",
                      "https://example.org#other", "https://.org:65536", "https://example.org\\@another.org"] {
            code["url"] = value
            reject { _ = try Pairing(json(code)) }
        }
        code["url"] = verified.endpoint
        for field in ["root", "ticket"] {
            var broken = code
            broken[field] = "invalid"
            reject { _ = try Pairing(json(broken)) }
        }
        var extra = code
        extra["token"] = randomKey()
        reject { _ = try Pairing(json(extra)) }
        var missing = code
        missing["ticket"] = nil
        reject { _ = try Pairing(json(missing)) }
        reject { _ = try Pairing("not a pairing code") }

        // A full configuration, as stored after joining or kept as a recovery copy.
        var config = ["url": verified.endpoint, "root": randomKey(), "token": randomKey(),
                      "deviceId": UUID().uuidString.lowercased()]
        expect(try Pairing(json(config)).endpoint == verified.endpoint)
        config["deviceId"] = UUID().uuidString
        expect(try Pairing(json(config)).endpoint == verified.endpoint)
        for field in ["root", "token", "deviceId"] {
            var broken = config
            broken[field] = "invalid"
            reject { _ = try Pairing(json(broken)) }
        }
    }

    // MARK: Sync policy

    static func schedule() {
        func failure(_ reply: String) throws -> CoreError? { try CoreError(reply: Data(reply.utf8)) }
        expect(try! failure(#"{"ok":true,"more":false}"#) == nil)
        expect(try! failure(#"{"ok":false,"error":"Another account.","code":"account_mismatch"}"#)
                     == CoreError(code: .accountMismatch, message: "Another account."))
        expect(try! failure(#"{"ok":false,"error":"x","code":"something_new"}"#)?.code == .error)
        expect(try! failure(#"{"ok":false,"error":"x"}"#)?.code == .error)

        var schedule = SyncSchedule()
        expect(schedule.succeeded(more: false, retryAfter: nil) == SyncSchedule.interval)
        expect(schedule.succeeded(more: true, retryAfter: nil) == SyncSchedule.more)
        expect(schedule.succeeded(more: true, retryAfter: 120) == 120)
        // Ordinary failures back off from 30 s to 15 minutes.
        for wait in [30.0, 60, 120, 240, 480, 900, 900] {
            expect(schedule.failed(.offline) == .after(wait))
        }
        expect(schedule.backingOff)
        // Another sync running is no reason to back off further or to say anything.
        expect(schedule.failed(.busy) == .after(SyncSchedule.busy))
        expect(schedule.failed(.error) == .after(900))
        expect(SyncSchedule.message(for: CoreError(code: .busy, message: "Sync is already running.")) == nil)
        // The user asking resets the backoff.
        schedule.reset()
        expect(!schedule.backingOff && schedule.failed(.storageUnavailable) == .after(30))
        // Revoked, another account or broken settings: stop until the user acts.
        for code: CoreError.Code in [.unauthorized, .accountMismatch, .invalid] {
            schedule.reset()
            expect(schedule.failed(code) == .stop && schedule.stopped == code)
            expect(SyncSchedule.message(for: CoreError(code: code, message: "core"))?.contains("Forget the pairing") == true)
        }
        _ = schedule.succeeded(more: false, retryAfter: nil)
        expect(schedule.stopped == nil)
        expect(SyncSchedule.message(for: CoreError(code: .offline, message: "Could not reach the sync relay."))
                     == "Could not reach the sync relay.")
        expect(SyncSchedule.code(of: Problem("Keychain")) == .error)
    }

    // MARK: Previews

    static func cache() {
        let image = render(solid(width: 100, height: 100))
        let cost = PreviewCache.cost(of: image)
        var cache = PreviewCache(limit: cost * 3)
        for id in ["a", "b", "c"] { cache.insert(image, for: id) }
        expect(cache.count == 3 && cache.cost == cost * 3)
        cache.insert(image, for: "d")
        expect(cache.count == 3 && cache.image("a") == nil)
        expect(cache.image("b") != nil)
        cache.insert(image, for: "e")
        // "b" was used more recently than "c".
        expect(cache.image("c") == nil && cache.image("b") != nil && cache.cost <= cache.limit)
        cache.insert(image, for: "b")
        expect(cache.count == 3 && cache.cost == cost * 3)
        cache.insert(render(solid(width: 400, height: 400)), for: "large")
        expect(cache.image("large") == nil && cache.count == 3)
        for index in 0..<100 {
            cache.insert(image, for: "many\(index)")
            expect(cache.cost <= cache.limit && cache.count <= 3)
        }
        cache.removeAll()
        expect(cache.count == 0 && cache.cost == 0)
    }

    // MARK: Images

    static let context = CIContext(options: [.useSoftwareRenderer: true])
    static let sRGB = CGColorSpace(name: CGColorSpace.sRGB)!

    static func solid(width: Int, height: Int) -> CIImage {
        CIImage(color: .blue).cropped(to: CGRect(x: 0, y: 0, width: width, height: height))
    }

    static func gradient(width: Int, height: Int) -> CIImage {
        CIFilter(name: "CILinearGradient", parameters: [
            "inputPoint0": CIVector(x: 0, y: 0), "inputColor0": CIColor.red,
            "inputPoint1": CIVector(x: CGFloat(width), y: CGFloat(height)), "inputColor1": CIColor.blue
        ])!.outputImage!.cropped(to: CGRect(x: 0, y: 0, width: width, height: height))
    }

    /// Every pixel random, the worst case for image compression. (Core
    /// Image's random generator repeats a small tile, which compresses well.)
    static func noise(width: Int, height: Int) -> CGImage {
        var bytes = [UInt8](repeating: 0, count: width * height * 4)
        var generator = SystemRandomNumberGenerator()
        bytes.withUnsafeMutableBytes { buffer in
            for index in stride(from: 0, to: buffer.count, by: 8) {
                buffer.storeBytes(of: generator.next() as UInt64, toByteOffset: index, as: UInt64.self)
            }
        }
        let provider = CGDataProvider(data: Data(bytes) as CFData)!
        return CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: width * 4,
                       space: sRGB, bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.noneSkipLast.rawValue),
                       provider: provider, decode: nil, shouldInterpolate: false, intent: .defaultIntent)!
    }

    static func render(_ image: CIImage) -> CGImage {
        context.createCGImage(image, from: image.extent, format: .RGBA8, colorSpace: sRGB)!
    }

    static func encode(_ image: CIImage, as type: UTType, properties: [CFString: Any] = [:]) throws -> Data {
        try encode(render(image), as: type, properties: properties)
    }

    static func encode(_ image: CGImage, as type: UTType, properties: [CFString: Any] = [:]) throws -> Data {
        let output = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(output, type.identifier as CFString, 1, nil)
        else { throw Problem("Cannot encode \(type.identifier)") }
        CGImageDestinationAddImage(destination, image, properties as CFDictionary)
        guard CGImageDestinationFinalize(destination) else { throw Problem("Cannot encode \(type.identifier)") }
        return output as Data
    }

    static var location: [CFString: Any] { [
        kCGImagePropertyGPSLatitude: 55.6761, kCGImagePropertyGPSLatitudeRef: "N",
        kCGImagePropertyGPSLongitude: 12.5683, kCGImagePropertyGPSLongitudeRef: "E"
    ] }

    struct Facts {
        let type: String
        let width: Int
        let height: Int
        let located: Bool
    }

    static func properties(_ data: Data) -> [CFString: Any] {
        let source = CGImageSourceCreateWithData(data as CFData, nil)!
        return CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as! [CFString: Any]
    }

    static func facts(_ data: Data) -> Facts {
        let source = CGImageSourceCreateWithData(data as CFData, nil)!
        let properties = Self.properties(data)
        let metadata = CGImageSourceCopyMetadataAtIndex(source, 0, nil)
        let tagged = metadata.map {
            CGImageMetadataCopyTagMatchingImageProperty($0, kCGImagePropertyGPSDictionary, kCGImagePropertyGPSLatitude) != nil
        } ?? false
        return Facts(type: CGImageSourceGetType(source)! as String,
                     width: properties[kCGImagePropertyPixelWidth] as! Int,
                     height: properties[kCGImagePropertyPixelHeight] as! Int,
                     located: properties[kCGImagePropertyGPSDictionary] != nil || tagged)
    }

    /// The decoded pixels of an image.
    static func pixels(_ data: Data) -> Data {
        let source = CGImageSourceCreateWithData(data as CFData, nil)!
        return CGImageSourceCreateImageAtIndex(source, 0, nil)!.dataProvider!.data! as Data
    }

    static func checkStored(_ prepared: ImageCapture.Prepared) {
        let stored = facts(prepared.data)
        expect(prepared.data.count <= ImageCapture.maxBytes)
        expect(stored.width * stored.height <= ImageCapture.maxPixels)
        expect(!stored.located)
        let preview = facts(prepared.thumbnail)
        expect(prepared.thumbnail.count <= ImageCapture.thumbnailBytes)
        expect(max(preview.width, preview.height) <= ImageCapture.thumbnailSide)
        expect(["public.png", "public.jpeg"].contains(preview.type))
    }

    static func images() throws {
        // HEIC becomes an upright JPEG without location.
        let heic = try encode(gradient(width: 400, height: 200), as: .heic, properties: [
            kCGImagePropertyGPSDictionary: location, kCGImagePropertyOrientation: 6
        ])
        expect(facts(heic).located && facts(heic).type == UTType.heic.identifier)
        var recognised: [Int] = []
        let converted = try ImageCapture.prepare(heic) { image in
            recognised.append(max(image.width, image.height))
            return ""
        }
        expect(converted.kind == "jpeg" && facts(converted.data).type == UTType.jpeg.identifier)
        expect(facts(converted.data).width == 200 && facts(converted.data).height == 400)
        expect(recognised == [400] && converted.text == "")
        checkStored(converted)

        // A JPEG loses its location and other metadata without being
        // re-encoded: its pixels and orientation stay as they were.
        let jpeg = try encode(gradient(width: 640, height: 480), as: .jpeg, properties: [
            kCGImagePropertyGPSDictionary: location, kCGImagePropertyOrientation: 6,
            kCGImagePropertyExifDictionary: [kCGImagePropertyExifDateTimeOriginal: "2026:01:02 03:04:05"],
            kCGImagePropertyIPTCDictionary: [kCGImagePropertyIPTCCity: "Synthetic City"]
        ])
        expect(facts(jpeg).located && properties(jpeg)[kCGImagePropertyIPTCDictionary] != nil)
        let stripped = try ImageCapture.prepare(jpeg) { _ in "" }
        expect(stripped.kind == "jpeg" && stripped.data != jpeg)
        checkStored(stripped)
        expect(pixels(stripped.data) == pixels(jpeg))
        let kept = properties(stripped.data)
        expect(kept[kCGImagePropertyOrientation] as? Int == 6)
        expect(kept[kCGImagePropertyExifDictionary] == nil && kept[kCGImagePropertyIPTCDictionary] == nil)
        let plain = try encode(gradient(width: 64, height: 48), as: .jpeg)
        expect(try ImageCapture.prepare(plain) { _ in "" }.data == plain)

        // A picture with location is re-encoded as PNG without it.
        let png = try encode(gradient(width: 300, height: 300), as: .png, properties: [kCGImagePropertyGPSDictionary: location])
        expect(facts(png).located)
        let cleaned = try ImageCapture.prepare(png) { _ in "" }
        expect(cleaned.kind == "png")
        checkStored(cleaned)

        // A noisy PNG too large to keep falls back to JPEG instead of being refused.
        let noisy = try encode(noise(width: 4032, height: 3024), as: .png)
        expect(noisy.count > ImageCapture.maxBytes && noisy.count <= Outbox.Kind.image.limit)
        let fallback = try ImageCapture.prepare(noisy) { _ in "" }
        expect(fallback.kind == "jpeg")
        checkStored(fallback)

        // GIF is refused, in the app as in the extension.
        reject { _ = try ImageCapture.prepare(encode(solid(width: 8, height: 8), as: .gif)) { _ in "" } }
        reject { _ = try ImageCapture.prepare(Data(png.prefix(12))) { _ in "" } }

        // Text recognition that fails keeps the image, as private.
        let unchecked = try ImageCapture.prepare(plain) { _ in throw Problem("Vision failed") }
        expect(unchecked.text == nil && unchecked.fields["private"] as? Bool == true && unchecked.fields["ocr"] == nil)
        let checked = try ImageCapture.prepare(plain) { _ in "Hello" }
        expect(checked.fields["ocr"] as? String == "Hello" && checked.fields["private"] == nil)

        // Previews of tall desktop screenshots work (no 16,384 px or 24 MP limit).
        let tall = try encode(solid(width: 1440, height: 20000), as: .png)
        let preview = try ImageCapture.preview(ImageCapture.thumbnail(original: tall))
        expect(preview.height == 512 && preview.width < 512)
        // A stored preview larger than a preview may be is not decoded.
        reject { _ = try ImageCapture.preview(encode(solid(width: 600, height: 600), as: .png)) }
    }

    // MARK: Background refresh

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
                expect(operations == expected)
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
                    expect(change != "expire")
                } catch is CancellationError { expect(change == "expire") }
                expect(drained)
            }
            try await job.value
        }
    }

    // MARK: Through the Rust bridge

    static func integration(_ root: URL) async throws {
        let directory = try folder(root)
        let core = Core()
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        expect(try await core.open(directory: directory, key: key).isEmpty)
        try codes()
        let outbox = Outbox(directory: try folder(root.appending(path: "outbox")), key: SymmetricKey(size: .bits256))
        let kept = try await migration(core, outbox)
        let photos = try await shares(core, outbox)
        try await neverSynced(core, database: directory.appending(path: "history.db"), key: key,
                              kept: kept, ordinary: photos)
        try await paging(core)
        try await previews(core, photos: photos)
        try await editing(core, outbox)
        let maintained = try await core.maintain()
        expect(maintained.problems.isEmpty && !maintained.more)
    }

    /// The core's stable codes arrive in `CoreError`.
    static func codes() throws {
        reject(.invalid) { try Bridge.call("nonsense") }
        reject(.invalid) { try Bridge.call("list", ["before": ["id": "x"]]) }
        reject(.invalidPairing) { try Bridge.call("join", ["config": "{}"]) }
        reject(.invalid) { try Bridge.call("sync", ["config": "not a configuration"]) }
        reject(.invalid) { try Bridge.call("maintain") }
        reject(.notFound) { try Bridge.call("thumbnail", ["id": UUID().uuidString]) }
        // Forgetting works without a relay and while nothing is paired.
        try Bridge.call("forgetAccount")
    }

    static let secret = "-----BEGIN PRIVATE KEY-----\nMIIsynthetic\n-----END PRIVATE KEY-----"

    /// Earlier versions kept potential secrets back in the outbox. They are
    /// imported as private clips now; nothing is dropped. Returns their IDs.
    static func migration(_ core: Core, _ outbox: Outbox) async throws -> [String] {
        let text = "**Hello** from a café"
        try outbox.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: .paste)
        let ordinary = try outbox.entries()[0]
        let stored = try Data(contentsOf: ordinary)
        try outbox.enqueue(InputStream(data: Data(secret.utf8)), kind: .text, source: .share)
        let report = try await core.drain(outbox)
        expect(report.saved == 1 && report.kept == 1 && report.failed.isEmpty && report.cleanup == nil)
        expect(try outbox.entries().isEmpty)
        // A share captured before its file could be removed is not captured twice.
        try stored.write(to: ordinary)
        let replay = try await core.drain(outbox)
        expect(try replay.saved == 1 && replay.failed.isEmpty && outbox.entries().isEmpty)
        let all = try await core.page(query: "", board: "all", after: nil)
        expect(all.filter { $0.text == text }.count == 1)
        let hidden = try await core.page(query: "", board: "private", after: nil)
        expect(hidden.count == 1 && hidden[0].isPrivate && hidden[0].masked.hasPrefix("••••••"))
        expect(!hidden[0].masked.contains("PRIVATE"))
        // Searches never show possible secrets.
        expect(try await core.page(query: "PRIVATE", board: "all", after: nil).isEmpty)
        return hidden.map(\.id)
    }

    /// Photos through the whole share path: outbox, conversion, text
    /// recognition and capture. Returns the stored clips.
    static func shares(_ core: Core, _ outbox: Outbox) async throws -> [Clip] {
        // The default 24 MP photo of current iPhones, which earlier versions refused.
        let large = try encode(gradient(width: 5712, height: 4284), as: .jpeg)
        expect(facts(large).width * facts(large).height > ImageCapture.maxPixels)
        // A noisy 12 MP camera photo, which earlier versions turned into a PNG over 25 MiB.
        let noisy = try encode(noise(width: 4032, height: 3024), as: .heic)
        for photo in [large, noisy] {
            try outbox.enqueue(InputStream(data: photo), kind: .image, source: .share)
        }
        let report = try await core.drain(outbox)
        expect(report.failed.isEmpty && report.saved + report.kept == 2, "\(report)")
        expect(try outbox.entries().isEmpty)
        let photos = try await core.page(query: "", board: "all", after: nil, limit: 2)
        expect(photos.count == 2 && photos.allSatisfy { $0.kind == "jpeg" && $0.isImage && $0.hasThumbnail })
        for photo in photos {
            guard let data = try await core.item(photo.id, mode: "original").data else { fatalError("Missing image") }
            expect(data.count <= ImageCapture.maxBytes)
            let stored = facts(data)
            expect(stored.type == UTType.jpeg.identifier && stored.width * stored.height <= ImageCapture.maxPixels)
            expect(max(stored.width, stored.height) == 5656 || (stored.width == 4032 && stored.height == 3024))
        }
        return photos
    }

    /// Private clips never enter the sync queue; the core enforces it.
    /// Checked in the encrypted database itself, since no relay is reachable here.
    static func neverSynced(_ core: Core, database: URL, key: Data, kept: [String], ordinary: [Clip]) async throws {
        // An image whose text could not be checked arrives as a private clip.
        let unchecked = try ImageCapture.prepare(encode(gradient(width: 64, height: 48), as: .jpeg)) { _ in
            throw Problem("Vision failed")
        }
        var fields = unchecked.fields
        fields["source"] = "Share Sheet"
        struct Captured: Decodable { let id: String; let `class`: String }
        let image = try Bridge.call("capture", fields, as: Captured.self)
        expect(image.class == "private")
        let hidden = kept + [image.id]
        let queue = try queued(database, key: key)
        for id in hidden { expect(queue.syncable[id] == false && !queue.pending.contains(id)) }
        // Positive control: ordinary shares are queued for the relay.
        for clip in ordinary { expect(queue.syncable[clip.id] == true && queue.pending.contains(clip.id)) }
        // "Not a secret" makes it ordinary history that syncs.
        try await core.declassify(image.id)
        let after = try queued(database, key: key)
        expect(after.syncable[image.id] == true && after.pending.contains(image.id))
        for id in kept { expect(!after.pending.contains(id)) }
        let listed = try await core.page(query: "", board: "all", after: nil).first { $0.id == image.id }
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
            while sqlite3_step(statement) == SQLITE_ROW {
                result.append((String(cString: sqlite3_column_text(statement, 0)), sqlite3_column_int64(statement, 1)))
            }
            return result
        }
        // SQLCipher, not the system SQLite, answers.
        expect(try rows("PRAGMA cipher_version").first.map { !$0.0.isEmpty } == true)
        let pending = Set(try rows("SELECT id, 0 FROM pending").map(\.0))
        let syncable = Dictionary(uniqueKeysWithValues: try rows("SELECT id, syncable FROM clips").map { ($0.0, $0.1 != 0) })
        return (pending, syncable)
    }

    /// Keyset pages never repeat a clip, even when a page's anchor is deleted.
    static func paging(_ core: Core) async throws {
        let base = Int64(Date.now.timeIntervalSince1970) - 100_000
        // Pairs share a capture time, so paging also orders by insertion.
        for index in 0..<130 {
            try Bridge.call("capture", ["kind": "text", "text": "Paging clip \(index)", "source": "Test",
                                        "label": "Paging", "created": base + Int64(index / 2)])
        }
        var all: [Clip] = []
        var page = try await core.page(query: "", board: "Paging", after: nil)
        while !page.isEmpty {
            all = all.appending(page: page)
            page = try await core.page(query: "", board: "Paging", after: page.last)
        }
        expect(all.count == 130 && Set(all.map(\.id)).count == 130)
        expect(all.map(\.text) == (0..<130).reversed().map { "Paging clip \($0)" })
        let reloaded = try await core.reload(query: "", board: "Paging", count: 100)
        expect(reloaded.map(\.id) == Array(all.prefix(100)).map(\.id))
        expect(try await core.reload(query: "", board: "Paging", count: 500).count == 130)

        var shown = try await core.page(query: "", board: "Paging", after: nil)
        let anchor = shown[shown.count - 1]
        _ = try await core.delete(anchor.id)
        var next = try await core.page(query: "", board: "Paging", after: anchor)
        expect(next.contains { shown.map(\.id).contains($0.id) }, "The deleted anchor's sibling repeats")
        while !next.isEmpty {
            shown = shown.appending(page: next)
            next = try await core.page(query: "", board: "Paging", after: next.last)
        }
        expect(shown.count == 130 && Set(shown.map(\.id)).count == 130)
        expect(Set(shown.map(\.id)) == Set(all.map(\.id)))
        for clip in shown where clip.id != anchor.id { _ = try await core.delete(clip.id) }
    }

    static func previews(_ core: Core, photos: [Clip]) async throws {
        let thumbnails = Thumbnails()
        for photo in photos {
            let image = try await thumbnails.image(for: photo)
            expect(max(image.width, image.height) <= ImageCapture.thumbnailSide)
        }
        // An image without a stored preview, as from another device: one is
        // made from the original once, stored, and then served from memory.
        let png = try encode(solid(width: 800, height: 1600), as: .png)
        struct Captured: Decodable { let id: String }
        let id = try Bridge.call("capture", ["kind": "png", "source": "Test", "data": png.base64EncodedString()],
                                 as: Captured.self).id
        guard let clip = try await core.page(query: "", board: "all", after: nil).first(where: { $0.id == id })
        else { fatalError("Missing image clip") }
        expect(!clip.hasThumbnail)
        let made = try await thumbnails.image(for: clip)
        expect(made.width == 256 && made.height == 512)
        expect(try await core.page(query: "", board: "all", after: nil).first { $0.id == id }?.hasThumbnail == true)
        expect(try await core.item(id, mode: "original").data == png)
        _ = try await core.delete(id)
        let cached = try await thumbnails.image(for: clip)
        expect(cached.width == 256)
        // A damaged original is reported, and remembered rather than fetched again.
        let damaged = try Bridge.call("capture", ["kind": "png", "source": "Test",
                                                  "data": Data(png.prefix(64)).base64EncodedString()],
                                      as: Captured.self).id
        guard let broken = try await core.page(query: "", board: "all", after: nil).first(where: { $0.id == damaged })
        else { fatalError("Missing damaged clip") }
        for _ in 0..<2 {
            do {
                _ = try await thumbnails.image(for: broken)
                fatalError("A damaged image cannot be previewed")
            } catch is Problem { /* Expected. */ }
        }
        _ = try await core.delete(damaged)
        for photo in photos { _ = try await core.delete(photo.id) }
    }

    static func editing(_ core: Core, _ outbox: Outbox) async throws {
        let text = "**Hello** from a café"
        guard let id = try await core.page(query: "", board: "all", after: nil).first(where: { $0.text == text })?.id
        else { fatalError("Missing text clip") }
        try await core.edit(id, pinned: true, label: "Examples")
        let found = try await core.page(query: "café", board: "Examples", after: nil)
        expect(try await core.labels().contains("Examples") && found.count == 1 && found[0].pinned)
        reject(.invalid) { try Bridge.call("edit", ["id": id, "pinned": true, "label": "Private"]) }
        let plain = try await core.item(id, mode: "plain")
        let stripped = try await core.item(id, mode: "strip")
        expect(plain.text == text && stripped.text == "Hello from a café")
        expect(try await core.delete(id).isEmpty)
        expect(try await core.page(query: "café", board: "all", after: nil).isEmpty)
    }
}
