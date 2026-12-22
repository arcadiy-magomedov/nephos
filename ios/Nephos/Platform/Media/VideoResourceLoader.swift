import AVFoundation
import UniformTypeIdentifiers

@MainActor
final class VideoResourceLoader: NSObject, @preconcurrency AVAssetResourceLoaderDelegate {
    private let source: LocalMediaItem.Remote
    private let client: CatalogClient
    private let type: UTType
    private var requests: [ObjectIdentifier: Task<Void, Never>] = [:]

    init(source: LocalMediaItem.Remote, client: CatalogClient) throws {
        guard source.size > 0, let type = UTType(mimeType: source.mediaType), type.conforms(to: .movie) else {
            throw ClientError.invalid("This video format is not supported on this device.")
        }
        self.source = source
        self.client = client
        self.type = type
    }

    func playerItem() throws -> AVPlayerItem {
        let suffix = type.preferredFilenameExtension ?? "mov"
        guard let url = URL(string: "nephos-video://original/\(source.assetID).\(suffix)")
        else { throw ClientError.invalid("Invalid video identifier.") }
        let asset = AVURLAsset(url: url)
        asset.resourceLoader.setDelegate(self, queue: .main)
        let item = AVPlayerItem(asset: asset)
        item.preferredForwardBufferDuration = 8
        return item
    }

    func resourceLoader(
        _ resourceLoader: AVAssetResourceLoader,
        shouldWaitForLoadingOfRequestedResource request: AVAssetResourceLoadingRequest
    ) -> Bool {
        if let info = request.contentInformationRequest {
            info.contentType = type.identifier
            info.contentLength = source.size
            info.isByteRangeAccessSupported = true
            request.finishLoading()
            return true
        }
        guard let data = request.dataRequest else { return false }
        let key = ObjectIdentifier(request)
        requests[key] = Task { [weak self, source, client] in
            defer { self?.requests[key] = nil }
            do {
                var offset = max(data.requestedOffset, data.currentOffset)
                guard offset >= 0, offset <= source.size, data.requestedLength >= 0 else {
                    throw ClientError.invalid("Invalid video position.")
                }
                let end =
                    data.requestsAllDataToEndOfResource
                    ? source.size
                    : data.requestedOffset + min(Int64(data.requestedLength), source.size - data.requestedOffset)
                while offset < end {
                    try Task.checkCancellation()
                    let upper = offset + min(end - offset, 1024 * 1024)
                    let chunk = try await client.videoBytes(source, range: offset..<upper)
                    guard !request.isCancelled, !client.api.invalidated else { throw CancellationError() }
                    data.respond(with: chunk)
                    offset = upper
                }
                if !request.isCancelled { request.finishLoading() }
            } catch {
                if !request.isCancelled { request.finishLoading(with: error) }
            }
        }
        return true
    }

    func resourceLoader(_ resourceLoader: AVAssetResourceLoader, didCancel request: AVAssetResourceLoadingRequest) {
        requests.removeValue(forKey: ObjectIdentifier(request))?.cancel()
    }

    func cancel() {
        for task in requests.values { task.cancel() }
        requests.removeAll()
    }
}
