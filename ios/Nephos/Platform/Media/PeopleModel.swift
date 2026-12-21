import Foundation
import Observation

@MainActor
@Observable
final class PeopleModel {
    private(set) var client: CatalogClient?
    private(set) var people: [CatalogPerson] = []
    private(set) var loading = false
    private(set) var error: String?
    private(set) var next: UUID?
    private(set) var revision = 0
    @ObservationIgnored private var portraits: [UUID: CatalogPortrait] = [:]

    func refresh(api: API?) async {
        revision &+= 1
        client = api.map { CatalogClient(api: $0) }
        people = []
        portraits = [:]
        next = nil
        loading = false
        error = nil
        await load()
    }

    func load() async {
        guard let client, !loading else { return }
        let version = revision
        loading = true
        error = nil
        defer { if revision == version { loading = false } }
        do {
            let page = try await client.people(after: next)
            try Task.checkCancellation()
            guard revision == version else { return }
            people.append(contentsOf: page.items.filter { $0.redirectID == nil })
            next = page.next
        } catch {
            if version == revision, !AuthSession.isCancelled(error) { self.error = error.localizedDescription }
        }
    }

    func portrait(for id: UUID) async throws -> CatalogPortrait? {
        if let portrait = portraits[id] { return portrait }
        let version = revision
        let portrait = try await client?.portrait(personID: id)
        try Task.checkCancellation()
        guard version == revision else { throw CancellationError() }
        portraits[id] = portrait
        return portrait
    }

    func rename(_ person: CatalogPerson, to name: String) async throws {
        guard let client else { throw ClientError.signedOut }
        let version = revision
        let value = name.trimmingCharacters(in: .whitespacesAndNewlines)
        let newName = value.isEmpty ? nil : value
        try await client.rename(personID: person.id, name: newName, aliases: person.aliases)
        guard version == revision, let index = people.firstIndex(where: { $0.id == person.id }) else { return }
        people[index] = CatalogPerson(id: person.id, name: newName, aliases: person.aliases, redirectID: nil)
    }
}
