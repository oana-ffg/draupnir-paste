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
    /// What the sheet says once it cannot simply close: a refused item, or
    /// a background refresh iOS would not schedule.
    @State private var outcome: (text: String, failed: Bool)?

    private var attachments: [NSItemProvider] {
        context.inputItems.compactMap { $0 as? NSExtensionItem }.flatMap { $0.attachments ?? [] }
    }

    var body: some View {
        NavigationStack {
            VStack(spacing: 20) {
                Image(systemName: "lock.doc.fill").font(.largeTitle).foregroundStyle(.orange)
                Text("Save to Draupnir").font(.title2.bold())
                Text("Draupnir imports encrypted shares during background refresh or the next time you open it. Possible secrets stay on this device, masked.")
                    .multilineTextAlignment(.center).foregroundStyle(.secondary)
                if let outcome {
                    Text(outcome.text).foregroundStyle(outcome.failed ? .red : .primary)
                    Button("Done") { finish() }.buttonStyle(.borderedProminent)
                } else if saving {
                    ProgressView("Encrypting…")
                } else {
                    Button("Save \(attachments.count) to Draupnir") {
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
                        Button("Cancel") {
                            context.cancelRequest(withError: NSError(domain: NSCocoaErrorDomain, code: NSUserCancelledError))
                        }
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
        defer { saving = false }
        let providers = attachments
        let outbox: Outbox
        do { outbox = try Storage.outbox(initialize: false) }
        catch {
            outcome = (Outbox.describe(error), true)
            return
        }
        let (saved, refusal) = await Input.enqueue(providers, outbox: outbox, source: .share)
        var refresh: String?
        if saved > 0 {
            do { try await RefreshRequest.submit(after: 0) }
            catch { refresh = RefreshRequest.unavailable }
        }
        if let refusal {
            outcome = ("Saved \(saved) of \(providers.count). \(refusal)" + (refresh.map { " " + $0 } ?? ""), true)
        } else if let refresh {
            outcome = ("Saved \(saved). \(refresh)", false)
        } else {
            finish()
        }
    }
}
