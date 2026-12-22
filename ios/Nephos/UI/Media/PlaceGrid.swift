import SwiftUI

struct PlaceGrid: View {
    let place: PlaceIndex.Place
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.scenePhase) private var scenePhase
    @State private var library: LocalMediaLibrary?
    @State private var selected: LocalMediaItem?

    var body: some View {
        Group {
            if let library, !library.items.isEmpty {
                grid(library)
                    .fullScreenCover(item: $selected) { item in
                        MediaViewer(item: item, library: library)
                    }
            } else if library == nil {
                ProgressView()
            } else {
                ContentUnavailableView("No media available", systemImage: "photo.on.rectangle")
            }
        }
        .background(MediaStyle.background)
        .onChange(of: place.identifiers, initial: true) { _, identifiers in
            selected = nil
            library?.stopPreheating()
            let scoped = LocalMediaLibrary(identifiers: identifiers)
            scoped.refresh()
            library = scoped
        }
        .onChange(of: scenePhase) { _, phase in
            if phase == .active { library?.refreshAuthorization() }
        }
        .onDisappear { library?.stopPreheating() }
    }

    private func grid(_ library: LocalMediaLibrary) -> some View {
        ScrollView {
            LazyVGrid(
                columns: [GridItem(.adaptive(minimum: dynamicTypeSize.isAccessibilitySize ? 150 : 100), spacing: 2)],
                spacing: 2
            ) {
                ForEach(library.items) { item in
                    Button {
                        selected = item
                    } label: {
                        Color.clear.aspectRatio(1, contentMode: .fit).overlay {
                            MediaThumbnail(item: item, manager: library.images, library: library)
                        }
                        .clipped()
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(item.isLivePhoto ? "Live Photo" : item.kind == .video ? "Video" : "Photo")
                    .accessibilityValue(
                        item.capturedAt?.formatted(date: .abbreviated, time: .shortened) ?? "Date unknown"
                    )
                    .accessibilityHint("Opens the media viewer.")
                    .accessibilityIdentifier("places.item")
                    .onAppear {
                        if item.id == library.items.last?.id { library.loadMore() }
                    }
                }
            }
        }
    }
}
