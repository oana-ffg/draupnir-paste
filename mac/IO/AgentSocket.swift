import Darwin
import Foundation

/// One bounded request per same-user connection, in the directory the
/// instance lock holds. The lock stays alive until the last in-flight
/// operation and the listener have both stopped.
final class AgentSocket {
    enum Failure: LocalizedError {
        case path, listen, connection, oversized
        var errorDescription: String? {
            switch self {
            case .path: return "The agent socket path is too long."
            case .listen: return "Could not open the local agent socket."
            case .connection: return "Agent connection closed or timed out."
            case .oversized: return "Agent request exceeds 1 MiB."
            }
        }
    }

    private let listener: DispatchSourceRead
    private static let limit = 1024 * 1024 - 1 // Reserve the newline.

    typealias Handler = (Data, DispatchTime, _ connected: () -> Bool) throws -> Data

    init(lock: InstanceLock, requestBudget: DispatchTimeInterval = .seconds(5),
         accepted: @escaping () -> Void = {}, handler: @escaping () -> Handler,
         report: @escaping (String) -> Void) throws {
        let directory = lock.descriptor
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        var bound = false
        var started = false
        defer {
            if !started {
                if fd >= 0 { close(fd) }
                if bound { unlinkat(directory, "agent.sock", 0) }
            }
        }
        var info = stat()
        guard fd >= 0, fcntl(fd, F_SETFD, FD_CLOEXEC) == 0, fcntl(fd, F_SETFL, O_NONBLOCK) == 0
        else { throw Failure.listen }

        let path = Array(lock.directory.appendingPathComponent("agent.sock").path.utf8) + [UInt8(0)]
        var address = sockaddr_un()
        address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        address.sun_family = sa_family_t(AF_UNIX)
        guard path.count <= MemoryLayout.size(ofValue: address.sun_path) else { throw Failure.path }
        withUnsafeMutableBytes(of: &address.sun_path) { $0.copyBytes(from: path) }
        if fstatat(directory, "agent.sock", &info, AT_SYMLINK_NOFOLLOW) == 0 {
            guard info.st_mode & S_IFMT == S_IFSOCK, info.st_uid == geteuid(),
                  unlinkat(directory, "agent.sock", 0) == 0 else { throw Failure.listen }
        } else if errno != ENOENT { throw Failure.listen }
        bound = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size)) == 0
            }
        }
        guard bound, fchmodat(directory, "agent.sock", 0o600, 0) == 0, listen(fd, 8) == 0
        else { throw Failure.listen }

        listener = DispatchSource.makeReadSource(fileDescriptor: fd, queue: DispatchQueue(label: "Draupnir.agent"))
        listener.setCancelHandler {
            close(fd)
            // Holding `lock` here keeps the directory locked until the socket is gone.
            if unlinkat(lock.descriptor, "agent.sock", 0) != 0 { report("Could not clean up the agent socket.") }
        }
        listener.setEventHandler {
            // Bind before the non-blocking accept. A lock or stop during
            // accept, peer checks or the frame read must invalidate the request.
            let handle = handler()
            let client = accept(fd, nil, nil)
            guard client >= 0 else {
                if errno != EAGAIN && errno != EINTR { report("Could not accept an agent connection.") }
                return
            }
            defer { close(client) }
            var uid: uid_t = 0, gid: gid_t = 0
            var enabled: Int32 = 1
            guard getpeereid(client, &uid, &gid) == 0, uid == geteuid(),
                  fcntl(client, F_SETFD, FD_CLOEXEC) == 0, fcntl(client, F_SETFL, O_NONBLOCK) == 0,
                  setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &enabled, 4) == 0 else { return }
            autoreleasepool {
                let deadline = DispatchTime.now() + requestBudget
                let reply: Data
                do {
                    accepted()
                    let request = try Self.read(client, deadline)
                    let data = try handle(request, deadline) {
                        // One request per connection. After the newline a healthy peer
                        // waits for its reply. EOF, extra input, HUP and errors all
                        // cancel a pending paste, including time spent in the backlog.
                        var peer = pollfd(fd: client, events: Int16(POLLIN), revents: 0)
                        return poll(&peer, 1, 0) == 0
                    }
                    guard data.count <= Self.limit else { throw Failure.oversized }
                    reply = data
                } catch Failure.connection {
                    return // Client disconnected. Never log the body.
                } catch {
                    reply = Data(#"{"ok":false,"error":"Agent request failed or exceeded limits.","code":"error"}"#.utf8)
                }
                // An expired request still has a definite answer. Delivery and
                // restoration may also have outlasted the request deadline.
                let writeDeadline = DispatchTime.now() + .milliseconds(500)
                (reply + [10]).withUnsafeBytes { bytes in
                    var offset = 0
                    while offset < bytes.count && Self.ready(client, Int16(POLLOUT), writeDeadline) {
                        let count = send(client, bytes.baseAddress! + offset, bytes.count - offset, 0)
                        guard count > 0 else { return } // Peer disconnected.
                        offset += count
                    }
                }
            }
        }
        started = true
        listener.resume()
    }

    deinit { listener.cancel() }

    private static func ready(_ fd: Int32, _ events: Int16, _ deadline: DispatchTime) -> Bool {
        let now = DispatchTime.now()
        guard now < deadline else { return false }
        let remaining = (deadline.uptimeNanoseconds - now.uptimeNanoseconds) / 1_000_000
        var descriptor = pollfd(fd: fd, events: events, revents: 0)
        return poll(&descriptor, 1, Int32(remaining)) > 0 && descriptor.revents & events != 0
    }

    private static func read(_ fd: Int32, _ deadline: DispatchTime) throws -> Data {
        var request = Data()
        var bytes = [UInt8](repeating: 0, count: 8192)
        while ready(fd, Int16(POLLIN), deadline) {
            let n = recv(fd, &bytes, bytes.count, 0)
            guard n > 0 else { throw Failure.connection }
            let chunk = bytes.prefix(n).prefix { $0 != 10 }
            guard request.count + chunk.count <= limit else { throw Failure.oversized }
            request.append(contentsOf: chunk)
            if chunk.count < n { return request }
        }
        throw Failure.connection
    }
}
