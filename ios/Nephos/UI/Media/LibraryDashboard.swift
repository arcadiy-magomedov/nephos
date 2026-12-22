import Photos
import SwiftUI

struct LibraryDashboard: View {
    let session: SignInModel
    let signOut: () -> Void
    @State private var library: LocalMediaLibrary
    @State private var gallery = GalleryModel()
    @State private var places = PlacesModel()
    @State private var people = PeopleModel()
    @State private var managingAccess = false
    @State private var activation = 0
    @State private var needsReload = false
    @Environment(\.scenePhase) private var phase
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Namespace private var transition
    private let uploads = UploadModel.shared

    init(session: SignInModel, library: LocalMediaLibrary? = nil, signOut: @escaping () -> Void) {
        self.session = session
        self.signOut = signOut
        _library = State(initialValue: library ?? LocalMediaLibrary())
    }

    private enum Lens: String, Hashable {
        case timeline = "Timeline"
        case places = "Places"
        case people = "People"
    }

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 22) {
                    LibraryUploadProgress(uploads: uploads)
                    if !session.message.isEmpty {
                        Text(session.message).font(.callout)
                        Button("Retry connection") { Task { await session.restore() } }
                    }
                    window(.timeline) {
                        TimelinePreview(library: library, gallery: gallery)
                    }
                    window(.places) {
                        PlacesPreview(model: places).frame(height: 144).clipShape(.rect(cornerRadius: 16))
                    }
                    window(.people) {
                        PeoplePreview(model: people)
                    }
                }
                .padding(.horizontal)
                .padding(.bottom)
                .frame(maxWidth: 760)
            }
            .background(MediaStyle.background)
            .navigationTitle("Library")
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    LibraryOptions(library: library, managingAccess: $managingAccess, signOut: signOut)
                }
            }
            .background {
                LimitedPhotosPicker(isPresented: $managingAccess) { library.inventoryChanged() }
                    .frame(width: 0, height: 0)
            }
            .onAppear { library.select(.all) }
            .refreshable {
                library.inventoryChanged()
                await reload()
            }
            .navigationDestination(for: Lens.self) { lens in
                if #available(iOS 18, *), !reduceMotion {
                    destination(lens).navigationTransition(.zoom(sourceID: lens, in: transition))
                } else {
                    destination(lens)
                }
            }
            .navigationDestination(for: MediaRoute.self) { route in
                switch route {
                case .settings: MediaSettingsView(uploads: uploads)
                case .uploads: UploadsView(uploads: uploads)
                }
            }
        }
        .tint(MediaStyle.accent)
        .task { library.refresh() }
        .task(id: library.inventoryRevision, priority: .utility) { await places.refresh(library: library) }
        .task(id: ReloadKey(api: session.catalogAPI.map(ObjectIdentifier.init), activation: activation)) {
            await reload()
        }
        .task(id: [library.changeRevision, library.items.count, gallery.revision]) {
            await gallery.rebuild(library: library)
        }
        .onChange(of: library.inventoryRevision) { uploads.photosChanged() }
        .onChange(of: phase) { _, current in
            if current == .active {
                library.refreshAuthorization()
            }
            if current == .background { needsReload = true }
            if current == .active && needsReload {
                needsReload = false
                activation &+= 1
            }
        }
    }

    private struct ReloadKey: Equatable {
        let api: ObjectIdentifier?
        let activation: Int
    }

    private func reload() async {
        async let assets: Void = gallery.refresh(session: session)
        async let faces: Void = people.refresh(api: session.catalogAPI)
        _ = await (assets, faces)
    }

    @ViewBuilder
    private func destination(_ lens: Lens) -> some View {
        switch lens {
        case .timeline: LocalGalleryView(session: session, library: library, gallery: gallery, signOut: signOut)
        case .places: PlacesView(model: places)
        case .people: PeopleView(model: people)
        }
    }

    private func window(_ lens: Lens, @ViewBuilder content: () -> some View) -> some View {
        NavigationLink(value: lens) {
            VStack(alignment: .leading, spacing: 10) {
                HStack {
                    Text(lens.rawValue).font(.title2.bold())
                    Spacer()
                    Image(systemName: "chevron.right").font(.headline).foregroundStyle(MediaStyle.secondary)
                }
                if #available(iOS 18, *), !reduceMotion {
                    content().matchedTransitionSource(id: lens, in: transition)
                } else {
                    content()
                }
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(lens.rawValue)
        .accessibilityIdentifier("dashboard.\(lens.rawValue)")
    }
}

struct LibraryOptions: View {
    let library: LocalMediaLibrary
    @Binding var managingAccess: Bool
    let signOut: () -> Void

    var body: some View {
        Menu {
            if library.authorization == .limited {
                Button("Manage Photos access", systemImage: "photo.badge.plus") { managingAccess = true }
            }
            NavigationLink("Uploads", value: MediaRoute.uploads)
            NavigationLink("Settings", value: MediaRoute.settings)
            Button("Sign out", systemImage: "rectangle.portrait.and.arrow.right", role: .destructive, action: signOut)
        } label: {
            Label("Library options", systemImage: "ellipsis").labelStyle(.iconOnly).frame(minWidth: 44, minHeight: 44)
        }
        .accessibilityIdentifier("gallery.options")
    }
}

private struct TimelinePreview: View {
    let library: LocalMediaLibrary
    let gallery: GalleryModel

    var body: some View {
        let items = gallery.timeline.items.prefix(3)
        HStack(spacing: 4) {
            if let first = items.first {
                tile(first)
                if items.count > 1 {
                    VStack(spacing: 4) {
                        ForEach(items.dropFirst()) { item in tile(item) }
                    }
                    .containerRelativeFrame(.horizontal) { width, _ in min(width * 0.34, 250) }
                }
            } else if gallery.loading {
                ProgressView()
            } else {
                Label(library.hasAccess ? "No media yet" : "Browse or allow Photos access", systemImage: "photo")
                    .foregroundStyle(MediaStyle.secondary)
            }
        }
        .frame(maxWidth: .infinity)
        .frame(height: items.isEmpty ? 96 : 210)
        .background(MediaStyle.surface)
        .clipShape(.rect(cornerRadius: 16))
    }

    private func tile(_ item: LocalMediaItem) -> some View {
        Color.clear.overlay {
            if let source = item.remote, let client = gallery.client {
                RemoteImage(client: client, assetID: source.assetID)
            } else {
                PhotoImageView(item: item, manager: library.images, thumbnail: true)
            }
        }
        .clipped()
    }
}
