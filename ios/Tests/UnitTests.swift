import CoreImage
import CryptoKit
import Foundation
import ImageIO
import UniformTypeIdentifiers

/// Host checks of Swift code that needs no Rust core.
extension Tests {
    static func outbox(_ root: URL) throws {
        let directory = try folder(root)
        let outbox = Outbox(directory: directory, key: SymmetricKey(size: .bits256))
        let input = Data(repeating: 0x41, count: 300 * 1024)
        try outbox.enqueue(InputStream(data: input), kind: .text, source: .share)
        let entries = try outbox.entries()
        expect(entries.count == 1)
        let url = entries[0]
        let (header, bytes) = try outbox.read(url)
        expect(header.kind == .text && bytes == input && header.version == Outbox.version)
        // Not set up yet: the share records no generation.
        expect(header.generation == nil)
        try outbox.ensureGeneration()
        let generation = try outbox.generation()
        try outbox.ensureGeneration()
        expect(try generation != nil && outbox.generation() == generation)
        try Outbox.rotateGeneration(in: directory)
        expect(try outbox.generation() != generation)

        // Headers this version cannot vouch for are refused.
        let body = Data("Synthetic".utf8)
        let base: [String: Any] = ["source": "Share Sheet", "kind": "text", "created": 1_700_000_000]
        let newer = try sealShare(in: outbox, header: base.merging(["version": Outbox.version + 1]) { $1 }, body: body)
        do {
            _ = try outbox.read(newer)
            fatalError("A share from a newer version was read")
        } catch let problem as Problem {
            expect(problem.message == "This share was saved by a newer version of Draupnir. Update Draupnir to import it.")
        }
        for header in [base.merging(["version": 1]) { $1 }, base.merging(["generation": String(repeating: "a", count: 32)]) { $1 }] {
            let refused = try sealShare(in: outbox, header: header, body: body)
            reject { _ = try outbox.read(refused) }
            try FileManager.default.removeItem(at: refused)
        }
        try FileManager.default.removeItem(at: newer)
        // Format 1 headers read, without version or generation.
        let legacy = try outbox.read(sealShare(in: outbox, header: base, body: body))
        expect(legacy.0.version == nil && legacy.0.generation == nil && legacy.1 == body)
        try outbox.discard(Set(try outbox.entries().map(Outbox.id(of:))).subtracting([Outbox.id(of: url)]))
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
        let files = try FileManager.default.contentsOfDirectory(atPath: directory.path).filter { $0 != "generation" }
        expect(files.count == 3 && files.allSatisfy { $0.hasSuffix(".share") })

        // Partial files the extension left behind are removed once they are an hour old.
        let stale = directory.appending(path: "stale.partial")
        let fresh = directory.appending(path: "fresh.partial")
        try Data([1]).write(to: stale)
        try Data([1]).write(to: fresh)
        try FileManager.default.setAttributes([.modificationDate: Date.now.addingTimeInterval(-2 * 3600)],
                                              ofItemAtPath: stale.path)
        try Outbox.removeStalePartials(in: directory)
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
        let result = await Input.enqueue([gif, text], outbox: outbox, source: .share)
        expect(result.saved == 1 && result.refusal == Input.unsupported)
        let entries = try outbox.entries()
        expect(try entries.count == 1 && outbox.read(entries[0]).0.kind == .text)
        let none = await Input.enqueue([], outbox: outbox, source: .share)
        expect(!none.committed && none.refusal != nil)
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
        let now = Date(timeIntervalSince1970: 12345)
        schedule.succeeded(at: now, more: false, retryAfter: nil)
        expect(schedule.next == now.addingTimeInterval(60))
        schedule.succeeded(at: now, more: true, retryAfter: nil)
        expect(schedule.next == now.addingTimeInterval(0.5))
        schedule.succeeded(at: now, more: false, retryAfter: nil)
        schedule.changed(at: now)
        expect(schedule.next == now.addingTimeInterval(2))
        schedule.succeeded(at: now, more: false, retryAfter: 15)
        expect(schedule.next == now.addingTimeInterval(15))
        schedule.succeeded(at: now, more: true, retryAfter: 120)
        schedule.requested(at: now)
        expect(schedule.next == now.addingTimeInterval(120))
        for wait in [30.0, 60, 120, 240, 480, 900, 900] {
            expect(schedule.failed(.offline, at: now) == .retry(now.addingTimeInterval(wait)))
        }
        expect(schedule.failed(.busy, at: now) == .retry(now.addingTimeInterval(5)))
        expect(schedule.failed(.error, at: now) == .retry(now.addingTimeInterval(900)))
        schedule.requested(at: now)
        expect(schedule.failed(.invalid, at: now) == .retry(now.addingTimeInterval(30)))
        for code: CoreError.Code in [.unauthorized, .accountMismatch, .accountKeyMismatch, .workerOutdated, .updateRequired] {
            expect(schedule.failed(code, at: now) == .stop && schedule.next == nil)
        }
        expect(!SyncSchedule.stops(.accountUnverified))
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
        expect(cache.cost == cost * 3)
        cache.insert(image, for: "d")
        expect(cache.cost == cost * 3 && cache.image("a") == nil)
        expect(cache.image("b") != nil)
        cache.insert(image, for: "e")
        // "b" was used more recently than "c".
        expect(cache.image("c") == nil && cache.image("b") != nil && cache.cost <= cache.limit)
        cache.insert(image, for: "b")
        expect(cache.cost == cost * 3)
        cache.insert(render(solid(width: 400, height: 400)), for: "large")
        expect(cache.image("large") == nil && cache.cost == cost * 3)
        for index in 0..<100 {
            cache.insert(image, for: "many\(index)")
            expect(cache.cost <= cache.limit)
        }
        cache.removeAll()
        expect(cache.cost == 0 && cache.image("many99") == nil)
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
        // A camera's EXIF thumbnail can show pixels outside the crop.
        // A Motion Photo can also carry a video after the JPEG ends.
        let original = try encode(gradient(width: 128, height: 80), as: .jpeg)
        let uncropped = Data("Synthetic uncropped content".utf8)
        let motion = Data("Synthetic motion trailer".utf8)
        var thumb = try encode(solid(width: 16, height: 16), as: .jpeg)
        thumb.insert(contentsOf: Data([255, 254, 0, UInt8(uncropped.count + 2)]) + uncropped, at: 2)
        // Little-endian TIFF. IFD0 has orientation 1, IFD1 at offset 26
        // contains JPEG compression, offset (68) and byte count tags.
        var exif = Data("Exif\0\0II".utf8)
        exif += Data([42,0,8,0,0,0, 1,0, 18,1,3,0,1,0,0,0,1,0,0,0, 26,0,0,0,
                      3,0, 3,1,3,0,1,0,0,0,6,0,0,0, 1,2,4,0,1,0,0,0,68,0,0,0,
                      2,2,4,0,1,0,0,0])
        exif += withUnsafeBytes(of: UInt32(thumb.count).littleEndian) { Data($0) }
        exif += Data(count: 4) + thumb
        let length = withUnsafeBytes(of: UInt16(exif.count + 2).bigEndian) { Data($0) }
        var photo = original
        photo.insert(contentsOf: Data([255, 225]) + length + exif, at: 2)
        photo += motion
        let still = try ImageCapture.prepare(photo) { _ in "" }
        let leaked = [uncropped, motion].map { still.data.contains($0) || still.thumbnail.contains($0) }
        expect(leaked == [false, false], "Embedded thumbnail and trailer leaks: \(leaked)")
        expect(still.data.suffix(2) == Data([255, 217]))
        expect(try ImageCapture.prepare(original) { _ in "" }.data == still.data)

        let marker = "Fictional Lane"
        let tagged = try encode(gradient(width: 128, height: 80), as: .jpeg, properties: [
            kCGImagePropertyIPTCDictionary: [kCGImagePropertyIPTCCity: marker, kCGImagePropertyIPTCSubLocation: marker],
            kCGImagePropertyOrientation: 6
        ])
        expect(!facts(tagged).located && tagged.contains(Data(marker.utf8)))
        let scrubbed = try ImageCapture.prepare(tagged) { _ in "" }
        expect(!scrubbed.data.contains(Data(marker.utf8)), "IPTC location survived")
        expect(facts(scrubbed.data).width == 80 && facts(scrubbed.data).height == 128)

        let xmp = Data(("http://ns.adobe.com/xap/1.0/\0"
            + "<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'>"
            + "<rdf:Description xmlns:photoshop='http://ns.adobe.com/photoshop/1.0/' photoshop:City='Fictional Lane'/>"
            + "</rdf:RDF></x:xmpmeta>").utf8)
        var xmpOnly = try encode(gradient(width: 120, height: 80), as: .jpeg)
        let size = UInt16(xmp.count + 2).bigEndian
        xmpOnly.insert(contentsOf: Data([255, 225]) + withUnsafeBytes(of: size) { Data($0) } + xmp, at: 2)
        let annotated = try encode(solid(width: 48, height: 48), as: .png, properties: [
            kCGImagePropertyPNGDictionary: [kCGImagePropertyPNGDescription: marker]
        ])
        // Synthetic 2 × 2 lossless WebP with an XMP chunk.
        let webp = Data(base64Encoded: "UklGRpAAAABXRUJQVlA4WAoAAAAEAAAAAQAAAQAAVlA4TCwAAAAvAUAAAB9AkG0b2naiE2TbhrZd6ATZtqFtN/r8x/+qbbYBmbRtqO2uRfQ/PlhNUCA+AAAAPHg6eG1wbWV0YSB4bWxuczp4PSJhZG9iZTpuczptZXRhLyI+RmljdGlvbmFsIExhbmU8L3g6eG1wbWV0YT4=")!
        for input in [xmpOnly, annotated, webp] {
            expect(input.contains(Data(marker.utf8)))
            let output = try ImageCapture.prepare(input) { _ in "" }
            expect(!output.data.contains(Data(marker.utf8)) && !output.thumbnail.contains(Data(marker.utf8)))
        }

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

        // Rotation is baked into the raster. No source metadata survives.
        let jpeg = try encode(gradient(width: 640, height: 480), as: .jpeg, properties: [
            kCGImagePropertyGPSDictionary: location, kCGImagePropertyOrientation: 6,
            kCGImagePropertyExifDictionary: [kCGImagePropertyExifDateTimeOriginal: "2026:01:02 03:04:05"],
            kCGImagePropertyIPTCDictionary: [kCGImagePropertyIPTCCity: "Synthetic City"]
        ])
        expect(facts(jpeg).located && properties(jpeg)[kCGImagePropertyIPTCDictionary] != nil)
        let stripped = try ImageCapture.prepare(jpeg) { _ in "" }
        expect(stripped.kind == "jpeg" && stripped.data != jpeg)
        checkStored(stripped)
        expect(facts(stripped.data).width == 480 && facts(stripped.data).height == 640)
        let kept = properties(stripped.data)
        expect((kept[kCGImagePropertyOrientation] as? Int ?? 1) == 1)
        expect(!stripped.data.contains(Data("2026:01:02 03:04:05".utf8)) && kept[kCGImagePropertyIPTCDictionary] == nil)
        let plain = try encode(gradient(width: 64, height: 48), as: .jpeg)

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

        // Text recognition that fails keeps the image without text; the
        // import keeps such images private (BridgeTests.neverSynced).
        let unchecked = try ImageCapture.prepare(plain) { _ in throw Problem("Vision failed") }
        expect(unchecked.text == nil && !unchecked.data.isEmpty)
        let checked = try ImageCapture.prepare(plain) { _ in "Hello" }
        expect(checked.text == "Hello")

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
}
