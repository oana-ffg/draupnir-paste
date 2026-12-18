import SwiftUI
import UniformTypeIdentifiers

extension Color {
    static let midnight = Color(red: 16/255, green: 23/255, blue: 38/255)
    static let card = Color(red: 32/255, green: 45/255, blue: 67/255)
    static let gold = Color(red: 1, green: 206/255, blue: 115/255)
    static let ice = Color(red: 242/255, green: 245/255, blue: 1)
    static let muted = Color(red: 169/255, green: 182/255, blue: 206/255)
}

@main
struct Draupnir: App {
    @UIApplicationDelegateAdaptor(RefreshDelegate.self) private var delegate
    @Environment(\.scenePhase) private var phase

    var body: some Scene {
        WindowGroup {
            HistoryView(model: delegate.model)
                .preferredColorScheme(.dark)
                .tint(.gold)
                .onChange(of: phase) {
                    if phase == .background { delegate.model.endVisit() }
                    else if phase != .active { delegate.model.becameInactive() }
                }
                .task(id: phase) {
                    if phase == .background {
                        await delegate.model.scheduleRefresh()
                    }
                }
                .obscuredWhenInactive()
        }
    }
}

/// Covers content whenever the scene is not active. Sheets appear above the
/// root view's overlay, so each applies it too.
private struct Obscured: ViewModifier {
    @Environment(\.scenePhase) private var phase

    func body(content: Content) -> some View {
        content.overlay {
            if phase != .active {
                Color.midnight.ignoresSafeArea()
                    .overlay(Image(systemName: "lock.fill").font(.largeTitle).foregroundStyle(Color.gold))
            }
        }
    }
}

extension View {
    func obscuredWhenInactive() -> some View { modifier(Obscured()) }
}

/// Search, except on the Private board: a match there would confirm a
/// guess about a masked clip.
private struct HistorySearch: ViewModifier {
    @ObservedObject var model: HistoryModel

    @ViewBuilder
    func body(content: Content) -> some View {
        if model.board == .private {
            content
        } else {
            content.searchable(text: $model.query, placement: .navigationBarDrawer(displayMode: .always),
                               prompt: "Search history, boards and OCR")
        }
    }
}

private struct HistoryView: View {
    @Environment(\.scenePhase) private var phase
    @ObservedObject var model: HistoryModel
    @State private var settings = false
    @State private var editing: Clip?
    @State private var deleting: Clip?

    var body: some View {
        NavigationStack {
            VStack(spacing: 0) {
                boards
                if let failure = model.failure {
                    Button { model.failure = nil } label: {
                        HStack { Text(failure); Spacer(); Image(systemName: "xmark.circle") }
                            .foregroundStyle(.orange).padding(.horizontal)
                    }
                }
                if !model.problems.all.isEmpty {
                    Button { settings = true } label: {
                        Label(model.problems.all.count == 1 ? "1 problem needs attention"
                                : "\(model.problems.all.count) problems need attention",
                              systemImage: "exclamationmark.triangle.fill")
                            .font(.subheadline.bold()).foregroundStyle(.orange).padding(.horizontal)
                    }
                }
                switch model.phase {
                case .closed: Color.midnight
                case .visible: history
                case .openFailed:
                    Button("Try again") { Task { await model.refresh(userInitiated: true) } }
                        .frame(maxHeight: .infinity)
                case .loadFailed:
                    Button("Retry history") { Task { await model.load() } }.frame(maxHeight: .infinity)
                case .opening, .loading: ProgressView().frame(maxHeight: .infinity)
                }
                HStack {
                    Label(model.syncState, systemImage: model.syncing ? "arrow.triangle.2.circlepath" : "lock.shield")
                        .foregroundStyle(Color.muted).font(.footnote)
                    Spacer()
                    PasteButton(supportedContentTypes: [.image, .url, .plainText]) { providers in
                        Task { await model.paste(providers) }
                    }
                    .disabled(!model.ready)
                }
                .padding()
            }
            .background(Color.midnight)
            .toolbar {
                ToolbarItem(placement: .topBarLeading) {
                    if model.sync.enabled {
                        if model.syncing {
                            ProgressView().accessibilityLabel("Syncing")
                        } else {
                            Button("Sync now", systemImage: "arrow.triangle.2.circlepath") {
                                Task { await model.syncNow() }
                            }
                            .disabled(model.configuring)
                        }
                    }
                }
                ToolbarItem(placement: .topBarTrailing) {
                    Button("Settings", systemImage: "gearshape") { settings = true }
                }
            }
            .navigationTitle("Draupnir")
            .navigationBarTitleDisplayMode(.inline)
            .modifier(HistorySearch(model: model))
            .task(id: phase == .active ? model.unlockRevision : nil) {
                if phase == .active { await model.run() }
            }
            .onChange(of: model.listVisible) {
                if !model.listVisible { editing = nil; deleting = nil }
            }
            .task(id: model.query) {
                do {
                    try await Task.sleep(for: .milliseconds(160))
                    await model.load()
                } catch is CancellationError { return }
                catch { model.failure = error.localizedDescription }
            }
            .onChange(of: model.board) { Task { await model.load() } }
            .sheet(isPresented: $settings) { SettingsView(model: model).obscuredWhenInactive() }
            .sheet(item: $editing) { EditView(model: model, clip: $0).obscuredWhenInactive() }
            .sheet(item: Binding(get: { model.detail }, set: { if $0 == nil { model.closeDetail() } })) {
                DetailView(model: model, detail: $0).obscuredWhenInactive()
            }
            .alert("Delete from history?", isPresented: Binding(get: { deleting != nil }, set: { if !$0 { deleting = nil } }), presenting: deleting) { item in
                Button("Delete", role: .destructive) { Task { await model.delete(item) } }
                Button("Cancel", role: .cancel) {}
            } message: { clip in
                Text(clip.isPrivate ? "Remove this private clip from this device?"
                     : "Remove this clip here? For synced history, deletion can reach other devices on the next sync with its account.")
            }
            .overlay(alignment: .bottom) {
                if let message = model.message {
                    Text(message).padding(.horizontal).padding(.vertical, 10)
                        .background(Color.gold, in: Capsule()).foregroundStyle(Color.midnight).bold()
                        .padding(.bottom, 80).allowsHitTesting(false)
                        .task(id: message) {
                            do {
                                try await Task.sleep(for: .seconds(3))
                                model.message = nil
                            } catch is CancellationError { return }
                            catch { model.failure = error.localizedDescription }
                        }
                }
            }
        }
    }

    private var boards: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack {
                board(.all, "History")
                board(.pinned, "Pinned")
                ForEach(model.labels, id: \.self) { board(.label($0), "#\($0)") }
                board(.staged, "Staged")
                board(.private, "Private")
            }.padding()
        }
    }

    private func board(_ id: Board, _ title: String) -> some View {
        let selected = id == model.board
        return Button {
            model.board = id
        } label: {
            Text(title).lineLimit(1).font(.subheadline.bold()).padding(.horizontal, 16).padding(.vertical, 9)
                .foregroundStyle(selected ? Color.midnight : .ice)
                .background(selected ? Color.gold : Color.card, in: Capsule())
        }
        .accessibilityAddTraits(selected ? .isSelected : [])
    }

    private var history: some View {
        ScrollView {
            LazyVStack(spacing: 12) {
                if model.board == .private {
                    Text("Private clips are masked and kept on this device only. There is no search here.")
                        .font(.footnote).foregroundStyle(Color.muted)
                }
                let loadingRow = model.loadingRow
                if model.clips.isEmpty && loadingRow == nil {
                    ContentUnavailableView(
                        model.query.isEmpty ? "No clips yet" : "No results",
                        systemImage: "doc.on.clipboard",
                        description: Text(model.query.isEmpty ? "Use Paste or share to Draupnir from another app. Tap a clip to copy it." : "Try another search or board.")
                    ).padding(.top, 40)
                }
                ForEach(Array(model.clips.enumerated()), id: \.element.id) { index, clip in
                    if index == loadingRow { loadingOlder }
                    HStack(alignment: .top) {
                        Button { Task { await model.copy(clip) } } label: { card(clip) }
                            .buttonStyle(.plain)
                            .accessibilityHint("Copies this item")
                        Menu { actions(clip) } label: {
                            Image(systemName: "ellipsis.circle").font(.title2).frame(width: 44, height: 44)
                        }.accessibilityLabel("Clip actions")
                    }
                    .padding(12)
                    .background(Color.card, in: RoundedRectangle(cornerRadius: 12))
                }
                if loadingRow == model.clips.count { loadingOlder }
                if model.hasMore { Button("Load more") { Task { await model.load(more: true) } } }
            }
            .padding(.horizontal)
        }
        .refreshable { await model.refresh(userInitiated: true) }
    }

    /// Not a clip: nothing to copy, select or act on.
    private var loadingOlder: some View {
        HStack(spacing: 8) {
            ProgressView()
            Text("Loading older items…")
        }
        .font(.subheadline).foregroundStyle(Color.muted)
        .frame(maxWidth: .infinity).padding(12)
        .accessibilityElement(children: .combine)
    }

    @ViewBuilder
    private func actions(_ clip: Clip) -> some View {
        Button("Inspect…", systemImage: "eye") { Task { await model.inspect(clip) } }
        if clip.isPrivate {
            Button("Copy for one minute", systemImage: "doc.on.doc") { Task { await model.copy(clip) } }
        } else {
            Button("Copy original", systemImage: "doc.on.doc") { Task { await model.copy(clip) } }
            if !clip.isImage {
                Button("Copy plain text") { Task { await model.copy(clip, mode: "plain") } }
                Button("Strip markup and copy") { Task { await model.copy(clip, mode: "strip") } }
            }
            Button("Pin or label", systemImage: "pin") { editing = clip }
        }
        Button("Delete", systemImage: "trash", role: .destructive) { deleting = clip }
    }

    private func card(_ clip: Clip) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Circle().fill(clip.remote ? Color.cyan : .gold).frame(width: 8, height: 8)
                Text("\(clip.device) · \(clip.source)").lineLimit(1)
                Spacer()
                Text(Date(timeIntervalSince1970: Double(clip.created)), style: .relative)
            }.font(.caption).foregroundStyle(Color.muted)
            if clip.isPrivate {
                Label(clip.masked, systemImage: "eye.slash").font(.subheadline).foregroundStyle(Color.muted)
            } else if clip.isImage {
                ClipThumbnail(thumbnails: model.thumbnails, clip: clip)
            } else {
                Text(verbatim: clip.text).multilineTextAlignment(.leading).lineLimit(5)
            }
            if clip.pinned || !clip.label.isEmpty || !clip.agent.isEmpty {
                HStack {
                    if clip.pinned { Image(systemName: "pin.fill") }
                    if !clip.label.isEmpty { Text(clip.label) }
                    if !clip.agent.isEmpty { Text("\(clip.agent) · \(clip.purpose)") }
                }.lineLimit(2).font(.caption.bold()).foregroundStyle(Color.gold)
            }
        }
        .foregroundStyle(Color.ice)
        .padding(.vertical, 4)
        .frame(maxWidth: .infinity, alignment: .leading).contentShape(Rectangle())
    }
}

/// A card's preview. Previews are cached by `Thumbnails`, so a card that
/// scrolls back into view rechecks privacy before using cached pixels.
private struct ClipThumbnail: View {
    @Environment(\.scenePhase) private var phase
    let thumbnails: Thumbnails
    let clip: Clip
    @State private var image: CGImage?
    @State private var failure: String?

    var body: some View {
        ZStack {
            if let image {
                Image(decorative: image, scale: 1)
                    .resizable().scaledToFit()
            } else if let failure {
                Label(failure, systemImage: "exclamationmark.triangle")
                    .font(.subheadline).foregroundStyle(Color.muted).padding()
            } else {
                ProgressView("Loading image")
            }
        }
        .frame(maxWidth: .infinity)
        .frame(height: 176)
        .background(Color.midnight.opacity(0.55), in: RoundedRectangle(cornerRadius: 8))
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(failure ?? "\(clip.kind.uppercased()) image")
        .task(id: phase) {
            guard phase == .active else {
                if phase == .background { image = nil }
                return
            }
            do {
                let loaded = try await thumbnails.image(for: clip)
                try Task.checkCancellation()
                image = loaded
                failure = nil
            } catch is CancellationError { return }
            catch {
                guard !Task.isCancelled else { return }
                image = nil
                failure = readable(error)
            }
        }
        .onDisappear { image = nil }
    }
}

private struct EditView: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var model: HistoryModel
    let clip: Clip
    @State private var pinned = false
    @State private var label = ""

    private var trimmed: String { label.trimmingCharacters(in: .whitespacesAndNewlines) }

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    Toggle("Pinned", isOn: $pinned).tint(.gold)
                    TextField("Board label", text: $label).autocorrectionDisabled()
                    if !model.labels.isEmpty {
                        Menu("Choose existing board") {
                            ForEach(model.labels, id: \.self) { name in Button(name) { label = name } }
                        }
                    }
                } footer: {
                    Text("Pinned or labeled items stay in history until you delete them or remove both settings.")
                }
            }
            .navigationTitle("Pinboards")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Cancel") { dismiss() } }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Save") {
                        let value = trimmed
                        Task { await model.edit(clip, pinned: pinned, label: value) }
                        dismiss()
                    }
                    .disabled(trimmed.utf8.count > 128)
                }
            }
            .onAppear { pinned = clip.pinned; label = clip.label }
        }.presentationDetents([.medium, .large])
    }
}
