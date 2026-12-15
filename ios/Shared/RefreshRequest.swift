enum RefreshRequest {
    /// A message for an unexpected scheduling failure, such as the user
    /// denying background launches for Draupnir.
    static let unavailable = "Background refresh could not be scheduled. Shares import and history syncs when you open Draupnir."
}

#if os(iOS)
import BackgroundTasks

extension RefreshRequest {
    static let id = "com.firefungames.draupnir.ios.refresh"

    /// Both targets submit the same identifier. Only the app handles it.
    /// iOS declining by design is not a failure: with Background App Refresh
    /// off, or in an extension type that cannot schedule, it reports
    /// `unavailable`, and `tooManyPendingTaskRequests` means one is already
    /// waiting. The app imports and syncs whenever it is opened.
    static func submit(after delay: TimeInterval) async throws {
        let request = BGAppRefreshTaskRequest(identifier: id)
        request.earliestBeginDate = Date.now.addingTimeInterval(delay)
        do {
            #if compiler(>=6.4)
            if #available(iOS 27, *) {
                try await BGTaskScheduler.shared.submitTaskRequest(request)
                return
            }
            #endif
            try BGTaskScheduler.shared.submit(request)
        } catch let error as BGTaskScheduler.Error
                    where [.unavailable, .tooManyPendingTaskRequests].contains(error.code) {
            return
        }
    }
}
#endif
