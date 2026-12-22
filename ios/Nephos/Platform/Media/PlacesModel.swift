import CoreLocation
import Observation
import Photos

@MainActor
@Observable
final class PlacesModel {
    private(set) var index = PlaceIndex()
    private(set) var hasAccess = false
    private(set) var isLoading = false
    private(set) var isLimited = false

    @ObservationIgnored private let scanner = PlacesScanner()
    @ObservationIgnored private weak var source: LocalMediaLibrary?
    @ObservationIgnored private var cachedRevision: Int?
    @ObservationIgnored private var generation = 0

    func refresh(library: LocalMediaLibrary) async {
        generation &+= 1
        let request = generation
        let revision = library.inventoryRevision
        let status = PHPhotoLibrary.authorizationStatus(for: .readWrite)
        guard library.hasAccess, library.authorization == status, status == .authorized || status == .limited else {
            reset()
            return
        }
        let limited = status == .limited
        if source === library, cachedRevision == revision, isLimited == limited { return }

        // A limited selection can shrink without a change in authorization status.
        if limited || isLimited || source !== library { index = PlaceIndex() }
        source = library
        cachedRevision = nil
        hasAccess = true
        isLimited = limited
        isLoading = true
        let result = await scanner.scan(status: status)
        guard generation == request else { return }
        isLoading = false
        guard PHPhotoLibrary.authorizationStatus(for: .readWrite) == status, library.authorization == status else {
            reset()
            return
        }
        guard !Task.isCancelled, revision == library.inventoryRevision, let result else { return }
        index = result
        cachedRevision = revision
    }

    private func reset() {
        index = PlaceIndex()
        cachedRevision = nil
        hasAccess = false
        isLimited = false
        isLoading = false
    }
}

/// Serialize scans even when successive inventory changes cancel the root task.
private actor PlacesScanner {
    func scan(status: PHAuthorizationStatus) -> PlaceIndex? {
        guard !Task.isCancelled, PHPhotoLibrary.authorizationStatus(for: .readWrite) == status else { return nil }
        let options = PHFetchOptions()
        options.predicate = NSPredicate(
            format: "mediaType == %d OR mediaType == %d", PHAssetMediaType.image.rawValue,
            PHAssetMediaType.video.rawValue)
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        let assets = PHAsset.fetchAssets(with: options)
        var result = PlaceIndex()
        let batchSize = 256
        for start in stride(from: 0, to: assets.count, by: batchSize) {
            guard !Task.isCancelled, PHPhotoLibrary.authorizationStatus(for: .readWrite) == status else { return nil }
            autoreleasepool {
                for offset in start..<min(start + batchSize, assets.count) {
                    let asset = assets.object(at: offset)
                    guard let location = asset.location, location.horizontalAccuracy >= 0 else { continue }
                    let coordinate = location.coordinate
                    result.add(
                        identifier: asset.localIdentifier, latitude: coordinate.latitude,
                        longitude: coordinate.longitude)
                }
            }
        }
        return result
    }
}
