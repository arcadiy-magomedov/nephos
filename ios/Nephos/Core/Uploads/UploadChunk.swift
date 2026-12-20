import Foundation

struct UploadChunk: Sendable {
    static let maximumBytes: Int64 = 8 * 1024 * 1024 * 1024
    static let maximumPartBytes = 64 * 1024 * 1024
    static let maximumParts = 10_000
    let total: Int64
    let byteCount: Int

    init(total: Int64, byteCount: Int) throws {
        guard total > 0, total <= Self.maximumBytes,
            byteCount > 0, byteCount <= Self.maximumPartBytes,
            (total + Int64(byteCount) - 1) / Int64(byteCount) <= Self.maximumParts
        else { throw ClientError.invalid("The server returned unsupported upload part limits.") }
        self.total = total
        self.byteCount = byteCount
    }

    var count: Int { Int((total + Int64(byteCount) - 1) / Int64(byteCount)) }

    func offset(part: Int) throws -> Int64 {
        guard (0..<count).contains(part) else { throw ClientError.invalid("The upload part is outside its session.") }
        return Int64(part) * Int64(byteCount)
    }

    func size(part: Int) throws -> Int64 {
        min(Int64(byteCount), total - (try offset(part: part)))
    }
}
