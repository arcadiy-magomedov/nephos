import Foundation
import Testing

@testable import NephosCore

private let personal = "00000000-0000-0000-0000-000000000001"
private let shared = "00000000-0000-0000-0000-000000000002"
private let photo = "00000000-0000-0000-0000-000000000003"
private let video = "00000000-0000-0000-0000-000000000004"
private let instant = "2025-08-12T12:30:00.123456+00:00"

@MainActor
private final class CatalogTokens: AccessTokenProviding {
    func accessToken() async throws -> String { "fixture" }
    func recoverAccessToken(rejected: String) async throws -> String { "renewed" }
}

private final class CatalogProtocol: URLProtocol, @unchecked Sendable {
    override static func canInit(with request: URLRequest) -> Bool { true }
    override static func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        guard let url = request.url else { return }
        let query = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? []
        if url.path == "/v1/assets/\(video)/original" {
            respondToRange(url)
            return
        }
        guard request.value(forHTTPHeaderField: "Authorization") == "Bearer fixture" else {
            client?.urlProtocol(self, didFailWithError: URLError(.userAuthenticationRequired))
            return
        }
        let (status, text) = response(path: url.path, query: query)
        let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: nil, headerFields: nil)!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(text.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }

    private func respondToRange(_ url: URL) {
        let authorized = request.value(forHTTPHeaderField: "Authorization") == "Bearer renewed"
        let range = request.value(forHTTPHeaderField: "Range")
        let valid = range == "bytes=4-7"
        let status = authorized ? (range == "bytes=0-3" ? 200 : 206) : 401
        let headers = ["Content-Length": "4", "Content-Range": valid ? "bytes 4-7/12" : "bytes 0-3/12"]
        let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: nil, headerFields: headers)!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data("seek".utf8))
        client?.urlProtocolDidFinishLoading(self)
    }

    private func libraries(after: String?) -> (Int, String) {
        if after == personal {
            return (200, #"{"items":[{"id":"\#(shared)","isShared":true}]}"#)
        }
        return (200, #"{"items":[{"id":"\#(personal)","isShared":false}],"nextCursor":"\#(personal)"}"#)
    }

    private func response(path: String, query: [URLQueryItem]) -> (Int, String) {
        func value(_ name: String) -> String? { query.first { $0.name == name }?.value }
        switch path {
        case "/v1/libraries":
            return libraries(after: value("after"))
        case "/v1/libraries/\(personal)/assets":
            if let before = value("before"), before != instant || value("beforeId") != video { return (400, "") }
            return (200, #"{"items":[\#(asset(photo, personal, "image/jpeg"))]}"#)
        case "/v1/libraries/\(shared)/assets":
            guard value("before") == nil, value("limit") == "1" else { return (400, "") }
            return (200, #"{"items":[\#(asset(video, shared, "video/mp4"))]}"#)
        case "/v1/assets/\(photo)":
            return (200, asset(photo, personal, "image/jpeg", date: "2025-08-12T12:30:00Z"))
        case "/v1/assets/\(photo)/preview":
            guard value("size") == "1280", request.value(forHTTPHeaderField: "Accept") == "image/jpeg",
                request.cachePolicy == .useProtocolCachePolicy
            else { return (400, "") }
            return (200, "preview bytes")
        case "/v1/resource-sets/\(personal)":
            let manifest = """
                {"id":"\(personal)","kind":"single","sourceRevision":"rev","primaryAssetId":"\(photo)",
                "resources":[{"assetId":"\(photo)","role":"photo","sha256":"abc","size":4,
                "fileName":"file.jpg","uniformTypeIdentifier":"public.jpeg"}]}
                """
            return (200, manifest)
        default:
            return faces(path: path, after: value("after"), person: value("personId"))
        }
    }

    private func asset(_ id: String, _ library: String, _ mime: String, date: String = instant) -> String {
        """
        {"id":"\(id)","libraryId":"\(library)","fileName":"file","mediaType":"\(mime)","size":4,
        "sha256":"abc","createdAt":"\(date)","resourceSetId":"\(personal)","hasPreview":true,
        "sharedBy":\(id == video ? "\"Ada\"" : "null")}
        """
    }

    private func faces(path: String, after: String?, person: String?) -> (Int, String) {
        switch path {
        case "/v1/faces/people":
            let page = """
                {"items":[{"id":"\(personal)","name":"Ada","aliases":["A"],"redirectId":"\(shared)"}],
                "next":"\(personal)"}
                """
            return (200, page)
        case "/v1/faces/people/\(personal)/assets":
            if after == photo { return (200, #"{"items":["\#(video)"],"next":null}"#) }
            return (200, #"{"items":[],"next":"\#(photo)"}"#)
        case "/v1/faces/observations" where person == personal:
            if after == nil { return (200, #"{"items":[],"next":"\#(photo)"}"#) }
            return (200, #"{"items":[{"assetId":"\#(photo)","x":0.25,"y":0.25,"width":0.5,"height":0.5}]}"#)
        case "/v1/faces/people/\(personal)/name":
            guard request.httpMethod == "PUT", request.value(forHTTPHeaderField: "Content-Type") == "application/json"
            else { return (400, "") }
            return (204, "")
        default:
            return (403, "")
        }
    }
}

@MainActor
struct CatalogClientTests {
    private func makeClient() -> CatalogClient {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [CatalogProtocol.self]
        let connection = Connection(
            baseURL: URL(string: "https://catalog.invalid")!,
            config: ServerConfig(
                serverId: "fixture", issuer: "https://identity.invalid", clientId: "fixture",
                maxUploadBytes: 1000, chunkSize: 100), allowDevelopmentHTTP: false)
        return CatalogClient(
            api: API(connection: connection, auth: CatalogTokens(), session: URLSession(configuration: configuration)))
    }

    @Test func mergesLibraryPagesWithoutSkippingTies() async throws {
        let client = makeClient()
        defer { client.api.invalidate() }
        let first = try await client.assets(limit: 1)
        let movie = try #require(first.items.first)
        #expect(movie.id.uuidString == video)
        #expect(movie.kind == .video)
        #expect(movie.isSharedLibrary && movie.isShared)
        #expect(movie.sharedBy == "Ada")
        #expect(movie.resourceSetID?.uuidString == personal)
        let encoded = try JSONEncoder().encode(#require(first.next))
        let cursor = try JSONDecoder().decode(CatalogCursor.self, from: encoded)
        let second = try await client.assets(cursor: cursor, limit: 1)
        let still = try #require(second.items.first)
        #expect(still.id.uuidString == photo)
        #expect(still.kind == .photo)
        #expect(!still.isShared)
        #expect(second.next == nil)
    }

    @Test func preservesMicrosecondOrderingAndWireTimestamp() async throws {
        func decode(_ timestamp: String) throws -> CatalogAsset {
            let json = """
                {"id":"\(photo)","libraryId":"\(personal)","fileName":"photo","mediaType":"image/jpeg",
                "size":4,"sha256":"abc","createdAt":"\(timestamp)","hasPreview":true}
                """
            return try JSONDecoder().decode(CatalogAsset.self, from: Data(json.utf8))
        }
        let earlier = try decode(instant)
        let later = try decode("2025-08-12T12:30:00.123457+00:00")
        let encoded = try JSONEncoder().encode(earlier)
        let restored = try JSONDecoder().decode(CatalogAsset.self, from: encoded)
        #expect(restored.createdAt == instant)
        #expect(restored.capturedAt < later.capturedAt)
        #expect(restored == earlier)
    }

    @Test func renewsVideoAuthorizationAndRejectsIgnoredOrMisalignedRanges() async throws {
        let client = makeClient()
        defer { client.api.invalidate() }
        let source = LocalMediaItem.Remote(
            assetID: try #require(UUID(uuidString: video)), resourceSetID: nil, sharedBy: "Ada",
            hasPreview: false, size: 12, mediaType: "video/mp4")
        let bytes = try await client.videoBytes(source, range: 4..<8)
        #expect(bytes == Data("seek".utf8))
        for range: Range<Int64> in [0..<4, 8..<12, 12..<13] {
            do {
                _ = try await client.videoBytes(source, range: range)
                Issue.record("Accepted an invalid video range")
            } catch ClientError.invalid {}
        }
    }

    @Test func loadsPreviewAndManifest() async throws {
        let client = makeClient()
        defer { client.api.invalidate() }
        let asset = try await client.asset(id: #require(UUID(uuidString: photo)))
        let manifest = try await client.resourceSet(id: #require(asset.resourceSetID))
        #expect(manifest.resources.first?.assetId == asset.id)
        let bytes = try await client.preview(assetID: asset.id, size: 1280)
        #expect(bytes == Data("preview bytes".utf8))
    }

    @Test func followsFilteredPeoplePagesAndLoadsCrop() async throws {
        let client = makeClient()
        defer { client.api.invalidate() }
        let people = try await client.people()
        let person = try #require(people.items.first)
        #expect(person.aliases == ["A"])
        #expect(person.redirectID?.uuidString == shared)
        #expect(people.next == person.id)
        let first = try await client.personAssets(personID: person.id)
        #expect(first.items.isEmpty)
        let second = try await client.personAssets(personID: person.id, after: first.next)
        #expect(second.items.first?.uuidString == video)
        let face = try await client.portrait(personID: person.id)
        #expect(face?.assetID.uuidString == photo)
        #expect(face?.crop == CGRect(x: 0.25, y: 0.25, width: 0.5, height: 0.5))
        try await client.rename(personID: person.id, name: "Ada Lovelace", aliases: person.aliases)
    }

    @Test func propagatesAccessDenialAndSessionCancellation() async throws {
        let client = makeClient()
        do {
            _ = try await client.asset(id: UUID())
            Issue.record("Expected forbidden response")
        } catch let error as ClientError {
            #expect(error.isForbidden)
        }
        client.api.invalidate()
        do {
            _ = try await client.people()
            Issue.record("Expected cancellation")
        } catch is CancellationError {}
    }
}
