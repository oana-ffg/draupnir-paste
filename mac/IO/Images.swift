import Foundation
import ImageIO
import Vision

/// Image checks and conversions. Sizes are always read from the header before
/// anything is decoded, because images from the clipboard and from other
/// devices are untrusted.
enum Images {
    enum Failure: LocalizedError, Equatable {
        case unreadable, tooLarge
        var errorDescription: String? {
            switch self {
            case .unreadable: return "The image is damaged or in a format Draupnir cannot read."
            case .tooLarge: return "The image is too large to keep."
            }
        }
    }

    /// The largest stored image, as the core accepts it.
    static let maxBytes = 25 * 1024 * 1024
    /// Stored images are downscaled to at most this many pixels.
    static let maxPixels = 24_000_000
    /// The largest clipboard image Draupnir tries to convert.
    static let maxInputBytes = 256 * 1024 * 1024
    static let maxInputPixels = 100_000_000
    static let thumbnailSide = 512
    static let thumbnailBytes = 96 * 1024

    /// A decoder for the primary image after checking its dimensions.
    static func source(_ data: Data, maxPixels: Int = maxPixels, maxSide: Int = 32768) throws -> (CGImageSource, Int, Int) {
        guard let source = CGImageSourceCreateWithData(data as CFData, [kCGImageSourceShouldCache: false] as CFDictionary),
              CGImageSourceGetCount(source) >= 1,
              let properties = CGImageSourceCopyPropertiesAtIndex(source, CGImageSourceGetPrimaryImageIndex(source), nil)
                as? [String: Any],
              let width = properties[kCGImagePropertyPixelWidth as String] as? Int,
              let height = properties[kCGImagePropertyPixelHeight as String] as? Int,
              width > 0, height > 0 else { throw Failure.unreadable }
        guard width <= maxSide, height <= maxSide, width * height <= maxPixels else { throw Failure.tooLarge }
        return (source, width, height)
    }

    /// Decode with the orientation applied and no metadata (such as location),
    /// with the longest side at most `side`.
    private static func render(_ source: CGImageSource, side: Int) throws -> CGImage {
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: side
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, CGImageSourceGetPrimaryImageIndex(source),
                                                              options as CFDictionary)
        else { throw Failure.unreadable }
        return image
    }

    private static func encode(_ image: CGImage, as type: String, quality: Double? = nil) throws -> Data {
        let output = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(output, type as CFString, 1, nil) else {
            throw Failure.unreadable
        }
        var options: [CFString: Any] = [:]
        if let quality { options[kCGImageDestinationLossyCompressionQuality] = quality }
        if type == "public.tiff" {
            options[kCGImagePropertyTIFFDictionary] = [kCGImagePropertyTIFFCompression: 5] // LZW
        }
        CGImageDestinationAddImage(destination, image, options as CFDictionary)
        guard CGImageDestinationFinalize(destination) else { throw Failure.unreadable }
        return output as Data
    }

    /// The same picture in another format, for apps that cannot read the original.
    static func convert(_ data: Data, to type: String) throws -> Data {
        let (source, width, height) = try source(data)
        return try encode(render(source, side: max(width, height)), as: type)
    }

    /// The image as it is stored: a single-frame PNG, WebP or JPEG as it is
    /// when it fits; HEIC as JPEG; TIFF as PNG; anything above 24 MP
    /// downscaled. The size limit applies to the result. Text recognition and
    /// the preview see only the primary frame, so an image with more frames
    /// (an animation, a JPEG with embedded pictures) is stored as that frame
    /// alone, re-encoded like TIFF or HEIC: what is kept is what was checked.
    /// `kind` is `png`, `webp`, `jpeg`, `heic` or `tiff`.
    static func prepare(_ data: Data, kind: String) throws -> (kind: String, data: Data) {
        guard data.count <= maxInputBytes else { throw Failure.tooLarge }
        let (source, width, height) = try source(data, maxPixels: maxInputPixels)
        let pixels = width * height
        let still = CGImageSourceGetCount(source) == 1
        if ["png", "webp", "jpeg"].contains(kind), still, pixels <= maxPixels, data.count <= maxBytes {
            return (kind, data)
        }
        let photo = ["jpeg", "heic"].contains(kind)
        var side = max(width, height)
        if pixels > maxPixels {
            // One row of slack for the decoder's rounding of the shorter side.
            side = Int(Double(side) * (Double(maxPixels - side) / Double(pixels)).squareRoot())
        }
        // A noisy picture can still exceed the limit: fall back to JPEG, then shrink.
        for _ in 0..<4 {
            let image = try render(source, side: side)
            if !photo, let png = try? encode(image, as: "public.png"), png.count <= maxBytes { return ("png", png) }
            let jpeg = try encode(image, as: "public.jpeg", quality: 0.9)
            if jpeg.count <= maxBytes { return ("jpeg", jpeg) }
            side = side * 7 / 10
        }
        throw Failure.tooLarge
    }

    /// A preview of at most 512 px per side and 96 KiB, for the drawer.
    static func thumbnail(_ data: Data) throws -> Data {
        let (source, _, _) = try source(data)
        let png = try encode(render(source, side: thumbnailSide), as: "public.png")
        if png.count <= thumbnailBytes { return png }
        // Photos and detailed pictures: JPEG on white, smaller until it fits.
        for (side, quality) in [(thumbnailSide, 0.75), (thumbnailSide, 0.5), (thumbnailSide / 2, 0.5)] {
            let jpeg = try encode(flatten(render(source, side: side)), as: "public.jpeg", quality: quality)
            if jpeg.count <= thumbnailBytes { return jpeg }
        }
        throw Failure.tooLarge
    }

    /// A stored thumbnail decoded for display at most `side` px, after
    /// checking that it is no larger than a thumbnail may be.
    static func preview(_ data: Data, side: Int) throws -> CGImage {
        let (source, _, _) = try source(data, maxPixels: thumbnailSide * thumbnailSide, maxSide: thumbnailSide)
        return try render(source, side: side)
    }

    /// The picture on white, so transparent areas do not turn black in a JPEG.
    private static func flatten(_ image: CGImage) throws -> CGImage {
        guard let context = CGContext(data: nil, width: image.width, height: image.height, bitsPerComponent: 8,
                                      bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { throw Failure.unreadable }
        let bounds = CGRect(x: 0, y: 0, width: image.width, height: image.height)
        context.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
        context.fill(bounds)
        context.draw(image, in: bounds)
        guard let flat = context.makeImage() else { throw Failure.unreadable }
        return flat
    }

    /// Recognise text. Vision receives a rendition of at most 2560 px.
    static func recognize(_ data: Data) throws -> String {
        let (source, _, _) = try source(data)
        let request = VNRecognizeTextRequest()
        // The accurate model can block for over 20s during initialization.
        request.recognitionLevel = .fast
        try VNImageRequestHandler(cgImage: render(source, side: 2560), options: [:]).perform([request])
        let text = (request.results ?? []).compactMap { $0.topCandidates(1).first?.string }.joined(separator: "\n")
        guard text.utf8.count <= 1024 * 1024 else { throw Failure.tooLarge }
        return text
    }

    // Only accept a single PNG payload, never instantiate archived classes.
    // No automatic pasteboard rewrite until verified against a real sender.
    static func archivedPNG(_ data: Data) throws -> Data {
        guard data.count <= maxInputBytes, data.starts(with: "bplist00".utf8),
              let plist = try PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any],
              plist["$archiver"] as? String == "NSKeyedArchiver",
              let objects = plist["$objects"] as? [Any], objects.count <= 128 else { throw Failure.unreadable }
        let images = objects.compactMap { $0 as? Data }.filter { $0.starts(with: [137, 80, 78, 71, 13, 10, 26, 10]) }
        guard images.count == 1 else { throw Failure.unreadable }
        _ = try source(images[0], maxPixels: maxInputPixels)
        return images[0]
    }
}

/// Text recognition in a short-lived child process of the same binary, so
/// Vision's memory never stays in the app. Only stdin and stdout are used.
enum OCR {
    struct Failed: LocalizedError {
        var errorDescription: String? { "The image could not be checked for text." }
    }

    private static let argument = "--draupnir-vision-stdin"
    private static let timeout: TimeInterval = 20

    static func runHelperIfNeeded() {
        guard CommandLine.arguments.dropFirst().first == argument else { return }
        do {
            let input = FileHandle.standardInput
            var data = Data()
            while let chunk = try input.read(upToCount: 65536), !chunk.isEmpty {
                guard data.count + chunk.count <= Images.maxBytes else { exit(2) }
                data.append(chunk)
            }
            let text = try Images.recognize(data)
            try FileHandle.standardOutput.write(contentsOf: Data(text.utf8))
            exit(0)
        } catch { exit(1) } // No content, paths or recognized text in diagnostics.
    }

    static func text(in data: Data) throws -> String {
        guard data.count <= Images.maxBytes else { throw Failed() }
        let child = Process()
        child.executableURL = Bundle.main.executableURL
        child.arguments = [argument]
        let input = Pipe(), output = Pipe()
        child.standardInput = input
        child.standardOutput = output
        child.standardError = FileHandle.nullDevice
        let writer = input.fileHandleForWriting
        guard fcntl(writer.fileDescriptor, F_SETNOSIGPIPE, 1) == 0 else { throw Failed() }
        try child.run()
        let stop = DispatchWorkItem { if child.isRunning { child.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + timeout, execute: stop)
        defer { stop.cancel() }
        do {
            try writer.write(contentsOf: data)
            try writer.close()
            let response = try output.fileHandleForReading.readToEnd() ?? Data()
            child.waitUntilExit()
            guard child.terminationStatus == 0, let text = String(data: response, encoding: .utf8) else { throw Failed() }
            return text
        } catch {
            if child.isRunning { child.terminate() }
            throw Failed()
        }
    }
}
