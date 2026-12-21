import Observation
import Photos

@MainActor
@Observable
final class LocalMediaLibrary: NSObject, PHPhotoLibraryChangeObserver {
    typealias Filter = Timeline.Filter

    private(set) var authorization = PHPhotoLibrary.authorizationStatus(for: .readWrite)
    private(set) var items: [LocalMediaItem] = []
    private(set) var hasMore = false
    private(set) var filter: Filter = .all
    private(set) var changeRevision = 0
    private(set) var inventoryRevision = 0
    @ObservationIgnored private var positions: [String: Int] = [:]
    @ObservationIgnored private var rebuild: Task<Void, Never>?
    @ObservationIgnored private var pendingPage = false
    @ObservationIgnored private var preheater = ThumbnailPreheater()
    @ObservationIgnored let images = MediaImageCache.manager
    @ObservationIgnored private var assets: PHFetchResult<PHAsset>?
    @ObservationIgnored private let pageSize = 180
    @ObservationIgnored private var observing = false
    @ObservationIgnored private let identifiers: [String]?

    init(identifiers: [String]? = nil) {
        self.identifiers = identifiers
        super.init()
    }

    deinit {
        rebuild?.cancel()
        if observing { PHPhotoLibrary.shared().unregisterChangeObserver(self) }
    }

    var hasAccess: Bool { authorization == .authorized || authorization == .limited }

    func requestAccess() async {
        authorization = await PHPhotoLibrary.requestAuthorization(for: .readWrite)
        inventoryChanged()
    }

    func refreshAuthorization() {
        if authorization != PHPhotoLibrary.authorizationStatus(for: .readWrite) { inventoryChanged() }
    }

    func inventoryChanged() {
        inventoryRevision &+= 1
        refresh()
    }

    func refresh() {
        rebuild?.cancel()
        rebuild = nil
        pendingPage = false
        preheater.reset()
        authorization = PHPhotoLibrary.authorizationStatus(for: .readWrite)
        guard hasAccess else {
            if observing {
                PHPhotoLibrary.shared().unregisterChangeObserver(self)
                observing = false
                images.stopCachingImagesForAllAssets()
            }
            assets = nil
            items = []
            positions = [:]
            changeRevision &+= 1
            hasMore = false
            return
        }
        if !observing {
            PHPhotoLibrary.shared().register(self)
            observing = true
        }
        let count = max(pageSize, items.count)
        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        switch filter {
        case .all:
            options.predicate = NSPredicate(
                format: "mediaType == %d OR mediaType == %d", PHAssetMediaType.image.rawValue,
                PHAssetMediaType.video.rawValue)
        case .photos:
            options.predicate = NSPredicate(format: "mediaType == %d", PHAssetMediaType.image.rawValue)
        case .videos:
            options.predicate = NSPredicate(format: "mediaType == %d", PHAssetMediaType.video.rawValue)
        case .shared:
            assets = nil
            replaceItems(Page())
            return
        }
        let result =
            identifiers.map { PHAsset.fetchAssets(withLocalIdentifiers: $0, options: options) }
            ?? PHAsset.fetchAssets(with: options)
        rebuildItems(result, count: count)
    }

    private func rebuildItems(_ assets: PHFetchResult<PHAsset>, count: Int) {
        self.assets = assets
        if count == pageSize || authorization == .limited {
            replaceItems(Self.page(assets, count: count))
        } else {
            rebuild = Task { [weak self] in
                let work = Task.detached(priority: .userInitiated) {
                    Self.page(assets, count: count, cancellable: true)
                }
                let page = await withTaskCancellationHandler {
                    await work.value
                } onCancel: {
                    work.cancel()
                }
                guard !Task.isCancelled, let self else { return }
                self.rebuild = nil
                self.replaceItems(page)
                if self.pendingPage {
                    self.pendingPage = false
                    self.loadMore()
                }
            }
        }
    }

    func select(_ filter: Filter) {
        guard self.filter != filter else { return }
        self.filter = filter
        items = []
        refresh()
    }

    func loadMore() {
        guard hasMore, let assets else { return }
        guard rebuild == nil else {
            pendingPage = true
            return
        }
        let end = min(items.count + pageSize, assets.count)
        let page = (items.count..<end).map { Self.item(assets.object(at: $0)) }
        for (offset, item) in page.enumerated() { positions[item.id] = items.count + offset }
        items.append(contentsOf: page)
        hasMore = end < assets.count
    }

    func item(withID id: String) -> LocalMediaItem? {
        positions[id].map { items[$0] }
    }

    func thumbnailAsset(_ id: String, size: CGSize) -> PHAsset? {
        guard rebuild == nil, let index = positions[id], let assets, index < assets.count else { return nil }
        preheater.update(around: index, assets: assets, size: size)
        return assets.object(at: index)
    }

    func stopPreheating() { preheater.reset() }

    func neighbor(of item: LocalMediaItem, offset: Int) -> LocalMediaItem? {
        guard let index = positions[item.id] else { return nil }
        let target = index + offset
        if target >= items.count { loadMore() }
        return items.indices.contains(target) ? items[target] : nil
    }

    func contains(_ item: LocalMediaItem) -> Bool {
        guard hasAccess else { return false }
        return PHAsset.fetchAssets(withLocalIdentifiers: [item.id], options: nil).count == 1
    }

    func canDelete(_ item: LocalMediaItem) -> Bool {
        PHAsset.fetchAssets(withLocalIdentifiers: [item.id], options: nil).firstObject?.canPerform(.delete) == true
    }

    func delete(_ item: LocalMediaItem) async throws -> Bool {
        let asset = try Self.asset(item.id)
        guard asset.canPerform(.delete) else { throw LocalMediaError.deletionUnsupported }
        do {
            try await PHPhotoLibrary.shared().performChanges {
                PHAssetChangeRequest.deleteAssets([asset] as NSArray)
            }
        } catch {
            let failure = error as NSError
            if failure.domain == PHPhotosErrorDomain || failure.domain == NSCocoaErrorDomain,
                failure.code == PHPhotosError.Code.userCancelled.rawValue
            {
                return false
            }
            throw error
        }
        refresh()
        return true
    }

    static func asset(_ id: String) throws -> PHAsset {
        guard let asset = PHAsset.fetchAssets(withLocalIdentifiers: [id], options: nil).firstObject else {
            throw LocalMediaError.unavailable
        }
        return asset
    }

    nonisolated func photoLibraryDidChange(_ changeInstance: PHChange) {
        Task { @MainActor [weak self] in
            guard let self else { return }
            self.inventoryRevision &+= 1
            guard self.authorization == PHPhotoLibrary.authorizationStatus(for: .readWrite),
                let assets = self.assets
            else {
                self.refresh()
                return
            }
            guard let details = changeInstance.changeDetails(for: assets) else { return }
            if details.hasIncrementalChanges, !details.hasMoves, self.hasMore,
                [details.insertedIndexes, details.removedIndexes, details.changedIndexes].allSatisfy({
                    ($0?.first ?? Int.max) >= self.items.count
                }), self.rebuild == nil
            {
                self.assets = details.fetchResultAfterChanges
                self.hasMore = self.items.count < details.fetchResultAfterChanges.count
                self.preheater.reset()
            } else {
                self.refresh()
            }
        }
    }

    private struct Page: Sendable {
        var items: [LocalMediaItem] = []
        var positions: [String: Int] = [:]
    }

    nonisolated private static func page(_ assets: PHFetchResult<PHAsset>, count: Int, cancellable: Bool = false)
        -> Page
    {
        let range = 0..<min(count, assets.count)
        var page = Page()
        page.items.reserveCapacity(range.count)
        for index in range {
            if cancellable, index.isMultiple(of: 180), Task.isCancelled { return Page() }
            let item = item(assets.object(at: index))
            page.positions[item.id] = index
            page.items.append(item)
        }
        return page
    }

    private func replaceItems(_ page: Page) {
        positions = page.positions
        items = page.items
        hasMore = items.count < (assets?.count ?? 0)
        changeRevision &+= 1
    }

    nonisolated private static func item(_ asset: PHAsset) -> LocalMediaItem {
        LocalMediaItem(
            id: asset.localIdentifier, kind: asset.mediaType == .video ? .video : .photo,
            capturedAt: asset.creationDate, modifiedAt: asset.modificationDate, duration: asset.duration,
            pixelWidth: asset.pixelWidth, pixelHeight: asset.pixelHeight,
            isLivePhoto: asset.mediaSubtypes.contains(.photoLive))
    }
}
