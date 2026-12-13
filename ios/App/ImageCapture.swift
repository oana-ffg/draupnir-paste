import ImageIO
import UniformTypeIdentifiers
import Vision

enum ImageCapture {
    /// Preserve original PNG/WebP data. Convert still camera formats to PNG
    /// in the app only, never in the extension. Bound both decode paths.
    static func fields(_ data: Data) throws -> [String: String] {
        let invalid = Problem("Use a still PNG, WebP, JPEG or HEIC image up to 25 MiB and 24 megapixels.")
        guard let source = CGImageSourceCreateWithData(data as CFData, [kCGImageSourceShouldCache: false] as CFDictionary),
              let type = CGImageSourceGetType(source) as String?,
              [UTType.png, .webP, .jpeg, .heic, .heif].contains(where: { $0.identifier == type }),
              CGImageSourceGetCount(source) == 1,
              let info = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = info[kCGImagePropertyPixelWidth] as? Int,
              let height = info[kCGImagePropertyPixelHeight] as? Int,
              (1...16384).contains(width), (1...16384).contains(height), width * height <= 24_000_000
        else { throw invalid }
        let preserve = type == UTType.png.identifier || type == UTType.webP.identifier
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: preserve ? 2048 : max(width, height)
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
        else { throw invalid }
        let request = VNRecognizeTextRequest()
        request.usesLanguageCorrection = false
        try VNImageRequestHandler(cgImage: image).perform([request])
        let text = (request.results ?? []).compactMap { $0.topCandidates(1).first?.string }.joined(separator: "\n")
        var output = data
        if !preserve {
            let buffer = NSMutableData()
            guard let destination = CGImageDestinationCreateWithData(buffer, UTType.png.identifier as CFString, 1, nil)
            else { throw invalid }
            CGImageDestinationAddImage(destination, image, nil)
            guard CGImageDestinationFinalize(destination), buffer.length <= Outbox.Kind.image.limit
            else { throw Problem("The PNG conversion exceeded 25 MiB or failed.") }
            output = buffer as Data
        }
        return ["data": output.base64EncodedString(), "ocr": text, "kind": type == UTType.webP.identifier ? "webp" : "png"]
    }
}
