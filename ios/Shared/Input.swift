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

    /// The provider's file may disappear as soon as its completion callback returns.
    /// Stream it inside the callback, without ever constructing a UIImage.
    static func enqueue(_ provider: NSItemProvider, outbox: Outbox, source: Outbox.Source) async throws {
        let unreadable = Problem("Cannot read this attachment.")
        let image = try imageType(in: provider.registeredContentTypes)
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            if let image {
                provider.loadInPlaceFileRepresentation(forTypeIdentifier: image.identifier) { url, _, error in
                    continuation.resume(with: Result {
                        guard error == nil, let url, url.isFileURL,
                              let stream = InputStream(url: url) else { throw unreadable }
                        let scoped = url.startAccessingSecurityScopedResource()
                        defer { if scoped { url.stopAccessingSecurityScopedResource() } }
                        try outbox.enqueue(stream, kind: .image, source: source)
                    })
                }
            } else if provider.canLoadObject(ofClass: NSURL.self) {
                provider.loadObject(ofClass: NSURL.self) { object, error in
                    continuation.resume(with: Result {
                        guard error == nil, let url = object as? URL, !url.isFileURL else { throw unreadable }
                        try outbox.enqueue(InputStream(data: Data(url.absoluteString.utf8)), kind: .url, source: source)
                    })
                }
            } else if provider.canLoadObject(ofClass: NSString.self) {
                provider.loadObject(ofClass: NSString.self) { object, error in
                    continuation.resume(with: Result {
                        guard error == nil, let text = object as? String else { throw unreadable }
                        try outbox.enqueue(InputStream(data: Data(text.utf8)), kind: .text, source: source)
                    })
                }
            } else {
                continuation.resume(throwing: Problem("Choose text, a web link or an image."))
            }
        }
    }

    /// Save each attachment separately, so one refused item does not lose the
    /// others. Returns how many were saved and the first refusal's reason.
    static func enqueue(_ providers: [NSItemProvider], outbox: Outbox,
                        source: Outbox.Source) async -> (saved: Int, refusal: String?) {
        guard (1...limit).contains(providers.count) else {
            return (0, "Share 1 to \(limit) items at once.")
        }
        var saved = 0
        var refusal: String?
        for provider in providers {
            do {
                try await enqueue(provider, outbox: outbox, source: source)
                saved += 1
            } catch {
                refusal = refusal ?? Outbox.describe(error)
            }
        }
        return (saved, refusal)
    }
}
