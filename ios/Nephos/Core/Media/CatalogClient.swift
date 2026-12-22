import Foundation

struct CatalogCursor: Codable, Sendable {
    fileprivate let libraries: [CatalogLibrary]
    fileprivate let before: String
    fileprivate let beforeID: UUID
}

private struct CatalogLibrary: Codable, Sendable {
    let id: UUID
    let isShared: Bool
}

private struct LibraryPage<Item: Decodable & Sendable, Cursor: Decodable & Sendable>: Decodable, Sendable {
    let items: [Item]
    let nextCursor: Cursor?
}

private struct AssetBoundary: Decodable, Sendable {
    let createdAt: String
    let id: UUID
}

struct CatalogClient: Sendable {
    typealias AssetPage = CatalogPage<CatalogAsset, CatalogCursor>

    let api: API

    func assets(cursor: CatalogCursor? = nil, limit: Int = 100) async throws -> AssetPage {
        var query = try pageQuery(limit: limit)
        let libraries: [CatalogLibrary]
        if let cursor {
            libraries = cursor.libraries
            query.append(URLQueryItem(name: "before", value: cursor.before))
            query.append(URLQueryItem(name: "beforeId", value: cursor.beforeID.uuidString))
        } else {
            libraries = try await accessibleLibraries()
        }

        // Every source uses the same descending (createdAt, id) key. Its first
        // `limit` rows suffice to select a global page. Seek all remaining sources
        // from the last emitted key, not the last fetched key, to avoid skipping rows.
        var candidates: [CatalogAsset] = []
        var remaining = Set<UUID>()
        for library in libraries {
            let page: LibraryPage<CatalogAsset, AssetBoundary> = try await get(
                "v1/libraries/\(library.id.uuidString)/assets", query: query)
            guard page.items.allSatisfy({ $0.libraryID == library.id }) else {
                throw ClientError.invalid("Unexpected gallery library.")
            }
            for var asset in page.items {
                asset.isSharedLibrary = library.isShared
                candidates.append(asset)
            }
            if page.nextCursor != nil { remaining.insert(library.id) }
            candidates.sort {
                if $0.capturedAt == $1.capturedAt { return $0.id.uuidString > $1.id.uuidString }
                return $0.capturedAt > $1.capturedAt
            }
            for asset in candidates.dropFirst(limit) { remaining.insert(asset.libraryID) }
            candidates.removeLast(max(0, candidates.count - limit))
        }
        guard let last = candidates.last, !remaining.isEmpty else {
            return CatalogPage(items: candidates, next: nil)
        }
        let next = CatalogCursor(
            libraries: libraries.filter { remaining.contains($0.id) }, before: last.createdAt, beforeID: last.id)
        return CatalogPage(items: candidates, next: next)
    }

    func asset(id: UUID) async throws -> CatalogAsset {
        let result: CatalogAsset = try await get("v1/assets/\(id.uuidString)")
        guard result.id == id else { throw ClientError.invalid("Unexpected gallery asset.") }
        return result
    }

    func resourceSet(id: UUID) async throws -> UploadResourceSetManifest {
        let result: UploadResourceSetManifest = try await get("v1/resource-sets/\(id.uuidString)")
        guard result.id == id else { throw ClientError.invalid("Unexpected resource set.") }
        return result
    }

    func preview(assetID: UUID, size: Int) async throws -> Data {
        guard [512, 1280, 2560].contains(size) else { throw ClientError.invalid("Unsupported preview size.") }
        return try await data(
            "v1/assets/\(assetID.uuidString)/preview", query: [URLQueryItem(name: "size", value: String(size))],
            preview: true)
    }

    func people(after: UUID? = nil, limit: Int = 100) async throws -> CatalogPage<CatalogPerson, UUID> {
        try await get("v1/faces/people", query: pageQuery(limit: limit, after: after))
    }

    // The server advances over revoked assets, so an empty page can still have a next key.
    func personAssets(personID: UUID, after: UUID? = nil, limit: Int = 100) async throws -> CatalogPage<UUID, UUID> {
        try await get("v1/faces/people/\(personID.uuidString)/assets", query: pageQuery(limit: limit, after: after))
    }

    func portrait(personID: UUID) async throws -> CatalogPortrait? {
        var after: UUID?
        repeat {
            var query = try pageQuery(limit: 1, after: after)
            query.append(URLQueryItem(name: "personId", value: personID.uuidString))
            let page: CatalogPage<CatalogPortrait, UUID> = try await get("v1/faces/observations", query: query)
            if let first = page.items.first { return first }
            if let after, let next = page.next, next.uuidString <= after.uuidString {
                throw ClientError.invalid("Observation cursor did not advance.")
            }
            after = page.next
        } while after != nil
        return nil
    }

    func rename(personID: UUID, name: String?, aliases: [String]) async throws {
        struct NameRequest: Encodable {
            let name: String?
            let aliases: [String]
        }
        let body = try JSONEncoder().encode(NameRequest(name: name, aliases: aliases))
        _ = try await data("v1/faces/people/\(personID.uuidString)/name", query: [], body: body)
    }

    private func accessibleLibraries() async throws -> [CatalogLibrary] {
        var libraries: [CatalogLibrary] = []
        var after: UUID?
        repeat {
            let page: LibraryPage<CatalogLibrary, UUID> = try await get(
                "v1/libraries", query: pageQuery(limit: 100, after: after))
            if let after, let next = page.nextCursor, next.uuidString <= after.uuidString {
                throw ClientError.invalid("Library cursor did not advance.")
            }
            libraries.append(contentsOf: page.items)
            after = page.nextCursor
        } while after != nil
        return libraries
    }

    private func pageQuery(limit: Int, after: UUID? = nil) throws -> [URLQueryItem] {
        guard (1...100).contains(limit) else { throw ClientError.invalid("Invalid page size.") }
        var query = [URLQueryItem(name: "limit", value: String(limit))]
        if let after { query.append(URLQueryItem(name: "after", value: after.uuidString)) }
        return query
    }

    private func get<Value: Decodable & Sendable>(_ path: String, query: [URLQueryItem] = []) async throws -> Value {
        let bytes = try await data(path, query: query)
        let result = try JSONDecoder().decode(Value.self, from: bytes)
        try Task.checkCancellation()
        return result
    }

    private func data(
        _ path: String, query: [URLQueryItem], preview: Bool = false, body: Data? = nil
    ) async throws -> Data {
        try Task.checkCancellation()
        do {
            var request = try await api.request(path, method: body == nil ? "GET" : "PUT", body: body, query: query)
            if preview {
                request.cachePolicy = .useProtocolCachePolicy
                request.setValue("image/jpeg", forHTTPHeaderField: "Accept")
            }
            try Task.checkCancellation()
            let bytes = try await api.data(request, maximum: (preview ? 16 : 2) * 1024 * 1024)
            try Task.checkCancellation()
            guard await !api.invalidated else { throw CancellationError() }
            return bytes
        } catch {
            if Task.isCancelled || AuthSession.isCancelled(error) { throw CancellationError() }
            throw error
        }
    }
}
