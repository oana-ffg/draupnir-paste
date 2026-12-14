import ImageIO
import UniformTypeIdentifiers
import Vision

enum ImageCapture {
    private static func decode(_ data: Data, preview: Bool) throws -> (image: CGImage, originalKind: String?) {
        let invalid = Problem(preview
            ? "Cannot preview this image. It may be damaged, unsupported or too large."
            : "Use a still PNG, WebP, JPEG or HEIC image up to 25 MiB and 24 megapixels.")
        guard data.count <= Outbox.Kind.image.limit,
              let source = CGImageSourceCreateWithData(data as CFData, [kCGImageSourceShouldCache: false] as CFDictionary),
              let type = CGImageSourceGetType(source) as String?,
              [UTType.png, .webP, .jpeg, .heic, .heif].contains(where: { $0.identifier == type }),
              CGImageSourceGetCount(source) == 1,
              let info = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = info[kCGImagePropertyPixelWidth] as? Int,
              let height = info[kCGImagePropertyPixelHeight] as? Int,
              (1...16384).contains(width), (1...16384).contains(height), width * height <= 24_000_000
        else { throw invalid }
        let originalKind = [UTType.png.identifier: "png", UTType.webP.identifier: "webp"][type]
        let limit = preview ? 640 : (originalKind != nil ? 2048 : max(width, height))
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: min(limit, max(width, height))
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
        else { throw invalid }
        return (image, originalKind)
    }

    static func thumbnail(_ data: Data) throws -> CGImage {
        try decode(data, preview: true).image
    }

    /// Preserve original PNG/WebP data. Convert still camera formats to PNG
    /// in the app only, never in the extension.
    static func fields(_ data: Data) throws -> [String: String] {
        let (image, originalKind) = try decode(data, preview: false)
        let request = VNRecognizeTextRequest()
        request.usesLanguageCorrection = false
        try VNImageRequestHandler(cgImage: image).perform([request])
        let text = (request.results ?? []).compactMap { $0.topCandidates(1).first?.string }.joined(separator: "\n")
        var output = data
        if originalKind == nil {
            let buffer = NSMutableData()
            guard let destination = CGImageDestinationCreateWithData(buffer, UTType.png.identifier as CFString, 1, nil)
            else { throw Problem("Cannot create the PNG image.") }
            CGImageDestinationAddImage(destination, image, nil)
            guard CGImageDestinationFinalize(destination), buffer.length <= Outbox.Kind.image.limit
            else { throw Problem("The PNG conversion exceeded 25 MiB or failed.") }
            output = buffer as Data
        }
        return ["data": output.base64EncodedString(), "ocr": text, "kind": originalKind ?? "png"]
    }
}
