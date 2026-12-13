import BackgroundTasks
import UIKit

@MainActor
final class RefreshDelegate: NSObject, UIApplicationDelegate {
    let model = HistoryModel()
    private var current: BGTask?
    private var job: Task<Void, Never>?

    func application(_ application: UIApplication,
                     didFinishLaunchingWithOptions options: [UIApplication.LaunchOptionsKey: Any]? = nil) -> Bool {
        let registered = BGTaskScheduler.shared.register(forTaskWithIdentifier: RefreshRequest.id, using: .main) { [weak self] task in
            MainActor.assumeIsolated {
                guard let self else { task.setTaskCompleted(success: false); return }
                self.start(task)
            }
        }
        if !registered { model.failure = "Background refresh unavailable. Open Draupnir to import shares." }
        return true
    }

    private func start(_ task: BGTask) {
        guard current == nil else { task.setTaskCompleted(success: false); return }
        current = task
        task.expirationHandler = { [weak self] in
            Task { @MainActor in self?.expire() }
        }
        job = Task {
            let success = await model.backgroundRefresh()
            guard !Task.isCancelled else { return }
            finish(success: success)
        }
    }

    func applicationProtectedDataWillBecomeUnavailable(_ application: UIApplication) {
        expire()
    }

    private func expire() {
        job?.cancel()
        finish(success: false)
    }

    private func finish(success: Bool) {
        current?.expirationHandler = nil
        current?.setTaskCompleted(success: success)
        current = nil
        job = nil
    }
}
