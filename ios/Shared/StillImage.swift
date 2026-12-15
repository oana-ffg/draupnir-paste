import Foundation

/// Check the representation, independently of its advertised type. Only
/// small headers are read in the extension. The app checks again and uses
/// ImageIO for dimensions and decoding.
enum StillImage {
    static func check(_ url: URL) throws {
        let file = try FileHandle(forReadingFrom: url)
        let size = try file.seekToEnd()
        guard size <= Outbox.Kind.image.limit else { throw Problem("Images can be shared up to 64 MiB.") }
        try check(size: Int(size)) { start, count in
            try file.seek(toOffset: UInt64(start))
            return try file.read(upToCount: count) ?? Data()
        }
        try file.close()
    }

    static func check(_ data: Data) throws {
        try check(size: data.count) { start, count in
            Data(data.dropFirst(start).prefix(count))
        }
    }

    private static func check(size: Int, read: (Int, Int) throws -> Data) throws {
        let unsupported = Problem(Input.unsupported)
        let animated = Problem("Choose a still image. Animated images are not supported.")
        guard size >= 12 else { throw unsupported }
        let header = try read(0, 32)
        guard header.count >= 12 else { throw unsupported }
        if header.starts(with: [0xff, 0xd8, 0xff]) { return }
        if header[4..<8].elementsEqual("ftyp".utf8) {
            // HEIF collections can contain several stills or depth maps.
            // Sequence brands, including animated HEIC, are distinct.
            let length = Int(header.prefix(4).reduce(0) { $0 * 256 + Int($1) })
            guard (16...min(size, 4096)).contains(length), length.isMultiple(of: 4) else { throw unsupported }
            let brands = try read(0, length)
            guard brands.count == length else { throw unsupported }
            var supported = false
            for offset in stride(from: 8, to: length, by: 4) where offset != 12 {
                switch String(decoding: brands[offset..<(offset + 4)], as: UTF8.self) {
                case "msf1", "hevc", "hevx", "hevm", "hevs": throw animated
                case "avif", "avis": throw unsupported
                case "heic", "heix", "heif", "mif1": supported = true
                default: continue
                }
            }
            guard supported else { throw unsupported }
            return
        }
        if header.starts(with: "RIFF".utf8), header[8..<12].elementsEqual("WEBP".utf8), header.count >= 21 {
            switch String(decoding: header[12..<16], as: UTF8.self) {
            case "VP8X":
                if header[20] & 2 != 0 { throw animated }
            case "VP8 ", "VP8L": break
            default: throw unsupported
            }
            return
        }
        guard header.starts(with: [137, 80, 78, 71, 13, 10, 26, 10]) else { throw unsupported }
        // APNG's animation control chunk precedes the first image data.
        // Bound both the number of seeks and the amount read.
        var offset = 8
        for _ in 0..<256 {
            guard offset + 12 <= size else { throw unsupported }
            let chunk = try read(offset, 8)
            guard chunk.count == 8 else { throw unsupported }
            let length = chunk.prefix(4).reduce(0) { $0 * 256 + Int($1) }
            let type = String(decoding: chunk.suffix(4), as: UTF8.self)
            guard offset + 12 + length <= size, offset != 8 || type == "IHDR" else { throw unsupported }
            if type == "acTL" { throw animated }
            if type == "IDAT" { return }
            offset += 12 + length
        }
        throw unsupported
    }
}
