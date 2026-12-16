import CryptoKit
import Foundation
import ImageIO
import UniformTypeIdentifiers

extension Tests {
    static func animation() throws -> Data {
        let data = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(data, UTType.png.identifier as CFString, 2, nil)
        else { throw Problem("Cannot create animated PNG.") }
        for image in [gradient(width: 8, height: 8), solid(width: 8, height: 8)] {
            CGImageDestinationAddImage(destination, render(image), nil)
        }
        guard CGImageDestinationFinalize(destination) else { throw Problem("Cannot finish animated PNG.") }
        return data as Data
    }

    @MainActor
    static func providers(_ root: URL) async throws {
        let outbox = Outbox(directory: try folder(root), key: SymmetricKey(size: .bits256))
        try outbox.ensureGeneration()
        let original = try outbox.generation()
        let image = try encode(solid(width: 8, height: 8), as: .jpeg)
        let animated = try animation()
        expect(CGImageSourceGetCount(CGImageSourceCreateWithData(animated as CFData, nil)!) == 2)
        let webp = Data("RIFF".utf8) + Data([22,0,0,0]) + Data("WEBPVP8X".utf8)
            + Data([10,0,0,0,2,0,0,0,0,0,0,0,0,0])
        let gif = try encode(solid(width: 8, height: 8), as: .gif)
        func file(_ bytes: Data, _ type: UTType, rotate: Bool = false) throws -> NSItemProvider {
            let url = root.appending(path: UUID().uuidString)
            try bytes.write(to: url)
            let provider = NSItemProvider()
            provider.registerFileRepresentation(for: type, openInPlace: true) { completion in
                do {
                    if rotate { try Outbox.rotateGeneration(in: outbox.directory) }
                    completion(url, true, nil)
                } catch { completion(nil, false, error) }
                return nil
            }
            return provider
        }
        let large = Data(repeating: 65, count: Outbox.Kind.text.limit + 1)
        let batch = try [file(image, .jpeg, rotate: true), file(gif, .jpeg), file(animated, .png), file(webp, .webP),
                         file(large, .utf8PlainText), file(Data("café".utf8), .utf8PlainText)]
        let result = await Input.enqueue(batch, outbox: outbox, source: .share)
        expect(result.saved == 2 && result.refusal != nil, "Unexpected share count \(result.saved)")
        expect(result.queued == [1, 6] && result.committed)
        let refused = await Input.enqueue([try file(gif, .jpeg)], outbox: outbox, source: .share)
        expect(!refused.committed && refused.refusal != nil)
        let bytes = try Input.boundedText(NSString(string: "ø"), kind: .text)
        expect(bytes == Data("ø".utf8))
        reject { _ = try Input.boundedText(String(repeating: "ø", count: 600_000) as NSString, kind: .text) }
        let entries = try outbox.entries().map(outbox.read)
        expect(entries.count == 2 && entries.allSatisfy { $0.0.generation == original })
        expect(entries.contains { $0.1 == image } && entries.contains { $0.1 == Data("café".utf8) })
        reject { _ = try ImageCapture.display(animated) }
        expect(try ImageCapture.display(image).width == 8)
        reject { _ = try ImageCapture.prepare(animated) { _ in "" } }
        reject { _ = try ImageCapture.prepare(webp) { _ in "" } }
    }
}

extension Tests {
    @MainActor
    static func textFiles(_ root: URL) async throws {
        let rig = try ModelRig(root)
        let note = rig.outbox.directory.appending(path: "note.txt")
        let plain = "Text from Files"
        try Data(plain.utf8).write(to: note)
        let both = NSItemProvider(contentsOf: note)!
        both.registerFileRepresentation(for: .utf8PlainText, openInPlace: true) { done in
            done(note, true, nil)
            return nil
        }
        let text = "café"
        let little = text.data(using: .utf16LittleEndian)!
        let big = text.data(using: .utf16BigEndian)!
        // File URL coercion is not evidence that a provider offers text.
        let pdf = root.appending(path: "document.pdf")
        let zip = root.appending(path: "archive.zip")
        try Data("%PDF-1.4".utf8).write(to: pdf)
        try Data([0x50, 0x4b, 3, 4]).write(to: zip)
        let urlOnly = NSItemProvider()
        urlOnly.registerObject(note as NSURL, visibility: .all)
        let unsupported = [NSItemProvider(contentsOf: pdf)!, NSItemProvider(object: pdf as NSURL),
                           NSItemProvider(contentsOf: zip)!, urlOnly]
        let app = try ModelRig(root)
        let model = app.model()
        await model.activate()
        let caption = NSItemProvider()
        caption.registerObject(note as NSURL, visibility: .all)
        caption.registerObject("Caption" as NSString, visibility: .all)
        let web = NSItemProvider()
        let link = "https://example.org/page"
        web.registerObject(NSURL(string: link)!, visibility: .all)
        web.registerObject("Page title" as NSString, visibility: .all)
        var inputs = [both, NSItemProvider(contentsOf: note)!, caption, web]
        for data in [little, Data([255, 254]) + little, Data([254, 255]) + big] {
            let path = rig.outbox.directory.appending(path: UUID().uuidString)
            try data.write(to: path)
            let provider = NSItemProvider()
            provider.registerFileRepresentation(for: .utf16PlainText, openInPlace: true) { done in
                done(path, true, nil)
                return nil
            }
            inputs.append(provider)
        }
        for index in inputs.indices {
            try app.calls.reply("capture", ["id": String(index), "class": "ordinary"])
        }
        let rejected = await Input.enqueue(unsupported, outbox: rig.outbox, source: .share)
        await model.paste(unsupported)
        expect(try rejected.saved == 0 && rejected.refusal != nil && rig.outbox.entries().isEmpty,
               "Share queued \(rejected.saved) unsupported local paths")
        expect(model.failure != nil && !app.calls.operations.contains("capture"),
               "Paste imported \(app.calls.capturedTexts.count) unsupported local paths")

        let receipt = await Input.enqueue(inputs, outbox: rig.outbox, source: .share)
        let decoded = try rig.outbox.entries().map { String(decoding: try rig.outbox.read($0).1, as: UTF8.self) }
        let expected = [plain, plain, "Caption", link, text, text, text].sorted()
        expect(receipt.saved == inputs.count && decoded.sorted() == expected)
        model.failure = nil
        await model.paste(inputs)
        expect(try model.failure == nil && app.outbox.entries().isEmpty && app.calls.capturedTexts.sorted() == expected)
    }
}
