import Foundation

struct UploadResourceStatus: Decodable, Sendable {
    let id: UUID
    let state: String
    let chunkSize: Int
    let receivedParts: [Int]
    let assetId: UUID?
    let error: String?

    func validate(resource: UploadResource) throws {
        guard let size = resource.expectedBytes else {
            throw ClientError.invalid("The original has not been prepared for upload.")
        }
        let chunks = try UploadChunk(total: size, byteCount: chunkSize)
        guard id == resource.id, resource.chunkSize == nil || resource.chunkSize == chunkSize,
            ["uploading", "verifying", "ready", "failed", "cancelled"].contains(state),
            receivedParts.count == Set(receivedParts).count,
            receivedParts.allSatisfy({ (0..<chunks.count).contains($0) }),
            state != "ready" || assetId == resource.id
        else { throw ClientError.invalid("The server returned inconsistent resource progress.") }
    }

    func receivedBytes(size: Int64) throws -> Int64 {
        let chunks = try UploadChunk(total: size, byteCount: chunkSize)
        if state == "ready" || state == "verifying" { return size }
        return try receivedParts.reduce(0) { $0 + (try chunks.size(part: $1)) }
    }
}
