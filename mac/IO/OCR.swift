import Foundation
import ImageIO
import Vision

enum ImageCapture {
    static let maxBytes = 25 * 1024 * 1024
    static let invalid = Paste.Aborted("Image is corrupt, animated or exceeds the size limit.")
    static let ocrFailed = Paste.Aborted("Image could not be checked for sensitive text. Capture skipped.")

    static func source(_ data: Data) throws -> CGImageSource {
        guard data.count <= maxBytes,
              let source = CGImageSourceCreateWithData(data as CFData, [kCGImageSourceShouldCache: false] as CFDictionary),
              CGImageSourceGetCount(source) == 1,
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [String: Any],
              let w = props[kCGImagePropertyPixelWidth as String] as? Int,
              let h = props[kCGImagePropertyPixelHeight as String] as? Int,
              (1...16384).contains(w), (1...16384).contains(h), w * h <= 24_000_000
        else { throw invalid }
        return source
    }

    /// Retain the original bytes for history. Vision receives only a capped thumbnail.
    static func recognize(_ data: Data) throws -> String {
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: 2560
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(try source(data), 0, options as CFDictionary)
        else { throw invalid }
        let request = VNRecognizeTextRequest()
        // The accurate model can block for over 20s during initialization.
        request.recognitionLevel = .fast
        try VNImageRequestHandler(cgImage: image, options: [:]).perform([request])
        let text = (request.results ?? []).compactMap { $0.topCandidates(1).first?.string }.joined(separator: "\n")
        guard text.utf8.count <= 1024 * 1024 else { throw ocrFailed }
        return text
    }

    // Only accept a single PNG payload, never instantiate archived classes.
    // No automatic pasteboard rewrite until verified against a real sender.
    static func archivedPNG(_ data: Data) throws -> Data {
        guard data.count <= maxBytes, data.starts(with: "bplist00".utf8),
              let plist = try PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any],
              plist["$archiver"] as? String == "NSKeyedArchiver",
              let objects = plist["$objects"] as? [Any], objects.count <= 128 else { throw invalid }
        let images = objects.compactMap { $0 as? Data }.filter { $0.starts(with: [137,80,78,71,13,10,26,10]) }
        guard images.count == 1 else { throw invalid }
        _ = try source(images[0])
        return images[0]
    }

    static func png(fromTIFF data: Data) throws -> Data {
        let input = try source(data)
        let output = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(output, "public.png" as CFString, 1, nil)
        else { throw invalid }
        CGImageDestinationAddImageFromSource(destination, input, 0, nil)
        guard CGImageDestinationFinalize(destination), output.length <= maxBytes else { throw invalid }
        return output as Data
    }
}

extension MacIO {
    private static let argument = "--draupnir-vision-stdin"

    static func runHelperIfNeeded() {
        guard CommandLine.arguments.dropFirst().first == argument else { return }
        do {
            let input = FileHandle.standardInput
            var data = Data()
            while let chunk = try input.read(upToCount: 65536), !chunk.isEmpty {
                guard data.count + chunk.count <= ImageCapture.maxBytes else { exit(2) }
                data.append(chunk)
            }
            let text = try ImageCapture.recognize(data)
            try FileHandle.standardOutput.write(contentsOf: Data(text.utf8))
            exit(0)
        } catch { exit(1) } // No content, paths or recognized text in diagnostics.
    }

    static func ocr(_ data: Data) throws -> String {
        guard data.count <= ImageCapture.maxBytes else { throw ImageCapture.invalid }
        let child = Process()
        child.executableURL = Bundle.main.executableURL
        child.arguments = [argument]
        let input = Pipe(), output = Pipe()
        child.standardInput = input
        child.standardOutput = output
        child.standardError = FileHandle.nullDevice
        let writer = input.fileHandleForWriting
        guard fcntl(writer.fileDescriptor, F_SETNOSIGPIPE, 1) == 0 else { throw ImageCapture.ocrFailed }
        try child.run()
        let timeout = DispatchWorkItem { if child.isRunning { child.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + 20, execute: timeout)
        defer { timeout.cancel() }
        do {
            try writer.write(contentsOf: data)
            try writer.close()
            let response = try output.fileHandleForReading.readToEnd() ?? Data()
            child.waitUntilExit()
            guard child.terminationStatus == 0, let text = String(data: response, encoding: .utf8)
            else { throw ImageCapture.ocrFailed }
            return text
        } catch {
            if child.isRunning { child.terminate() }
            throw ImageCapture.ocrFailed
        }
    }
}
