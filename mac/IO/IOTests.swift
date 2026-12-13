#if DRAUPNIR_IO_TESTS
import AppKit

@main
struct IOTests {
    private struct Check: Error { let line: Int }
    private static func check(_ condition: Bool, line: Int = #line) throws {
        if !condition { throw Check(line: line) }
    }

    private final class Promise: NSObject, NSPasteboardItemDataProvider {
        func pasteboard(_ pasteboard: NSPasteboard?, item: NSPasteboardItem, provideDataForType type: NSPasteboard.PasteboardType) {
            // Simulate an owner that disappeared without supplying data.
        }
    }

    private static func clipboardTests() throws {
        let board = NSPasteboard.withUniqueName()
        defer { board.releaseGlobally() }
        let copied = try Paste.copy(["kind":"text", "text":"explicit local copy"], to: board)
        try check(board.changeCount == copied && board.string(forType: .string) == "explicit local copy")
        try check(board.types?.contains(.transaction) == true)

        func replace(_ item: NSPasteboardItem) throws {
            let count = board.prepareForNewContents(with: [.currentHostOnly])
            try check(board.writeObjects([item]))
            try check(board.changeCount == count)
        }
        let plain = NSPasteboardItem()
        plain.setString("ordinary text", forType: .string)
        try replace(plain)
        try check(try Clipboard.read(board)?.text == "ordinary text")
        let snapshot = try Paste.snapshot(board)
        let temporary = try Paste.makeItem(["text": "transient"], sensitive: true)
        try check(temporary.types.contains(.concealed) && temporary.types.contains(.transient))
        try replace(temporary)
        try check(try Clipboard.read(board) == nil)
        do {
            _ = try Paste.snapshot(board)
            throw Check(line: #line)
        } catch is Paste.Aborted { /* Unsafe formats must be rejected. */ }
        try replace(snapshot[0])
        try check(board.string(forType: .string) == "ordinary text")

        func transaction(verify: () -> Bool, send: () -> Void) throws -> String {
            try Paste.transaction(board, item: Paste.makeItem(["text": "test"], sensitive: true),
                                  deadline: .now() + 5, connected: { true }, verify: verify, send: send,
                                  restored: { precondition(board.changeCount == $0) })
        }
        let restored = try transaction(verify: { true }, send: {
            precondition(board.string(forType: .string) == "test")
        })
        try check(restored == "restored" && board.string(forType: .string) == "ordinary text")
        var valid = true
        do {
            _ = try transaction(verify: { defer { valid = false }; return valid },
                                send: { fatalError("Changed target received a paste.") })
            throw Check(line: #line)
        } catch is Paste.Aborted {
            try check(board.string(forType: .string) == "ordinary text")
        }
        let superseded = try transaction(verify: { true }, send: {
            board.clearContents()
            board.setString("new copy", forType: .string)
        })
        try check(superseded == "superseded" && board.string(forType: .string) == "new copy")

        let promise = Promise()
        let lazy = NSPasteboardItem()
        lazy.setDataProvider(promise, forTypes: [.string])
        try replace(lazy)
        do {
            _ = try Paste.snapshot(board)
            throw Check(line: #line)
        } catch is Paste.Aborted { /* Unresolved lazy data must block the swap. */ }
    }

    private static func imageTests() throws {
        let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 256, pixelsHigh: 256,
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB,
            bytesPerRow: 0, bitsPerPixel: 0)!
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
        NSColor.white.setFill()
        NSRect(x: 0, y: 0, width: 256, height: 256).fill()
        ("HELLO" as NSString).draw(at: NSPoint(x: 20, y: 110), withAttributes: [
            .font: NSFont.systemFont(ofSize: 54), .foregroundColor: NSColor.black
        ])
        NSGraphicsContext.restoreGraphicsState()
        let png = bitmap.representation(using: .png, properties: [:])!
        func archive(_ values: [Data]) throws -> Data {
            try PropertyListSerialization.data(fromPropertyList: ["$archiver": "NSKeyedArchiver", "$objects": values],
                                               format: .binary, options: 0)
        }
        try check(try ImageCapture.archivedPNG(archive([png])) == png)
        do {
            _ = try ImageCapture.archivedPNG(archive([png, png]))
            throw Check(line: #line)
        } catch is Paste.Aborted { /* Ambiguous payload. */ }
        try check(try MacIO.ocr(png).uppercased().contains("HELLO"))
        do {
            _ = try MacIO.ocr(Data("not an image".utf8))
            throw Check(line: #line)
        } catch is Paste.Aborted { /* Malformed image. */ }
    }

    private static func socketTests(_ root: URL) throws {
        let directory = root.appendingPathComponent("io-\(getpid())")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        let socketURL = directory.appendingPathComponent("agent.sock")
        let swapped = DispatchSemaphore(value: 0)
        let disconnected = DispatchSemaphore(value: 0)
        let aborted = DispatchSemaphore(value: 0)
        let service = try AgentSocket(directory: directory, handle: { request, deadline, connected in
            if request == Data("cancel".utf8) {
                let board = NSPasteboard.withUniqueName()
                defer { board.releaseGlobally() }
                board.clearContents()
                board.setString("original", forType: .string)
                let item = try Paste.makeItem(["text": "test"], sensitive: true)
                do {
                    _ = try Paste.transaction(board, item: item, deadline: deadline, connected: connected, verify: {
                        if board.string(forType: .string) == "test" {
                            swapped.signal()
                            precondition(disconnected.wait(timeout: deadline) == .success)
                        }
                        return true
                    }, send: { fatalError("Disconnected peer triggered a paste.") }, restored: { _ in })
                } catch is Paste.Aborted {
                    try check(board.string(forType: .string) == "original")
                    aborted.signal()
                }
            }
            return request
        }, report: { fatalError($0) })
        defer { withExtendedLifetime(service) {} }
        do {
            _ = try AgentSocket(directory: directory, handle: { request, _, _ in request }, report: { fatalError($0) })
            throw Check(line: #line)
        } catch AgentSocket.Failure.running { /* A second instance must not take over. */ }
        for (url, expected) in [(directory, 0o700), (socketURL, 0o600)] {
            let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
            try check(attributes[.posixPermissions] as? Int == expected)
        }
        func connectClient() throws -> FileHandle {
            let client = socket(AF_UNIX, SOCK_STREAM, 0)
            try check(client >= 0)
            var address = sockaddr_un()
            address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
            address.sun_family = sa_family_t(AF_UNIX)
            withUnsafeMutableBytes(of: &address.sun_path) { $0.copyBytes(from: socketURL.path.utf8) }
            let connected = withUnsafePointer(to: &address) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    connect(client, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
                }
            }
            try check(connected == 0)
            return FileHandle(fileDescriptor: client, closeOnDealloc: true)
        }
        let request = Data("{\"op\":\"target\"}\n".utf8)
        let handle = try connectClient()
        try handle.write(contentsOf: request)
        try check(try handle.readToEnd() == request)
        let peer = try connectClient()
        try peer.write(contentsOf: Data("cancel\n".utf8))
        try check(swapped.wait(timeout: .now() + 5) == .success)
        try peer.close()
        disconnected.signal()
        try check(aborted.wait(timeout: .now() + 5) == .success)
    }

    static func main() {
        MacIO.runHelperIfNeeded()
        do {
            try clipboardTests()
            try imageTests()
            try socketTests(URL(fileURLWithPath: CommandLine.arguments[1]))
            print("Private pasteboard, format guards, image extraction, OCR helper and IPC passed.")
        } catch {
            print("IO test failed", error)
            exit(1)
        }
    }
}
#endif
