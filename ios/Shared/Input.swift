import UniformTypeIdentifiers

@MainActor
enum Input {
    /// The provider's file may disappear as soon as its completion callback returns.
    /// Stream it inside the callback, without ever constructing a UIImage.
    static func enqueue(_ provider: NSItemProvider, outbox: Outbox, source: Outbox.Source) async throws {
        let unreadable = Problem("Cannot read this attachment.")
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            if let type = provider.registeredContentTypes.first(where: { $0.conforms(to: .image) }) {
                provider.loadInPlaceFileRepresentation(forTypeIdentifier: type.identifier) { url, _, error in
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
}
