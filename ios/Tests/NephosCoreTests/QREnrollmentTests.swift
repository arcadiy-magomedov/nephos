import CoreImage
import CryptoKit
import Foundation
import ImageIO
import XCTest

@testable import NephosCore

final class QREnrollmentTests: XCTestCase {
    private let origin = "https://photos.tailnet.ts.net"
    private var action: String {
        origin + "/realms/nephos/login-actions/action-token?key=a.b.c&client_id=nephos-ios"
    }

    private func parse(_ server: String, link: Any? = nil) throws -> EnrollmentQR {
        var fields: [String: Any] = ["version": 2, "server": server]
        fields["enrollment"] = link
        let data = try JSONSerialization.data(withJSONObject: fields)
        return try EnrollmentQR.parse(XCTUnwrap(String(data: data, encoding: .utf8)))
    }

    func testStrictServerOrSetupOnly() throws {
        XCTAssertNil(try parse(origin).enrollment)
        XCTAssertEqual(try parse(origin, link: action).enrollment?.absoluteString, action)
        for server in [
            "http://photos.test", "https://127.0.0.1", "https://[::1]", "https://localhost", "https://A.test",
            "https://localhost:8443",
            "https://a..test", "https://-a.test", "https://a.test.", "https://user@photos.test",
            origin + "/", origin + ":8443", origin + "?a", origin + "#", origin + "/realms/nephos",
        ] {
            XCTAssertThrowsError(try parse(server))
        }
        for link: Any in [
            NSNull(), "", action + "#frag", action + "&key=again", action + "&redirect_uri=https://other.test",
            action.replacingOccurrences(of: origin, with: "https://other.test"),
            action.replacingOccurrences(of: "a.b.c", with: ""),
            action.replacingOccurrences(of: "nephos-ios", with: "console"),
            action.replacingOccurrences(of: "action-token", with: "other"),
        ] {
            XCTAssertThrowsError(try parse(origin, link: link))
        }
        for raw in [
            #"{"v":1,"origin":"https://a.test","secret":"fixture","inviteId":"fixture"}"#,
            #"{"version":2,"server":"https://a.test","extra":true}"#,
            #"{"version":2,"server":"https://a.test","server":"https://b.test"}"#,
            #"{"version":"2","server":"https://a.test"}"#,
        ] {
            XCTAssertThrowsError(try EnrollmentQR.parse(raw))
        }
    }

    func testFreshPKCEAndBoundCallback() throws {
        let issuer = origin + "/realms/nephos"
        let request = AuthorizationRequest()
        let auth = try request.url(endpoint: XCTUnwrap(URL(string: issuer + "/auth")))
        let items = try XCTUnwrap(URLComponents(url: auth, resolvingAgainstBaseURL: false)?.queryItems)
        let query = Dictionary(uniqueKeysWithValues: items.map { ($0.name, $0.value ?? "") })
        XCTAssertEqual(query["code_challenge_method"], "S256")
        XCTAssertEqual(query["scope"], "openid offline_access")
        XCTAssertEqual(query["client_id"], "nephos-ios")
        XCTAssertEqual(query["redirect_uri"], "nephos://oauth/callback")
        XCTAssertEqual(query["response_type"], "code")
        XCTAssertNil(query["code_verifier"])
        XCTAssertNil(query["dpop_jkt"])
        XCTAssertNotEqual(query["nonce"], AuthorizationRequest().nonce)
        XCTAssertNotEqual(query["state"], AuthorizationRequest().state)
        let callback = "nephos://oauth/callback?state=\(request.state)&code=fixture"
        let fields = try request.fields(callback: XCTUnwrap(URL(string: callback)), issuer: issuer)
        let verifier = try XCTUnwrap(fields["code_verifier"])
        XCTAssertEqual(verifier.count, 43)
        XCTAssertEqual(query["code_challenge"], Hashing.base64URL(Data(SHA256.hash(data: Data(verifier.utf8)))))
        XCTAssertEqual(fields["grant_type"], "authorization_code")
        XCTAssertEqual(fields["redirect_uri"], query["redirect_uri"])
        for invalid in [
            callback + "&state=wrong", callback + "&code=another", callback + "#fragment", callback + "&error=denied",
            callback + "&iss=https://other.test", callback.replacingOccurrences(of: request.state, with: "wrong"),
            callback.replacingOccurrences(of: "oauth", with: "other"),
            callback.replacingOccurrences(of: "callback", with: "enrolled"),
        ] {
            XCTAssertThrowsError(try request.fields(callback: XCTUnwrap(URL(string: invalid)), issuer: issuer))
        }
    }

    @MainActor
    func testEnrollmentCannotSupplyAuthorizationCode() async throws {
        let qr = try parse(origin, link: action)
        let issuer = origin + "/realms/nephos"
        let discovery = OIDCDiscovery(
            issuer: issuer, authorizationEndpoint: URL(string: issuer + "/auth")!,
            tokenEndpoint: URL(string: issuer + "/token")!, jwksURI: URL(string: issuer + "/keys")!,
            revocationEndpoint: nil)
        var count = 0
        do {
            _ = try await QREnrollmentClient.authorize(qr, discovery: discovery) { _ in
                count += 1
                return URL(string: "nephos://oauth/enrolled?code=fixture")!
            }
            XCTFail("Unexpected completion")
        } catch QREnrollmentError.invalidCallback {}
        XCTAssertEqual(count, 1)
    }

    func testRealQRCodeImageDecoderRejectsInvalidImageAndDecodesCredential() throws {
        let payload = #"{"version":2,"server":"https://photos.example.test"}"#
        let filter = try XCTUnwrap(CIFilter(name: "CIQRCodeGenerator"))
        filter.setValue(Data(payload.utf8), forKey: "inputMessage")
        filter.setValue("M", forKey: "inputCorrectionLevel")
        let output = try XCTUnwrap(filter.outputImage).transformed(by: CGAffineTransform(scaleX: 8, y: 8))
        let framed = output.composited(
            over: CIImage(color: .white).cropped(to: output.extent.insetBy(dx: -32, dy: -32)))
        func png(_ source: CIImage) throws -> Data {
            let image = try XCTUnwrap(CIContext().createCGImage(source, from: source.extent))
            let data = NSMutableData()
            let destination = try XCTUnwrap(CGImageDestinationCreateWithData(data, "public.png" as CFString, 1, nil))
            CGImageDestinationAddImage(destination, image, nil)
            XCTAssertTrue(CGImageDestinationFinalize(destination))
            return data as Data
        }
        XCTAssertEqual(try QRImageDecoder.payload(png(framed)), payload)
        XCTAssertEqual(
            try QRImageDecoder.payload(png(framed.transformed(by: CGAffineTransform(rotationAngle: .pi / 2)))), payload)
        let shifted = framed.transformed(by: CGAffineTransform(translationX: framed.extent.width + 64, y: 0))
        let combined = framed.composited(over: shifted).composited(
            over: CIImage(color: .white).cropped(to: framed.extent.union(shifted.extent)))
        XCTAssertThrowsError(try QRImageDecoder.payload(png(combined)))
        XCTAssertThrowsError(try QRImageDecoder.payload(png(CIImage(color: .white).cropped(to: framed.extent))))
        XCTAssertThrowsError(try QRImageDecoder.payload(Data("not-an-image".utf8)))
        XCTAssertThrowsError(try QRImageDecoder.payload(Data(repeating: 0, count: 32 * 1024 * 1024 + 1)))
    }
}
