import Photos

@MainActor
enum MediaImageCache {
    static let manager = PHCachingImageManager()

    static func options(thumbnail: Bool) -> PHImageRequestOptions {
        let options = PHImageRequestOptions()
        options.deliveryMode = thumbnail ? .opportunistic : .highQualityFormat
        options.resizeMode = .fast
        options.isNetworkAccessAllowed = !thumbnail
        return options
    }
}

@MainActor
final class ThumbnailPreheater {
    private var window = 0..<0
    private var size = CGSize.zero
    private var cached: [Int: PHAsset] = [:]
    private let options = MediaImageCache.options(thumbnail: true)

    func update(around index: Int, assets: PHFetchResult<PHAsset>, size target: CGSize) {
        if size != target {
            reset()
            size = target
        }
        let start = max(0, index - 24)
        let end = min(assets.count, index + 25)
        guard !window.contains(index) || start + 12 < window.lowerBound || end > window.upperBound + 12 else {
            return
        }
        let next = start..<end
        let removed = window.filter { !next.contains($0) }.compactMap { cached.removeValue(forKey: $0) }
        stop(removed)
        let added = next.filter { !window.contains($0) }.map { offset in
            let asset = assets.object(at: offset)
            cached[offset] = asset
            return asset
        }
        window = next
        if !added.isEmpty {
            MediaImageCache.manager.startCachingImages(
                for: added, targetSize: size, contentMode: .aspectFill, options: options)
        }
    }

    func reset() {
        stop(Array(cached.values))
        window = 0..<0
        cached.removeAll()
    }

    private func stop(_ assets: [PHAsset]) {
        guard !assets.isEmpty else { return }
        MediaImageCache.manager.stopCachingImages(
            for: assets, targetSize: size, contentMode: .aspectFill, options: options)
    }
}
