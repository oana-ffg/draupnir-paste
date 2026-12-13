import SwiftUI

final class ShareViewController: UIViewController {
    override func viewDidLoad() {
        super.viewDidLoad()
        guard let context = extensionContext else { return }
        let controller = UIHostingController(rootView: ShareView(context: context))
        addChild(controller)
        controller.view.frame = view.bounds
        controller.view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        view.addSubview(controller.view)
        controller.didMove(toParent: self)
    }
}

private struct ShareView: View {
    let context: NSExtensionContext
    @State private var saving = false
    @State private var saved = 0
    @State private var failure: String?

    private var attachments: [NSItemProvider] {
        context.inputItems.compactMap { $0 as? NSExtensionItem }.flatMap { $0.attachments ?? [] }
    }

    var body: some View {
        NavigationStack {
            VStack(spacing: 20) {
                Image(systemName: "lock.doc.fill").font(.largeTitle).foregroundStyle(.orange)
                Text("Save to Draupnir").font(.title2.bold())
                Text("Draupnir imports encrypted shares during background refresh or the next time you open it. Potential secrets stay encrypted for review in Settings.")
                    .multilineTextAlignment(.center).foregroundStyle(.secondary)
                if let failure {
                    Text(failure).foregroundStyle(.red)
                    Button("Close") { finish() }
                } else if saving {
                    ProgressView("Encrypted \(saved) of \(attachments.count)")
                } else {
                    Button("Save \(attachments.count) to outbox") {
                        saving = true
                        Task { await save() }
                    }
                    .buttonStyle(.borderedProminent)
                }
            }
            .padding(28)
            .toolbar {
                if !saving {
                    ToolbarItem(placement: .cancellationAction) {
                        Button("Cancel") { context.cancelRequest(withError: CancellationError()) }
                    }
                }
            }
        }
        .interactiveDismissDisabled(saving)
    }

    private func finish() {
        context.completeRequest(returningItems: nil)
    }

    private func save() async {
        do {
            let outbox = try Storage.outbox(initialize: false)
            let providers = attachments
            guard (1...10).contains(providers.count) else { throw Problem("Choose 1 to 10 attachments.") }
            for provider in providers {
                try await Input.enqueue(provider, outbox: outbox, source: .share)
                saved += 1
            }
            do { try await RefreshRequest.submit(after: 0) }
            catch {
                failure = "Saved \(saved). Background refresh unavailable. Open Draupnir to import."
                return
            }
            finish()
        } catch {
            failure = "\(saved) saved. " + ((error as? Problem)?.message ?? "Could not encrypt this attachment.")
        }
    }
}
