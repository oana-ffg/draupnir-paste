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
    @State private var outcome: Input.Receipt?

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
                    if outcome.committed {
                        Text("Queued for import: items " + outcome.queued.map(String.init).joined(separator: ", ")
                             + ". These copies remain saved when you close this sheet.")
                    } else { Text("Nothing was saved.").foregroundStyle(.red) }
                    if let reason = outcome.refusal { Text(reason) }
                    Button("Done") { finish(outcome) }.buttonStyle(.borderedProminent)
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
                if !saving && outcome == nil {
                    ToolbarItem(placement: .cancellationAction) {
                        Button("Cancel") {
                            context.cancelRequest(withError: NSError(domain: NSCocoaErrorDomain, code: NSUserCancelledError))
                        }
                    }
                }
            }
        }
        .interactiveDismissDisabled(saving || outcome != nil)
    }

    private func finish(_ receipt: Input.Receipt) {
        if receipt.committed {
            context.completeRequest(returningItems: nil)
        } else {
            context.cancelRequest(withError: Problem(receipt.refusal ?? "Nothing was saved."))
        }
    }

    private func save() async {
        defer { saving = false }
        let providers = attachments
        let outbox: Outbox
        do { outbox = try Storage.outbox.open(initialize: false) }
        catch {
            outcome = Input.Receipt(refusal: Outbox.describe(error))
            return
        }
        var receipt = await Input.enqueue(providers, outbox: outbox, source: .share)
        if receipt.committed {
            do { try await RefreshRequest.submit(after: 0) }
            catch {
                receipt.refusal = [receipt.refusal, RefreshRequest.unavailable].compactMap { $0 }.joined(separator: " ")
            }
        }
        if receipt.refusal != nil { outcome = receipt }
        else { finish(receipt) }
    }
}
