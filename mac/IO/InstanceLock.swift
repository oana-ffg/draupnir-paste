import Darwin
import Foundation

/// The single-instance lock: an exclusive lock on Draupnir's private data
/// directory, held while the process runs. Take it before opening history.
final class InstanceLock {
    enum Failure: LocalizedError {
        case directory, running
        var errorDescription: String? {
            switch self {
            case .directory: return "Draupnir requires a private application support directory."
            case .running: return "Another copy of Draupnir is already running."
            }
        }
    }

    let directory: URL
    /// The locked directory, for paths relative to it.
    let descriptor: Int32

    /// Creates the directory (mode 0700) when it does not exist yet.
    init(directory: URL) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        let descriptor = open(directory.path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
        guard descriptor >= 0 else { throw Failure.directory }
        var info = stat()
        guard fstat(descriptor, &info) == 0, info.st_uid == geteuid(), fchmod(descriptor, 0o700) == 0 else {
            close(descriptor)
            throw Failure.directory
        }
        guard flock(descriptor, LOCK_EX | LOCK_NB) == 0 else {
            close(descriptor)
            throw Failure.running
        }
        self.directory = directory
        self.descriptor = descriptor
    }

    deinit { close(descriptor) }
}
