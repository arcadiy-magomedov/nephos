import SwiftUI

struct PeoplePreview: View {
    let model: PeopleModel

    var body: some View {
        if model.people.isEmpty {
            HStack {
                if model.loading {
                    ProgressView("Finding people…")
                } else {
                    Label(
                        model.client == nil || model.error != nil ? "People unavailable" : "No people recognized yet",
                        systemImage: "person.2")
                }
            }
            .foregroundStyle(MediaStyle.secondary)
            .frame(maxWidth: .infinity, minHeight: 80)
            .background(MediaStyle.surface, in: .rect(cornerRadius: 16))
        } else {
            HStack(alignment: .top, spacing: 16) {
                ForEach(model.people.prefix(4)) { person in
                    VStack {
                        PortraitView(model: model, person: person).frame(maxWidth: 80)
                        Text(person.name ?? "Unnamed").font(.subheadline).lineLimit(1)
                    }
                }
                Spacer(minLength: 0)
            }
        }
    }
}

private struct PortraitView: View {
    let model: PeopleModel
    let person: CatalogPerson
    @State private var portrait: CatalogPortrait?
    @State private var error: String?

    var body: some View {
        Circle().fill(MediaStyle.selected)
            .aspectRatio(1, contentMode: .fit)
            .overlay {
                if let portrait, let client = model.client {
                    RemoteImage(client: client, assetID: portrait.assetID, crop: portrait.crop)
                } else if let error {
                    Image(systemName: "icloud.slash").accessibilityLabel(error)
                } else {
                    Image(systemName: "person.fill").foregroundStyle(MediaStyle.accent)
                }
            }
            .clipShape(Circle())
            .task(id: model.revision) {
                portrait = nil
                error = nil
                do {
                    portrait = try await model.portrait(for: person.id)
                } catch {
                    if !AuthSession.isCancelled(error) { self.error = error.localizedDescription }
                }
            }
    }
}

struct PeopleView: View {
    let model: PeopleModel

    var body: some View {
        List {
            ForEach(model.people) { person in
                NavigationLink(value: person.id) {
                    HStack(spacing: 16) {
                        PortraitView(model: model, person: person).frame(width: 60, height: 60)
                        VStack(alignment: .leading) {
                            Text(person.name ?? "Unnamed")
                            if !person.aliases.isEmpty {
                                Text(person.aliases.formatted()).font(.caption).foregroundStyle(.secondary)
                            }
                        }
                    }
                }
            }
            if let error = model.error {
                Text(error)
                Button("Retry") { Task { await model.load() } }
            } else if model.loading {
                ProgressView()
            } else if model.next != nil {
                Button("Show more people") { Task { await model.load() } }
            } else if model.people.isEmpty {
                ContentUnavailableView(
                    model.client == nil ? "People unavailable" : "No people yet", systemImage: "person.2",
                    description: Text(
                        model.client == nil
                            ? "Connect to Nephos to browse people."
                            : "People appear after Nephos recognizes faces in your backed-up media."))
            }
        }
        .navigationTitle("People")
        .refreshable { await model.refresh(api: model.client?.api) }
        .navigationDestination(for: UUID.self) { id in
            if let person = model.people.first(where: { $0.id == id }), let client = model.client {
                PersonGallery(model: model, person: person, client: client).id(model.revision)
            } else if model.loading {
                ProgressView()
            } else {
                ContentUnavailableView("Person unavailable", systemImage: "person.slash")
            }
        }
    }
}
