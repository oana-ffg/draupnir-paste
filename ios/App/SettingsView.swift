import AVFoundation
import SwiftUI
import VisionKit

struct SettingsView: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var model: HistoryModel
    @State private var movingHistory = false
    @State private var resetting: OutboxKeyMissing?
    @State private var scanning = false
    @State private var manual = ""
    @State private var restoring = false
    @State private var pending: HistoryModel.Change?
    /// The shares a discard confirmation names, fixed when it was shown.
    @State private var discarding: Set<String>?

    var body: some View {
        NavigationStack {
            settings
            .navigationTitle("Settings")
            .toolbar { Button("Done") { dismiss() } }
            .task { await model.loadDevices() }
            .sheet(isPresented: $scanning, onDismiss: {
                if !manual.isEmpty { review(manual); manual = "" }
            }) {
                NavigationStack {
                    Scanner { result in
                        switch result {
                        case .success(let code): manual = code
                        case .failure(let error): model.failure = error.message
                        }
                        scanning = false
                    }
                    .navigationTitle("Scan pairing code")
                    .navigationBarTitleDisplayMode(.inline)
                    .toolbar { Button("Cancel") { scanning = false } }
                }.obscuredWhenInactive()
            }
            .onChange(of: model.sync.access) {
                if case .forget = pending { pending = nil }
            }
            .alert("Confirm sync change", isPresented: Binding(get: { pending != nil }, set: { if !$0 { pending = nil } }), presenting: pending) { change in
                if case .forget = change {
                    Button("Forget pairing", role: .destructive) { Task { await model.configure(change) } }
                } else {
                    Button("Confirm") { Task { await model.configure(change) } }
                }
                Button("Cancel", role: .cancel) {}
            } message: { change in
                Text(confirmation(change))
            }
            .alert("Move the old database aside and start fresh?", isPresented: $movingHistory) {
                Button("Move aside and start fresh", role: .destructive) { Task { await model.setHistoryAside() } }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("The encrypted history and images stay together on this device. They cannot be read without their old key. Draupnir starts a new history and keeps your sync settings.")
            }
            .alert("Reset sharing?", isPresented: Binding(get: { resetting != nil }, set: { if !$0 { resetting = nil } }),
                   presenting: resetting) { missing in
                Button("Discard and reset", role: .destructive) { Task { await model.resetSharing(missing) } }
                Button("Cancel", role: .cancel) {}
            } message: { missing in
                Text("Permanently discard \(missing.files.count) unreadable queued or incomplete file(s) and create a new sharing key? Saved history stays intact.")
            }
            .alert("Discard shares?", isPresented: Binding(get: { discarding != nil }, set: { if !$0 { discarding = nil } }),
                   presenting: discarding) { ids in
                Button("Discard", role: .destructive) { Task { await model.discard(ids) } }
                Button("Cancel", role: .cancel) {}
            } message: { ids in
                Text(ids.count == 1 ? "This permanently removes the encrypted share."
                     : "This permanently removes these \(ids.count) encrypted shares.")
            }
        }
    }

    private var settings: some View {
        Form {
            if let failure = model.failure {
                Section {
                    Text(failure).foregroundStyle(.orange)
                    Button("Dismiss") { model.failure = nil }
                }
            }
            if !model.problems.all.isEmpty {
                Section("Problems") {
                    ForEach(model.problems.all, id: \.self) { entry in
                        VStack(alignment: .leading, spacing: 8) {
                            Text(verbatim: entry.code).font(.caption.monospaced()).foregroundStyle(.secondary)
                            Text(verbatim: entry.message)
                            if !entry.actions.isEmpty {
                                HStack(spacing: 20) {
                                    ForEach(entry.actions, id: \.self) { action($0) }
                                }
                            }
                        }
                    }
                }
            }
            waitingShares
            sync
            if model.account != nil && model.sync.pending == nil { devices }
            Section("Shares") {
                Text("Shares and pastes stay encrypted on this device until Draupnir imports them. Possible secrets are kept on this device only, masked. Detection can miss sensitive content.")
            }
        }
    }

    @ViewBuilder
    private func action(_ action: Problems.Action) -> some View {
        switch action {
        case .acknowledge:
            Button("Dismiss") { Task { await model.acknowledge() } }.buttonStyle(.borderless)
        case .setHistoryAside:
            Button("Move history aside…") { movingHistory = true }.buttonStyle(.borderless)
        case .resetSharing(let missing):
            Button("Reset sharing…", role: .destructive) { resetting = missing }.buttonStyle(.borderless)
        case .retryImports:
            Button("Retry import") { Task { await model.retryImports() } }.buttonStyle(.borderless)
        case .syncNow:
            Button("Sync now") { Task { await model.syncNow() } }.buttonStyle(.borderless).disabled(model.syncing)
        case .forgetPairing:
            Button("Forget pairing…", role: .destructive) { pending = .forget }.buttonStyle(.borderless)
        }
    }

    @ViewBuilder
    private var waitingShares: some View {
        let waiting = model.waiting
        if !waiting.failed.isEmpty {
            Section {
                ForEach(waiting.failed) { share in
                    WaitingShareRow(share: share) {
                        Button("Retry") { Task { await model.retry([share.id]) } }
                        Button("Discard…", role: .destructive) { discarding = [share.id] }
                    }
                }
                if waiting.failed.count > 1 {
                    Button("Discard all \(waiting.failed.count)…", role: .destructive) {
                        discarding = Set(waiting.failed.map(\.id))
                    }
                }
            } header: {
                Text("Shares that could not be imported")
            } footer: {
                Text("They stay encrypted on this device until you retry or discard them.")
            }
        }
        if !waiting.held.isEmpty {
            Section {
                ForEach(waiting.held) { share in
                    WaitingShareRow(share: share) {
                        Button("Keep as private") { Task { await model.keepAsPrivate([share.id]) } }
                        Button("Discard…", role: .destructive) { discarding = [share.id] }
                    }
                }
            } header: {
                Text("Shares from before a pairing change")
            } footer: {
                Text("They were shared while this device used another sync pairing, or before sharing was set up. Kept shares become private clips: they stay on this device until you mark one Not a secret.")
            }
        }
        if !waiting.interrupted.isEmpty {
            Section {
                ForEach(waiting.interrupted) { share in
                    WaitingShareRow(share: share) {
                        Button("Try again") { Task { await model.retry([share.id]) } }
                        Button("Discard…", role: .destructive) { discarding = [share.id] }
                    }
                }
            } header: {
                Text("Interrupted imports")
            } footer: {
                Text("iOS stopped Draupnir twice while importing these, possibly for lack of memory. They are not retried automatically.")
            }
        }
    }

    private var sync: some View {
        Section {
            if model.sync.pending != nil || model.sync.unreadable != nil {
                Button("Check sync storage again") { Task { await model.refresh() } }
            } else if let account = model.account {
                LabeledContent("Relay", value: account.endpoint)
                LabeledContent("This device") {
                    Text(account.deviceID).font(.caption.monospaced()).textSelection(.enabled)
                }
                if model.sync.enabled {
                    Text(model.syncing ? "Syncing…" : model.syncState)
                    Button("Sync now") { Task { await model.syncNow() } }.disabled(model.syncing)
                    Button("Turn off sync") { pending = .disable }
                } else {
                    Button("Turn on sync") { pending = .enable }
                }
                Button("Forget pairing on this device", role: .destructive) { pending = .forget }
            } else if model.sync.stop == nil {
                Picker("Setup", selection: $restoring) {
                    Text("Pair").tag(false)
                    Text("Restore").tag(true)
                }.pickerStyle(.segmented).onChange(of: restoring) { manual = "" }
                Button(restoring ? "Scan recovery copy" : "Scan pairing code", systemImage: "qrcode.viewfinder") {
                    Task {
                        guard DataScannerViewController.isSupported,
                              await AVCaptureDevice.requestAccess(for: .video),
                              DataScannerViewController.isAvailable
                        else {
                            model.failure = "Camera unavailable. Allow camera access or paste the code."
                            return
                        }
                        manual = ""
                        scanning = true
                    }
                }
                SecureField(restoring ? "Recovery configuration" : "Pairing code", text: $manual)
                    .textInputAutocapitalization(.never).autocorrectionDisabled().privacySensitive()
                Button(restoring ? "Review restore" : "Review code") { review(manual); manual = "" }.disabled(manual.isEmpty)
                Text(restoring
                    ? "Use a saved configuration only to recover an existing device. It is reusable. Every copy shares one identity and revocation affects them all."
                    : "Use a one-time code from your own desktop within ten minutes. For a new phone use Pair.")
                    .font(.footnote).foregroundStyle(.secondary)
            }
            if model.configuring { ProgressView() }
        } header: {
            Text(model.sync.enabled ? "Sync on" : "Sync off")
        } footer: {
            Text("Sync eligible history between your devices with end-to-end encryption. Possible secrets stay on this device. Incoming clips appear in History without changing your clipboard.")
        }
        .disabled(model.configuring || !model.ready)
    }

    private var devices: some View {
        Section {
            if let list = model.sync.devices {
                if let failure = list.failure { Text(failure).foregroundStyle(.orange) }
                if !list.confirmed && !list.items.isEmpty { Text("Last known devices. Refresh to confirm.") }
                ForEach(list.items) { device in
                    HStack {
                        VStack(alignment: .leading, spacing: 4) {
                            Text(verbatim: (device.label ?? "Unnamed device") + (device.current ? " · This device" : ""))
                            Text(device.suffix).font(.caption.monospaced())
                            Text(lastSeen(device)).font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Revoke", role: .destructive) { pending = .revoke(device) }
                            .buttonStyle(.borderless).disabled(!list.confirmed || model.loadingDevices)
                    }
                }
            }
            if model.loadingDevices { ProgressView() }
            Button("Check devices on relay") { Task { await model.loadDevices(explicit: true) } }
                .disabled(model.loadingDevices || !model.sync.canCheckDevices)
        } header: {
            Text("Devices")
        } footer: {
            Text("The relay blocks a revoked identity. Every device using it keeps its local history.")
        }
        .disabled(model.configuring)
    }

    private func lastSeen(_ device: Device) -> String {
        guard let time = device.lastSeen else { return "Last seen: unknown" }
        return "Last seen " + Date(timeIntervalSince1970: Double(time)).formatted(.relative(presentation: .named))
    }

    private func confirmation(_ change: HistoryModel.Change) -> String {
        switch change {
        case .join(let pairing):
            let target = "Sync eligible clips with \(pairing.endpoint)? History from other accounts stays local."
            if let identity = pairing.restoring {
                return "Restore identity \(Device.suffix(of: identity))? The configuration is reusable. Revoking this identity affects every copy. " + target
            }
            return "Pair as a new device? " + target
        case .enable:
            return "Resume syncing eligible history with \(model.account?.endpoint ?? "the relay")? History from other accounts stays local."
        case .disable:
            return "Stop automatic sync? The pairing stays on this device."
        case .revoke(let device):
            let name = (device.label ?? "Unnamed device") + " " + device.suffix
            let here = device.current ? " This also forgets the pairing here." : ""
            return "Revoke \(name) on the relay? All devices using that identity stop syncing and keep their local history." + here
        case .forget:
            let warning = model.sync.access == .damagedCredential
                ? "Restart your iPhone and check sync storage again first. This deletes the local credential. " : ""
            return warning + "Forget the pairing here? Its credential stays valid on the relay until another device revokes it. History stays here. Unsent changes for that account wait until you rejoin it."
        }
    }

    private func review(_ raw: String) {
        do {
            let code = try Pairing(raw.trimmingCharacters(in: .whitespacesAndNewlines))
            guard restoring == (code.restoring != nil) else {
                model.failure = restoring ? "Use Pair for a one-time code." : "Use Restore for a reusable configuration."
                return
            }
            pending = .join(code)
        } catch { model.failure = "Use a valid code or recovery copy from your own Draupnir desktop." }
    }
}

private struct Scanner: UIViewControllerRepresentable {
    let finish: @MainActor (Result<String, Problem>) -> Void

    func makeCoordinator() -> ScannerSession { ScannerSession(finish) }
    func makeUIViewController(context: Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(recognizedDataTypes: [.barcode(symbologies: [.qr])],
                                                recognizesMultipleItems: false)
        scanner.delegate = context.coordinator
        return scanner
    }
    /// Start once the scanner is in the view hierarchy.
    func updateUIViewController(_ controller: DataScannerViewController, context: Context) {
        context.coordinator.start { try controller.startScanning() }
    }

    static func dismantleUIViewController(_ controller: DataScannerViewController, coordinator: ScannerSession) {
        coordinator.cancel()
        controller.stopScanning()
    }
}

extension ScannerSession: DataScannerViewControllerDelegate {
    func dataScanner(_ scanner: DataScannerViewController, didAdd addedItems: [RecognizedItem], allItems: [RecognizedItem]) {
        for case .barcode(let barcode) in addedItems {
            if let code = barcode.payloadStringValue {
                scanner.stopScanning()
                finish(.success(code))
                return
            }
        }
    }

    func dataScanner(_ scanner: DataScannerViewController, becameUnavailableWithError error: DataScannerViewController.ScanningUnavailable) {
        finish(.failure(Problem("The QR scanner became unavailable.")))
    }
}

/// One share in the outbox: what it is, when it was shared, why it waits.
private struct WaitingShareRow<Actions: View>: View {
    let share: WaitingShare
    @ViewBuilder let actions: Actions

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title)
            Text(share.reason).font(.footnote).foregroundStyle(.secondary)
            HStack(spacing: 20) { actions }.buttonStyle(.borderless)
        }
    }

    private var title: String {
        let kind = switch share.kind {
        case .image?: "Image"
        case .text?: "Text"
        case .url?: "Link"
        case nil: "Unreadable share"
        }
        guard let created = share.created else { return kind }
        return kind + " · " + created.formatted(date: .abbreviated, time: .shortened)
    }
}
