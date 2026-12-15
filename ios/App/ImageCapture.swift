import CoreGraphics
import ImageIO
import UniformTypeIdentifiers
import Vision

/// Shared images, checked and converted in the app (never in the extension),
/// and previews. Sizes are read from the header before anything is decoded:
/// shares and images from other devices are untrusted.
enum ImageCapture {
    /// The largest stored image, as the core accepts it.
    static let maxBytes = 25 * 1024 * 1024
    /// Stored images are downscaled to at most this many pixels.
    static let maxPixels = 24_000_000
    /// Larger images are refused instead of decoded.
    static let maxInputPixels = 100_000_000
    /// Text recognition runs on a rendition no larger than this.
    static let recognitionSide = 2560
    /// The core keeps OCR text up to 1 MiB.
    static let maxText = 1024 * 1024
    static let thumbnailSide = 512
    static let thumbnailBytes = 96 * 1024

    private static let unreadable = Problem("The image is damaged or in a format Draupnir cannot read.")
    private static let tooLarge = Problem("The image is too large to keep, even reduced.")

    /// An image ready for `capture`.
    struct Prepared: Sendable {
        let kind: String
        let data: Data
        let thumbnail: Data
        /// The recognised text, or nil when recognition failed. Unchecked
        /// images are stored as private clips.
        let text: String?
    }

    /// The primary image of a file, with its size checked before decoding.
    private struct Source {
        let image: CGImageSource
        let type: UTType
        let index: Int
        let width: Int
        let height: Int
        let properties: [CFString: Any]

        init(_ data: Data, maxPixels: Int) throws {
            guard let image = CGImageSourceCreateWithData(data as CFData, [kCGImageSourceShouldCache: false] as CFDictionary),
                  let identifier = CGImageSourceGetType(image) as String?, let type = UTType(identifier),
                  CGImageSourceGetCount(image) >= 1
            else { throw unreadable }
            let index = CGImageSourceGetPrimaryImageIndex(image)
            guard let properties = CGImageSourceCopyPropertiesAtIndex(image, index, nil) as? [CFString: Any],
                  let width = properties[kCGImagePropertyPixelWidth] as? Int,
                  let height = properties[kCGImagePropertyPixelHeight] as? Int,
                  width > 0, height > 0
            else { throw unreadable }
            guard width <= 65535, height <= 65535, width * height <= maxPixels else { throw tooLarge }
            (self.image, self.type, self.index, self.width, self.height, self.properties)
                = (image, type, index, width, height, properties)
        }

        var single: Bool { CGImageSourceGetCount(image) == 1 }

        /// Decoded upright, with the longest side at most `side`. The result
        /// carries no metadata.
        func render(side: Int) throws -> CGImage {
            let options: [CFString: Any] = [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceShouldCacheImmediately: true,
                kCGImageSourceThumbnailMaxPixelSize: side
            ]
            guard let rendered = CGImageSourceCreateThumbnailAtIndex(image, index, options as CFDictionary)
            else { throw unreadable }
            return rendered
        }
    }

    /// Conversions use a smaller working raster than the 24 MP storage
    /// limit. Keep a normal 4032 × 3024 photo at native resolution.
    private static let workingPixels = 12_500_000

    /// JPEG gets an orientation-only metadata copy. Other formats are
    /// encoded from upright pixels. Never decide that metadata is safe
    /// merely because a particular GPS tag is absent.
    static func prepare(_ data: Data, recognize: (CGImage) throws -> String) throws -> Prepared {
        guard data.count <= Outbox.Kind.image.limit else { throw tooLarge }
        try StillImage.check(data)
        let source = try Source(data, maxPixels: maxInputPixels)
        guard source.single || source.type.conforms(to: .heif) || source.type.conforms(to: .heic)
        else { throw Problem("Choose a still image.") }
        let photo = [UTType.jpeg, .heic, .heif].contains { source.type.conforms(to: $0) }
        guard photo || [UTType.png, .webP].contains(where: { source.type.conforms(to: $0) })
        else { throw Problem(Input.unsupported) }
        let (kind, stored, rendition) = try store(data, source, photo: photo)
        let text: String?
        do {
            let recognized = try recognize(rendition)
            text = recognized.utf8.count <= maxText ? recognized : nil
        } catch {
            // The image is kept as a private clip: its text was never checked.
            text = nil
        }
        return Prepared(kind: kind, data: stored, thumbnail: try thumbnail(rendition), text: text)
    }

    private static func store(_ data: Data, _ source: Source, photo: Bool) throws -> (String, Data, CGImage) {
        if source.single, source.width * source.height <= maxPixels, data.count <= maxBytes,
           source.type.conforms(to: .jpeg) {
            let stripped = try withoutLocation(source)
            if stripped.count <= maxBytes {
                return ("jpeg", stripped, try source.render(side: min(recognitionSide, max(source.width, source.height))))
            }
        }
        return try convert(source, photo: photo)
    }

    /// The same JPEG, copied without re-encoding, with no metadata except its
    /// orientation. Dropping the rest also drops place names in IPTC or XMP.
    private static func withoutLocation(_ source: Source) throws -> Data {
        let metadata = CGImageMetadataCreateMutable()
        if let orientation = source.properties[kCGImagePropertyOrientation] as? Int,
           !CGImageMetadataSetValueMatchingImageProperty(metadata, kCGImagePropertyTIFFDictionary,
                                                         kCGImagePropertyTIFFOrientation, orientation as CFNumber) {
            throw unreadable
        }
        let options: [CFString: Any] = [kCGImageDestinationMetadata: metadata, kCGImageDestinationMergeMetadata: false]
        let output = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(output, UTType.jpeg.identifier as CFString, 1, nil),
              CGImageDestinationCopyImageSource(destination, source.image, options as CFDictionary, nil)
        else { throw unreadable }
        return output as Data
    }

    /// Re-encode upright and without metadata: photos as JPEG, pictures as
    /// PNG, falling back to JPEG and then smaller until the result fits.
    private static func convert(_ source: Source, photo: Bool) throws -> (String, Data, CGImage) {
        let pixels = source.width * source.height
        var side = max(source.width, source.height)
        if pixels > workingPixels {
            side = Int(Double(side) * (Double(workingPixels - side) / Double(pixels)).squareRoot())
        }
        for _ in 0..<4 {
            let result: (String, Data, CGImage)? = try autoreleasepool {
                let image = try source.render(side: side)
                if !photo {
                    let png = try encode(image, as: .png)
                    if png.count <= maxBytes { return ("png", png, try scaled(image, to: recognitionSide)) }
                }
                let jpeg = try encode(opaque(image), as: .jpeg, quality: 0.9)
                guard jpeg.count <= maxBytes else { return nil }
                return ("jpeg", jpeg, try scaled(image, to: recognitionSide))
            }
            if let result { return result }
            side = max(1, side * 7 / 10)
        }
        throw tooLarge
    }

    /// Reuse the decoded pixels for OCR and every preview attempt.
    private static func scaled(_ image: CGImage, to side: Int) throws -> CGImage {
        let longest = max(image.width, image.height)
        guard longest > side else { return image }
        let width = max(1, image.width * side / longest)
        let height = max(1, image.height * side / longest)
        guard let context = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8,
                                      bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
        else { throw unreadable }
        context.interpolationQuality = .high
        context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
        guard let result = context.makeImage() else { throw unreadable }
        return result
    }

    private static func encode(_ image: CGImage, as type: UTType, quality: Double? = nil) throws -> Data {
        let output = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(output, type.identifier as CFString, 1, nil)
        else { throw unreadable }
        let options = quality.map { [kCGImageDestinationLossyCompressionQuality: $0] } ?? [:]
        CGImageDestinationAddImage(destination, image, options as CFDictionary)
        guard CGImageDestinationFinalize(destination) else { throw unreadable }
        return output as Data
    }

    /// The picture on white, so transparent areas do not turn black in a JPEG.
    private static func opaque(_ image: CGImage) throws -> CGImage {
        guard ![.none, .noneSkipFirst, .noneSkipLast].contains(image.alphaInfo) else { return image }
        guard let context = CGContext(data: nil, width: image.width, height: image.height, bitsPerComponent: 8,
                                      bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)
        else { throw unreadable }
        let bounds = CGRect(x: 0, y: 0, width: image.width, height: image.height)
        context.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
        context.fill(bounds)
        context.draw(image, in: bounds)
        guard let flat = context.makeImage() else { throw unreadable }
        return flat
    }

    /// A preview of at most 512 px per side and 96 KiB: PNG when it fits,
    /// otherwise JPEG, smaller until it fits.
    private static func thumbnail(_ image: CGImage) throws -> Data {
        let preview = try scaled(image, to: thumbnailSide)
        let png = try encode(preview, as: .png)
        if png.count <= thumbnailBytes { return png }
        let flat = try opaque(preview)
        for (side, quality) in [(thumbnailSide, 0.75), (thumbnailSide, 0.5), (thumbnailSide / 2, 0.5)] {
            let jpeg = try encode(scaled(flat, to: side), as: .jpeg, quality: quality)
            if jpeg.count <= thumbnailBytes { return jpeg }
        }
        throw Problem("Cannot make a preview of this image.")
    }

    /// A preview for an image that has none yet, such as one from another device.
    static func thumbnail(original data: Data) throws -> Data {
        try thumbnail(Source(data, maxPixels: maxInputPixels).render(side: thumbnailSide))
    }

    /// A stored preview, decoded for display after checking it is no larger
    /// than a preview may be.
    static func preview(_ data: Data) throws -> CGImage {
        guard data.count <= thumbnailBytes else { throw tooLarge }
        let source = try Source(data, maxPixels: thumbnailSide * thumbnailSide)
        guard source.width <= thumbnailSide, source.height <= thumbnailSide else { throw tooLarge }
        return try source.render(side: thumbnailSide)
    }

    /// Detail uses the full stored raster. Validate remotely supplied size
    /// before asking ImageIO to allocate it.
    static func display(_ data: Data) throws -> CGImage {
        guard data.count <= maxBytes else { throw tooLarge }
        try StillImage.check(data)
        let source = try Source(data, maxPixels: maxPixels)
        guard source.single else { throw Problem("This image has multiple frames and cannot be reviewed as a still.") }
        return try source.render(side: max(source.width, source.height))
    }

    static func recognize(_ image: CGImage) throws -> String {
        let request = VNRecognizeTextRequest()
        request.usesLanguageCorrection = false
        try VNImageRequestHandler(cgImage: image, options: [:]).perform([request])
        return (request.results ?? []).compactMap { $0.topCandidates(1).first?.string }.joined(separator: "\n")
    }
}
