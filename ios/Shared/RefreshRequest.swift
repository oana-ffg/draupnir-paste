#if os(iOS)
import BackgroundTasks

enum RefreshRequest {
    static let id = "com.firefungames.draupnir.ios.refresh"

    /// Both targets submit the same identifier. Only the app handles it.
    static func submit(after delay: TimeInterval) async throws {
        let request = BGAppRefreshTaskRequest(identifier: id)
        request.earliestBeginDate = Date.now.addingTimeInterval(delay)
        #if compiler(>=6.4)
        if #available(iOS 27, *) {
            try await BGTaskScheduler.shared.submitTaskRequest(request)
            return
        }
        #endif
        try BGTaskScheduler.shared.submit(request)
    }
}
#endif
