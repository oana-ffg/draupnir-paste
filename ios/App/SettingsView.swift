import AVFoundation
import SwiftUI
import VisionKit

struct SettingsView: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var model: HistoryModel
    @State private var scanning = false
    @State private var manual = ""
    @State private var pending: HistoryModel.Change?
    @State private var discard = false
    @State private var flagged: FlaggedShare?

    var body: some View {
        NavigationStack {
            Form {
                if let failure = model.failure {
                    Section {
                        Text(failure).foregroundStyle(.orange)
                        Button("Dismiss") { model.failure = nil }
                    }
                }
                if !model.imports.flagged.isEmpty {
                    Section("Potential secrets") {
                        Text("These shares are encrypted on this device. They stay out of history and sync. Check the originals before discarding them.")
                        ForEach(model.imports.flagged) { share in
                            VStack(alignment: .leading, spacing: 6) {
                                Text("\(share.header.source.rawValue) · \(share.header.kind.rawValue)")
                                Text(Date(timeIntervalSince1970: Double(share.header.created)).formatted())
                                    .font(.caption).foregroundStyle(.secondary)
                                Button("Discard this share", role: .destructive) { flagged = share }
                            }
                        }
                    }
                }
                Section {
                    if let account = model.account {
                        Text(account.endpoint)
                        Text(account.deviceID).font(.caption.monospaced()).textSelection(.enabled)
                        if account.enabled {
                            Text(model.syncing ? "Syncing…" : model.syncState)
                            Button("Sync now") { Task { await model.sync() } }.disabled(model.syncing)
                            Button("Turn off sync") { pending = .disable }
                        } else {
                            Button("Enable cloud sync") { pending = .enable }
                        }
                        Button("Revoke this device", role: .destructive) { pending = .revoke }.disabled(model.syncing)
                    } else {
                        Button("Scan pairing code", systemImage: "qrcode.viewfinder") {
                            Task {
                                guard DataScannerViewController.isSupported,
                                      await AVCaptureDevice.requestAccess(for: .video),
                                      DataScannerViewController.isAvailable
                                else {
                                    model.failure = "Camera unavailable. Allow camera access or enter the code manually."
                                    return
                                }
                                manual = ""
                                scanning = true
                            }
                        }
                        SecureField("Private pairing code", text: $manual)
                            .textInputAutocapitalization(.never).autocorrectionDisabled().privacySensitive()
                        Button("Review code") { review(manual); manual = "" }.disabled(manual.isEmpty)
                    }
                    if model.configuring { ProgressView() }
                    if let warning = model.syncWarning { Text(warning).foregroundStyle(.orange) }
                } header: {
                    Text(model.account?.enabled == true ? "Cloud sync on" : "Cloud sync off")
                } footer: {
                    Text("Pair only with a QR code from your own desktop. Encrypted history syncs while open and during background refresh when unlocked. Incoming clips never overwrite your live clipboard.")
                }
                .disabled(model.configuring || !model.ready)
                Section("Encrypted outbox") {
                    Text("Open Draupnir to import immediately if background refresh hasn’t run. Potential secrets stay in the encrypted outbox for review. Detection can miss sensitive content.")
                    if let reason = model.imports.reason {
                        Text("\(model.imports.failed.count) waiting. \(reason)").foregroundStyle(.orange)
                        Button("Retry import") { Task { await model.refresh() } }
                        Button("Discard failed shares", role: .destructive) { discard = true }
                    }
                    if let warning = model.retentionWarning { Text(warning).foregroundStyle(.orange) }
                }
            }
            .navigationTitle("Settings")
            .toolbar { Button("Done") { dismiss() } }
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
                }
            }
            .alert("Confirm cloud sync change", isPresented: Binding(get: { pending != nil }, set: { if !$0 { pending = nil } }), presenting: pending) { change in
                Button("Confirm") { Task { await model.configure(change) } }
                Button("Cancel", role: .cancel) {}
            } message: { change in
                switch change {
                case .join(let pairing):
                    Text("Pair with \(pairing.endpoint) and sync existing and future history? Anyone holding the pairing key can decrypt it.")
                case .enable:
                    Text("Sync existing and future history with \(model.account?.endpoint ?? "")?")
                case .disable:
                    Text("Stop syncing after the current request finishes? This keeps the pairing key on this device.")
                case .revoke:
                    Text("Revoke this device on the server and forget its pairing key? Local history will remain.")
                }
            }
            .alert("Discard this potential secret?", isPresented: Binding(get: { flagged != nil }, set: { if !$0 { flagged = nil } }), presenting: flagged) { share in
                Button("Discard", role: .destructive) { Task { await model.discard([share.id]) } }
                Button("Keep encrypted", role: .cancel) {}
            } message: { _ in
                Text("This permanently removes the selected encrypted share. Draupnir cannot recover it.")
            }
            .alert("Discard failed shares?", isPresented: $discard) {
                Button("Discard", role: .destructive) { Task { await model.discard(model.imports.failed) } }
                Button("Cancel", role: .cancel) {}
            }
        }
    }

    private func review(_ raw: String) {
        do { pending = .join(try Pairing(raw)) }
        catch { model.failure = "Invalid pairing code. Use a code from your own Draupnir desktop." }
    }
}

private struct Scanner: UIViewControllerRepresentable {
    let finish: @MainActor (Result<String, Problem>) -> Void

    func makeCoordinator() -> Coordinator { Coordinator(finish) }
    func makeUIViewController(context: Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(recognizedDataTypes: [.barcode(symbologies: [.qr])],
                                                recognizesMultipleItems: false)
        scanner.delegate = context.coordinator
        Task { @MainActor in
            do { try scanner.startScanning() }
            catch { finish(.failure(Problem("Unable to start the QR scanner."))) }
        }
        return scanner
    }
    func updateUIViewController(_ controller: DataScannerViewController, context: Context) {}
    static func dismantleUIViewController(_ controller: DataScannerViewController, coordinator: Coordinator) {
        controller.stopScanning()
    }

    @MainActor
    final class Coordinator: DataScannerViewControllerDelegate {
        let finish: @MainActor (Result<String, Problem>) -> Void
        init(_ finish: @escaping @MainActor (Result<String, Problem>) -> Void) { self.finish = finish }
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
}
