import SwiftUI

struct DetailView: View {
    @ObservedObject var model: HistoryModel
    let detail: HistoryModel.Detail
    @State private var confirming = false
    @State private var zoom: CGFloat = 1

    var body: some View {
        NavigationStack {
            if model.detail?.id == detail.id {
                VStack {
                    if let image = detail.image {
                        GeometryReader { area in
                            let width = CGFloat(image.width)
                            let height = CGFloat(image.height)
                            let fit = min(area.size.width / width, area.size.height / height)
                            ScrollView([.horizontal, .vertical]) {
                                Image(decorative: image, scale: 1)
                                    .resizable()
                                    .frame(width: width * fit * zoom, height: height * fit * zoom)
                            }
                            .safeAreaInset(edge: .bottom) {
                                HStack {
                                    Button("Zoom out", systemImage: "minus.magnifyingglass") { zoom = max(1, zoom / 2) }
                                        .disabled(zoom == 1)
                                    Spacer()
                                    Button("Zoom in", systemImage: "plus.magnifyingglass") { zoom *= 2 }
                                        .disabled(fit * zoom >= 2)
                                }.padding()
                            }
                        }
                    } else {
                        ScrollView {
                            VStack(alignment: .leading, spacing: 16) {
                                Text(verbatim: detail.item.text)
                                if let markup = detail.markup {
                                    Divider()
                                    Text("Original markup").bold()
                                    Text(verbatim: markup).font(.body.monospaced())
                                }
                            }.frame(maxWidth: .infinity, alignment: .leading).padding()
                        }
                    }
                    if detail.item.isPrivate {
                        Button("Not a secret…") { confirming = true }
                            .buttonStyle(.bordered).padding()
                            .alert("Move to ordinary history?", isPresented: $confirming) {
                                Button("Not a secret", role: .destructive) {
                                    Task { await model.declassify(detail) }
                                }
                                Button("Cancel", role: .cancel) {}
                            } message: {
                                Text("The entire clip will be visible without authentication. Eligible clips can sync to other devices when sync is on, including if you turn it on later.")
                            }
                    }
                }
                .navigationTitle(detail.item.isPrivate ? "Possible secret" : "Clip")
                .navigationBarTitleDisplayMode(.inline)
                .toolbar { Button("Done") { model.closeDetail() } }
            }
        }
    }
}
