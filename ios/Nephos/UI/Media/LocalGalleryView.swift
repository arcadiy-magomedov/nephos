import Photos
import SwiftUI

@MainActor
struct LocalGalleryView: View {
    let session: SignInModel
    let signOut: () -> Void
    private let uploads = UploadModel.shared
    @Environment(\.openURL) private var openURL
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    let library: LocalMediaLibrary
    let gallery: GalleryModel
    @State private var selected: LocalMediaItem?
    @State private var managingAccess = false

    init(session: SignInModel, library: LocalMediaLibrary, gallery: GalleryModel, signOut: @escaping () -> Void) {
        self.session = session
        self.signOut = signOut
        self.library = library
        self.gallery = gallery
    }

    var body: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 20) {
                LibraryUploadProgress(uploads: uploads)
                if !session.message.isEmpty { connectionNotice }
                if library.authorization == .limited {
                    HStack {
                        Text("Showing selected Photos").font(.subheadline)
                        Spacer()
                        Button("Manage") { managingAccess = true }
                            .frame(minHeight: 44)
                            .accessibilityIdentifier("gallery.manageAccess")
                    }
                    .foregroundStyle(MediaStyle.secondary)
                }
                filters
                if !library.hasAccess && library.filter != .shared {
                    permissionState
                }
                if !gallery.timeline.items.isEmpty {
                    chronology
                } else if gallery.loading {
                    ProgressView().frame(maxWidth: .infinity)
                } else if gallery.error == nil && gallery.next == nil
                    && (library.hasAccess || library.filter == .shared)
                {
                    ContentUnavailableView(
                        emptyTitle,
                        systemImage: "photo.on.rectangle",
                        description: Text("Photos and videos available in this view will appear here.")
                    )
                    .padding(.top, 40)
                }
                if let error = gallery.error {
                    Text(error).font(.footnote)
                    Button("Retry") { Task { await gallery.fetch(session: session) } }
                }
                if (gallery.next != nil && gallery.error == nil) || library.hasMore {
                    Button("Load more") { loadMore() }
                        .frame(maxWidth: .infinity, minHeight: 44)
                        .disabled(gallery.loading && !library.hasMore)
                }
            }
            .padding(.horizontal, 16)
            .padding(.top, 12)
            .padding(.bottom, 20)
        }
        .background(MediaStyle.background)
        .foregroundStyle(MediaStyle.text)
        .tint(MediaStyle.accent)
        .navigationTitle("Timeline")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar {
            ToolbarItem(placement: .topBarTrailing) {
                LibraryOptions(library: library, managingAccess: $managingAccess, signOut: signOut)
            }
        }
        .background {
            LimitedPhotosPicker(isPresented: $managingAccess) { library.inventoryChanged() }
                .frame(width: 0, height: 0)
        }
        .fullScreenCover(item: $selected) { item in
            MediaViewer(item: item, library: library, gallery: gallery)
        }
        .onDisappear { library.stopPreheating() }
        .refreshable {
            library.refresh()
            await gallery.refresh(session: session)
        }
    }

    private var emptyTitle: String {
        switch library.filter {
        case .all: "No media"
        case .videos: "No videos"
        case .photos: "No photos"
        case .shared: "No shared media"
        }
    }

    private func loadMore() {
        Task { await gallery.loadMore(library: library, session: session) }
    }

    private var filters: some View {
        ViewThatFits(in: .horizontal) {
            HStack(spacing: 8) {
                filterButtons
            }
            .fixedSize(horizontal: true, vertical: false)
            LazyVGrid(columns: [GridItem(.flexible(), spacing: 8), GridItem(.flexible(), spacing: 8)], spacing: 8) {
                filterButtons
            }
        }
    }

    @ViewBuilder
    private var filterButtons: some View {
        ForEach(LocalMediaLibrary.Filter.allCases, id: \.self) { filter in
            Button {
                library.select(filter)
            } label: {
                Text(filter.rawValue).font(.subheadline.weight(.semibold))
                    .padding(.horizontal, 12).frame(minWidth: 44, maxWidth: .infinity, minHeight: 44)
                    .background(
                        library.filter == filter ? MediaStyle.selected : MediaStyle.surface, in: Capsule()
                    )
                    .foregroundStyle(library.filter == filter ? MediaStyle.accent : MediaStyle.text)
            }
            .accessibilityAddTraits(library.filter == filter ? .isSelected : [])
            .accessibilityIdentifier("gallery.filter.\(filter.rawValue)")
        }
    }

    private var chronology: some View {
        LazyVStack(alignment: .leading, spacing: 24) {
            ForEach(gallery.timeline.sections) { day in
                VStack(alignment: .leading, spacing: 10) {
                    Text(dayTitle(day)).font(.headline).accessibilityAddTraits(.isHeader)
                    LazyVGrid(
                        columns: [
                            GridItem(.adaptive(minimum: dynamicTypeSize.isAccessibilitySize ? 150 : 100), spacing: 2)
                        ],
                        spacing: 2
                    ) {
                        ForEach(day.items) { item in
                            Button {
                                selected = item
                            } label: {
                                Color.clear.aspectRatio(1, contentMode: .fit).overlay {
                                    if let source = item.remote, let client = gallery.client {
                                        RemoteImage(client: client, assetID: source.assetID)
                                            .overlay(alignment: .bottomLeading) {
                                                Image(systemName: source.sharedBy == nil ? "icloud" : "person.2.fill")
                                                    .padding(6).background(.black.opacity(0.55), in: Circle())
                                                    .foregroundStyle(.white).padding(4)
                                            }
                                            .overlay(alignment: .bottomTrailing) {
                                                if item.kind == .video {
                                                    Image(systemName: "play.fill").foregroundStyle(.white).padding(8)
                                                }
                                            }
                                    } else {
                                        MediaThumbnail(
                                            item: item, manager: library.images,
                                            upload: uploads.thumbnailItems[item.id],
                                            library: library)
                                    }
                                }
                                .clipped()
                                .contentShape(Rectangle())
                            }
                            .buttonStyle(.plain)
                            .accessibilityLabel(
                                item.isLivePhoto
                                    ? "Live Photo"
                                    : item.kind == .video
                                        ? "Video, \(LocalMediaItem.playbackTime(item.duration))" : "Photo"
                            )
                            .accessibilityValue(description(for: item))
                            .accessibilityHint("Opens the media viewer.")
                            .accessibilityIdentifier("gallery.item.\(item.id)")
                            .onAppear {
                                if item.remote == nil { uploads.watch(item.id) }
                                if item.id == gallery.timeline.items.last?.id { loadMore() }
                            }

                            .onDisappear { if item.remote == nil { uploads.unwatch(item.id) } }
                        }
                    }
                }
            }
        }
        .id(library.filter)
    }

    private func description(for item: LocalMediaItem) -> String {
        if let owner = item.remote?.sharedBy { return "Shared by \(owner)" }
        if let feedback = uploads.thumbnailItems[item.id]?.feedback { return feedback }
        return item.capturedAt?.formatted(date: .abbreviated, time: .shortened) ?? "Date unknown"
    }

    private var permissionState: some View {
        ContentUnavailableView {
            Label("Your Photos in Nephos", systemImage: "photo.on.rectangle")
        } description: {
            Text(
                library.authorization == .restricted
                    ? "Photos access is restricted on this device."
                    : """
                    Allow Photos access to browse your photos and videos. \
                    Automatic upload stays off until you enable it.
                    """
            )
        } actions: {
            if library.authorization == .notDetermined {
                Button {
                    Task { await library.requestAccess() }
                } label: {
                    Text("Allow Photos access").frame(minHeight: 44)
                }
                .buttonStyle(.borderedProminent)
                .accessibilityIdentifier("gallery.allowAccess")
            } else if library.authorization != .restricted {
                Button(action: openSettings) {
                    Text("Open Settings").frame(minHeight: 44)
                }
                .buttonStyle(.borderedProminent)
            }
        }
        .controlSize(.large)
        .padding(.top, 40)
    }
}

extension LocalGalleryView {
    private var connectionNotice: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(session.accessDenied ? "Access disabled" : "Couldn't connect to Nephos")
                .font(.subheadline.weight(.semibold))
            Text("Your local media is still available. \(session.message)").font(.footnote)
            HStack(spacing: 16) {
                Button("Retry connection") { Task { await session.restore() } }.frame(minHeight: 44)
                if session.accessDenied {
                    Button("Sign out", role: .destructive, action: signOut).frame(minHeight: 44)
                }
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(MediaStyle.surface, in: RoundedRectangle(cornerRadius: 12))
    }

    private func dayTitle(_ day: LocalMediaDay) -> String {
        guard let date = day.id else { return "Date unknown" }
        if day.isRange, let oldest = day.items.last?.capturedAt {
            return (oldest..<date).formatted(.interval.day().month().year())
        }
        if Calendar.current.isDateInToday(date) { return "Today" }
        if Calendar.current.isDateInYesterday(date) { return "Yesterday" }
        return date.formatted(date: .abbreviated, time: .omitted)
    }

    private func openSettings() {
        guard let url = URL(string: UIApplication.openSettingsURLString) else { return }
        openURL(url)
    }
}
