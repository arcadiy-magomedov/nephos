import SwiftUI

struct PersonGallery: View {
    let model: PeopleModel
    let person: CatalogPerson
    let client: CatalogClient
    @State private var ids: [UUID] = []
    @State private var after: UUID?
    @State private var selected: UUID?
    @State private var loading = false
    @State private var loaded = false
    @State private var failure: String?
    @State private var editing = false
    @State private var name = ""
    @State private var saving = false
    @State private var renameFailure: String?

    var body: some View {
        ScrollView {
            LazyVGrid(columns: [GridItem(.adaptive(minimum: 100), spacing: 2)], spacing: 2) {
                ForEach(ids, id: \.self) { id in
                    Button {
                        selected = id
                    } label: {
                        Color.clear.aspectRatio(1, contentMode: .fit).overlay {
                            RemoteImage(client: client, assetID: id)
                        }
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Open media")
                }
            }
            if loading {
                ProgressView()
            } else if let failure {
                Text(failure)
                Button("Retry") { Task { await load() } }
            } else if after != nil {
                Button("Load more") { Task { await load() } }.frame(minHeight: 44)
            } else if ids.isEmpty && loaded {
                ContentUnavailableView("No accessible media", systemImage: "photo")
            }
        }
        .navigationTitle(person.name ?? "Unnamed")
        .toolbar {
            Button("Rename") {
                name = person.name ?? ""
                editing = true
            }.disabled(saving)
        }
        .alert("Name this person", isPresented: $editing) {
            TextField("Name", text: $name)
            Button("Cancel", role: .cancel) {}
            Button("Save") { rename() }.disabled(name.utf16.count > 120)
        }
        .alert(
            "Couldn't rename person",
            isPresented: .init(
                get: { renameFailure != nil }, set: { if !$0 { renameFailure = nil } })
        ) {
            Button("OK", role: .cancel) {}
        } message: {
            Text(renameFailure ?? "")
        }
        .task { if !loaded { await load() } }
        .navigationDestination(item: $selected) { id in
            PersonMedia(client: client, id: id).id(id)
        }
    }

    private struct PersonMedia: View {
        let client: CatalogClient
        let id: UUID
        @State private var item: LocalMediaItem?
        @State private var failure: String?
        @State private var attempt = 0

        var body: some View {
            Group {
                if let item {
                    if item.kind == .video {
                        MediaVideoView(item: item, navigate: { _ in }, client: client)
                    } else {
                        RemoteImage(client: client, assetID: id, size: 1280)
                    }
                } else if let failure {
                    ContentUnavailableView {
                        Label("Media unavailable", systemImage: "icloud.slash")
                    } description: {
                        Text(failure)
                    } actions: {
                        Button("Retry") { attempt += 1 }
                    }
                } else {
                    ProgressView()
                }
            }
            .navigationTitle(item?.kind == .video ? "Video" : "Media")
            .navigationBarTitleDisplayMode(.inline)
            .task(id: attempt) {
                failure = nil
                do {
                    item = try await client.asset(id: id).mediaItem
                } catch {
                    if !AuthSession.isCancelled(error) { failure = error.localizedDescription }
                }
            }
        }
    }

    private func load() async {
        guard !loading else { return }
        loading = true
        failure = nil
        defer { loading = false }
        do {
            let page = try await client.personAssets(personID: person.id, after: after)
            try Task.checkCancellation()
            ids.append(contentsOf: page.items)
            after = page.next
            loaded = true
        } catch {
            if !AuthSession.isCancelled(error) { failure = error.localizedDescription }
        }
    }

    private func rename() {
        saving = true
        Task {
            defer { saving = false }
            do {
                try await model.rename(person, to: name)
            } catch {
                if !AuthSession.isCancelled(error) { renameFailure = error.localizedDescription }
            }
        }
    }
}
