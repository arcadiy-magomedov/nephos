import SwiftUI

struct RemoteImage: View {
    let client: CatalogClient
    let assetID: UUID
    var size = 512
    var crop: CGRect?
    @State private var image: UIImage?
    @State private var failure: String?
    @State private var retry = 0

    var body: some View {
        Rectangle().fill(MediaStyle.surface)
            .overlay {
                if let image {
                    Image(uiImage: image).resizable().aspectRatio(contentMode: size == 512 ? .fill : .fit)
                } else if let failure {
                    if size == 512 {
                        Image(systemName: "photo.badge.exclamationmark").accessibilityLabel(failure)
                    } else {
                        ContentUnavailableView {
                            Label("Preview unavailable", systemImage: "photo")
                        } description: {
                            Text(failure)
                        } actions: {
                            Button("Retry") { retry += 1 }
                        }
                    }
                } else {
                    ProgressView()
                }
            }
            .clipped()
            .task(id: request) {
                image = nil
                failure = nil
                do {
                    let bytes = try await client.preview(assetID: assetID, size: size)
                    let decoded = try await Self.decode(bytes, crop: crop)
                    try Task.checkCancellation()
                    guard !client.api.invalidated else { return }
                    image = decoded
                } catch {
                    if !AuthSession.isCancelled(error) { failure = error.localizedDescription }
                }
            }
    }

    private var request: Request {
        Request(asset: assetID, size: size, crop: crop, retry: retry, api: ObjectIdentifier(client.api))
    }

    private struct Request: Equatable {
        let asset: UUID
        let size: Int
        let crop: CGRect?
        let retry: Int
        let api: ObjectIdentifier
    }

    nonisolated private static func decode(_ bytes: Data, crop: CGRect?) async throws -> UIImage {
        try Task.checkCancellation()
        guard let source = UIImage(data: bytes)?.cgImage else { throw LocalMediaError.unavailable }
        let image: UIImage
        if let crop {
            let rect = crop.applying(.init(scaleX: CGFloat(source.width), y: CGFloat(source.height)))
            let side = max(rect.width, rect.height) * 1.45
            let square = CGRect(x: rect.midX - side / 2, y: rect.midY - side / 2, width: side, height: side)
            guard let face = source.cropping(to: square.integral) else { throw LocalMediaError.unavailable }
            image = UIImage(cgImage: face)
        } else {
            image = UIImage(cgImage: source)
        }
        return await image.byPreparingForDisplay() ?? image
    }
}
