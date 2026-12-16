import UniformTypeIdentifiers

@MainActor
enum Input {
    /// Image formats Draupnir keeps. The app converts HEIC and HEIF to JPEG.
    nonisolated static let images: [UTType] = [.png, .webP, .jpeg, .heic, .heif]
    nonisolated static let unsupported = "Draupnir keeps PNG, WebP, JPEG and HEIC images. This image is in another format."
    /// The most attachments one share or paste may carry. The Share
    /// extension's activation rule allows ten images plus a link or text.
    static let limit = 20

    /// The provider's preferred image type that Draupnir keeps, or nil when
    /// it offers no image. An image only in other formats (GIF, SVG, camera
    /// RAW) is refused here, before anything is saved.
    nonisolated static func imageType(in registered: [UTType]) throws -> UTType? {
        if let type = registered.first(where: { type in images.contains { type.conforms(to: $0) } }) {
            return type
        }
        guard !registered.contains(where: { $0.conforms(to: .image) }) else { throw Problem(unsupported) }
        return nil
    }

    nonisolated static func boundedText(_ text: NSString, kind: Outbox.Kind) throws -> Data {
        guard text.length <= kind.limit, text.lengthOfBytes(using: String.Encoding.utf8.rawValue) <= kind.limit
        else { throw Problem("Text can be shared up to 1 MiB.") }
        guard let data = text.data(using: String.Encoding.utf8.rawValue) else { throw Problem("Invalid text encoding.") }
        return data
    }

    private nonisolated static func readText(_ url: URL, type: UTType) throws -> Data {
        let file = try FileHandle(forReadingFrom: url)
        let limit = Outbox.Kind.text.limit
        // UTF-16 may need two source bytes per ASCII character, plus a BOM.
        let utf16 = type == .utf16PlainText || type == .utf16ExternalPlainText
        let capacity = utf16 ? 2 * limit + 2 : limit
        var data = Data()
        while data.count <= capacity, let chunk = try file.read(upToCount: capacity + 1 - data.count), !chunk.isEmpty {
            data.append(chunk)
        }
        try file.close()
        guard data.count <= capacity else { throw Problem("Text can be shared up to 1 MiB.") }
        let hasBOM = data.starts(with: [0xfe, 0xff]) || data.starts(with: [0xff, 0xfe])
        let encoding: String.Encoding
        if type == .utf16PlainText && !hasBOM { encoding = .utf16LittleEndian }
        else { encoding = utf16 ? .utf16 : .utf8 }
        guard let text = NSString(data: data, encoding: encoding.rawValue) else { throw Problem("Invalid text encoding.") }
        return try boundedText(text, kind: .text)
    }

    /// The provider's file may disappear as soon as its callback returns.
    private static func enqueue(_ provider: NSItemProvider, outbox: Outbox, source: Outbox.Source,
                                generation: String?) async throws {
        let unreadable = Problem("Cannot read this attachment.")
        let types = provider.registeredContentTypes
        let image = try imageType(in: types)
        // Files offers a file URL alongside the actual text. Never import
        // a local path as a clip or follow the URL to read its contents.
        let offersFileURL = types.contains { $0.conforms(to: .fileURL) }
        let link = image == nil && !offersFileURL && provider.canLoadObject(ofClass: NSURL.self)
        let file = image ?? (link ? nil : types.first { $0.conforms(to: .plainText) })
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            if let file {
                provider.loadInPlaceFileRepresentation(forTypeIdentifier: file.identifier) { url, _, error in
                    continuation.resume(with: Result {
                        guard error == nil, let url, url.isFileURL else { throw unreadable }
                        let scoped = url.startAccessingSecurityScopedResource()
                        defer { if scoped { url.stopAccessingSecurityScopedResource() } }
                        if image != nil {
                            try StillImage.check(url)
                            guard let stream = InputStream(url: url) else { throw unreadable }
                            try outbox.enqueue(stream, kind: .image, source: source, generation: generation)
                        } else {
                            let data = try readText(url, type: file)
                            try outbox.enqueue(InputStream(data: data), kind: .text, source: source, generation: generation)
                        }
                    })
                }
            } else if link {
                provider.loadObject(ofClass: NSURL.self) { object, error in
                    continuation.resume(with: Result {
                        guard error == nil, let url = object as? NSURL, !url.isFileURL, let link = url.absoluteString else { throw unreadable }
                        let data = try boundedText(link as NSString, kind: .url)
                        try outbox.enqueue(InputStream(data: data), kind: .url, source: source, generation: generation)
                    })
                }
            } else if !offersFileURL && provider.canLoadObject(ofClass: NSString.self) {
                // Foundation can synthesize a string from a file URL.
                provider.loadObject(ofClass: NSString.self) { object, error in
                    continuation.resume(with: Result {
                        guard error == nil, let text = object as? NSString else { throw unreadable }
                        let data = try boundedText(text, kind: .text)
                        try outbox.enqueue(InputStream(data: data), kind: .text, source: source, generation: generation)
                    })
                }
            } else {
                continuation.resume(throwing: Problem("Choose text, a web link or an image."))
            }
        }
    }

    struct Receipt {
        /// One-based positions in the original selection, without filenames.
        var queued: [Int] = []
        var refusal: String?
        var saved: Int { queued.count }
        var committed: Bool { !queued.isEmpty }
    }

    /// Snapshot one generation before asking any provider for its content.
    /// A slow provider must never adopt the account of a later pairing.
    static func enqueue(_ providers: [NSItemProvider], outbox: Outbox, source: Outbox.Source) async -> Receipt {
        guard (1...limit).contains(providers.count) else {
            return Receipt(refusal: "Share 1 to \(limit) items at once.")
        }
        let generation: String?
        do { generation = try outbox.generation() }
        catch { return Receipt(refusal: Outbox.describe(error)) }
        var result = Receipt()
        for (index, provider) in providers.enumerated() {
            do {
                try await enqueue(provider, outbox: outbox, source: source, generation: generation)
                result.queued.append(index + 1)
            } catch {
                if result.refusal == nil { result.refusal = Outbox.describe(error) }
            }
        }
        return result
    }
}
