import CoreImage
import CryptoKit
import Foundation
import ImageIO
import SQLite3
import UniformTypeIdentifiers

@main
struct Tests {
    /// Like `precondition`, but evaluated eagerly, so conditions may `try` and `await`.
    static func expect(_ condition: Bool, _ message: @autoclosure () -> String = "",
                       file: StaticString = #fileID, line: UInt = #line) {
        if !condition { fatalError(message(), file: file, line: line) }
    }

    static func reject(_ action: () throws -> Void) {
        do {
            try action()
            fatalError("Expected data to be rejected")
        } catch { /* The rejection is the test assertion. */ }
    }

    /// The core fails with exactly this code.
    static func reject(_ code: CoreError.Code, _ action: () throws -> Void) {
        do {
            try action()
            fatalError("Expected the core to fail with \(code.rawValue)")
        } catch let error as CoreError {
            expect(error.code == code, "Expected \(code.rawValue), got \(error.code.rawValue)")
        } catch { fatalError("Expected a core failure, got \(error)") }
    }

    static func main() async throws {
        let directory = URL(filePath: CommandLine.arguments[1], directoryHint: .isDirectory)
        try await damagedJournal(directory)
        try await interruptedActivation(directory)
        try await lostSharingKey(directory)
        try await historyGoneBeforeDelete(directory)
        try await deferredDeletion(directory)
        try await textFiles(directory)
        try await backgroundOpen(directory)
        try await clearHistoryOnLock(directory)
        try await boundedRelayPause(directory)
        try await firstSharingKey(directory)
        try await cleanupAfterKeep(directory)
        try await scannerDelivery(directory)
        try await pausedDeviceRetry(directory)
        try await unlockWhileActive(directory)
        try await dismissedFirstLoad(directory)
        try await supersededFirstLoad(directory)
        try await interruptedOpenRetry(directory)
        try await interruptedJournalForget(directory)
        try await unexpectedQueueFolders(directory)
        try await validateSharingReset(directory)
        try await unavailablePairing(directory)
        try await pairingDecodeRecovery(directory)
        try await endedRefreshPreservesBackoff(directory)
        try await cancelAtFirstPage(directory)
        try await swappedShareDirectory(directory)
        try await privacy(directory)
        try await offAndStopped(directory)
        try await timingAndHealth(directory)
        try await inFlight(directory)
        try await loadingHistory(directory)
        try await transitions(directory)
        try packaging()
        try await recovery(directory)
        try outbox(directory.appending(path: "outbox"))
        try await input(directory.appending(path: "input"))
        try await providers(directory.appending(path: "providers"))
        try pairing()
        schedule()
        cache()
        try images()
        try await refresh()
        try await integration(directory.appending(path: "integration"))
        print("Draupnir iOS outbox, share, image, pairing, sync policy, preview and Rust bridge checks passed")
    }

    static func folder(_ url: URL) throws -> URL {
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: false)
        return url
    }
}
