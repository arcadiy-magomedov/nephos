import Foundation

struct CatalogPage<Item: Decodable & Sendable, Cursor: Decodable & Sendable>: Decodable, Sendable {
    let items: [Item]
    let next: Cursor?
}

struct CatalogPerson: Identifiable, Codable, Hashable, Sendable {
    let id: UUID
    let name: String?
    let aliases: [String]
    let redirectID: UUID?

    private enum CodingKeys: String, CodingKey {
        case id, name, aliases
        case redirectID = "redirectId"
    }
}

struct CatalogPortrait: Decodable, Sendable {
    let assetID: UUID
    /// Normalized coordinates in the upright image, measured from the top left.
    let crop: CGRect

    private enum CodingKeys: String, CodingKey {
        case assetID = "assetId"
        case x, y, width, height
    }

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        assetID = try values.decode(UUID.self, forKey: .assetID)
        let box = try CGRect(
            x: values.decode(Double.self, forKey: .x), y: values.decode(Double.self, forKey: .y),
            width: values.decode(Double.self, forKey: .width), height: values.decode(Double.self, forKey: .height))
        crop = box.intersection(CGRect(x: 0, y: 0, width: 1, height: 1))
        guard box.size.width > 0, box.size.height > 0, !crop.isEmpty else {
            throw ClientError.invalid("Invalid face coordinates.")
        }
    }
}

struct CatalogAsset: Identifiable, Codable, Hashable, Sendable {
    let id: UUID
    let libraryID: UUID
    let fileName: String
    let mediaType: String
    let size: Int64
    let sha256: String
    let hasPreview: Bool
    let resourceSetID: UUID?
    let sharedBy: String?
    let capturedAt: Date
    var isSharedLibrary = false

    var isShared: Bool { isSharedLibrary || sharedBy != nil }
    var kind: LocalMediaItem.Kind { mediaType.lowercased().hasPrefix("video/") ? .video : .photo }

    // The Catalog stores the capture time (or upload fallback) in createdAt.
    // Preserve the wire value for keyset seeks rather than rounding it through Date.
    let createdAt: String

    private enum CodingKeys: String, CodingKey {
        case id, fileName, mediaType, size, sha256, hasPreview, sharedBy, createdAt, isSharedLibrary
        case libraryID = "libraryId"
        case resourceSetID = "resourceSetId"
    }

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        id = try values.decode(UUID.self, forKey: .id)
        libraryID = try values.decode(UUID.self, forKey: .libraryID)
        fileName = try values.decode(String.self, forKey: .fileName)
        mediaType = try values.decode(String.self, forKey: .mediaType)
        size = try values.decode(Int64.self, forKey: .size)
        sha256 = try values.decode(String.self, forKey: .sha256)
        hasPreview = try values.decode(Bool.self, forKey: .hasPreview)
        resourceSetID = try values.decodeIfPresent(UUID.self, forKey: .resourceSetID)
        sharedBy = try values.decodeIfPresent(String.self, forKey: .sharedBy)
        isSharedLibrary = try values.decodeIfPresent(Bool.self, forKey: .isSharedLibrary) ?? false
        createdAt = try values.decode(String.self, forKey: .createdAt)
        capturedAt = try Date.ISO8601FormatStyle(includingFractionalSeconds: createdAt.contains(".")).parse(createdAt)
    }
}
