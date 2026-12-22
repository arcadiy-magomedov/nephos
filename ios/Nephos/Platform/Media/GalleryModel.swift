import Foundation
import Observation

@MainActor
@Observable
final class GalleryModel {
    private(set) var timeline = Timeline()
    private(set) var client: CatalogClient?
    private(set) var loading = false
    private(set) var error: String?
    private(set) var next: CatalogCursor?
    private(set) var revision = 0
    @ObservationIgnored private var remote: [LocalMediaItem] = []
    @ObservationIgnored private var scopes: [UUID: String] = [:]
    @ObservationIgnored private var backups: [UUID: UUID] = [:]
    @ObservationIgnored private var mappedCount = 0
    @ObservationIgnored private var localRevision = -1
    @ObservationIgnored private var generation = 0

    func loadMore(library: LocalMediaLibrary, session: SignInModel) async {
        let localEnd = library.items.last?.capturedAt ?? .distantPast
        let remoteEnd = remote.last?.capturedAt ?? .distantPast
        let advanceServer = next != nil && (!library.hasMore || remoteEnd >= localEnd)
        if library.hasMore && (next == nil || localEnd >= remoteEnd || error != nil) { library.loadMore() }
        if advanceServer && error == nil { await fetch(session: session) }
    }

    func refresh(session: SignInModel) async {
        generation &+= 1
        client = session.catalogAPI.map { CatalogClient(api: $0) }
        remote = []
        scopes = [:]
        next = nil
        error = nil
        loading = false
        localRevision = -1
        timeline = Timeline()
        revision &+= 1
        await fetch(session: session)
    }

    func fetch(session: SignInModel) async {
        guard let client, !loading else { return }
        let version = generation
        loading = true
        error = nil
        defer { if generation == version { loading = false } }
        do {
            let page = try await client.assets(cursor: next)
            var updated = scopes
            for asset in page.items
            where !asset.isShared && asset.resourceSetID != nil && updated[asset.libraryID] == nil {
                updated[asset.libraryID] = try await session.uploadScope(for: asset.libraryID)
            }
            try Task.checkCancellation()
            guard version == generation, session.catalogAPI === client.api else { return }
            if updated != scopes { localRevision = -1 }
            scopes = updated
            remote.append(contentsOf: page.items.map(\.mediaItem))
            next = page.next
            revision &+= 1
        } catch {
            guard version == generation, !AuthSession.isCancelled(error) else { return }
            self.error = error.localizedDescription
            revision &+= 1
            if case ClientError.signedOut = error { await session.handleExternalSignOut() }
        }
    }

    func rebuild(library: LocalMediaLibrary) async {
        let local = library.items
        let filter = library.filter
        let changed = localRevision != library.changeRevision || mappedCount > local.count
        let start = changed ? 0 : mappedCount
        if !changed, remote.isEmpty {
            timeline.append(local[start...])
            mappedCount = local.count
            return
        }
        let version = revision
        let inventory = library.changeRevision
        var matches = changed ? [:] : backups
        do {
            if start < local.count, !scopes.isEmpty {
                let ids = local[start...].map(\.id)
                for scope in scopes.values {
                    try Task.checkCancellation()
                    guard let repository = UploadModel.shared.repository else {
                        throw ClientError.invalid("Upload history is unavailable.")
                    }
                    let page = try await repository.backups(for: ids, scope: scope)
                    matches.merge(page) { _, new in new }
                }
            }
            let result = try await Timeline.merge(
                local: local, remote: remote, backups: matches, filter: filter,
                moreLocal: library.hasMore, moreRemote: next != nil && error == nil)
            try Task.checkCancellation()
            guard version == revision, inventory == library.changeRevision else { return }
            backups = matches
            mappedCount = local.count
            localRevision = inventory
            timeline = result
        } catch {
            guard !AuthSession.isCancelled(error) else { return }
            if let fallback = try? await Timeline.merge(local: local, remote: [], backups: [:]),
                version == revision, inventory == library.changeRevision
            {
                timeline = fallback
            }
            self.error = error.localizedDescription
        }
    }
}

extension CatalogAsset {
    var mediaItem: LocalMediaItem {
        LocalMediaItem(
            id: "server:\(id)", kind: kind, capturedAt: capturedAt, modifiedAt: nil, duration: 0,
            pixelWidth: 0, pixelHeight: 0,
            remote: .init(
                assetID: id, resourceSetID: resourceSetID, sharedBy: sharedBy ?? (isShared ? "Shared library" : nil),
                hasPreview: hasPreview, size: size, mediaType: mediaType))
    }
}
