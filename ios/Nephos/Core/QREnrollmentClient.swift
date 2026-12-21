import CryptoKit
import Foundation

struct AuthorizationRequest: Sendable {
    static let redirect = "nephos://oauth/callback"
    let state = random()
    let nonce = random()
    private let verifier = random()

    private static func random() -> String {
        let key = SymmetricKey(size: .bits256)
        return key.withUnsafeBytes { Hashing.base64URL(Data($0)) }
    }

    func url(endpoint: URL) throws -> URL {
        var parts = URLComponents(url: endpoint, resolvingAgainstBaseURL: false)
        let challenge = Hashing.base64URL(Data(SHA256.hash(data: Data(verifier.utf8))))
        parts?.queryItems = [
            URLQueryItem(name: "client_id", value: "nephos-ios"),
            URLQueryItem(name: "redirect_uri", value: Self.redirect),
            URLQueryItem(name: "response_type", value: "code"),
            URLQueryItem(name: "scope", value: "openid offline_access"),
            URLQueryItem(name: "state", value: state),
            URLQueryItem(name: "nonce", value: nonce),
            URLQueryItem(name: "code_challenge_method", value: "S256"),
            URLQueryItem(name: "code_challenge", value: challenge),
        ]
        guard let url = parts?.url else { throw QREnrollmentError.invalidQR }
        return url
    }

    func fields(callback: URL, issuer: String) throws -> [String: String] {
        guard callback.absoluteString.hasPrefix(Self.redirect + "?"),
            let parts = URLComponents(url: callback, resolvingAgainstBaseURL: false), parts.fragment == nil,
            let items = parts.queryItems, Set(items.map(\.name)).count == items.count,
            !items.contains(where: { $0.name == "error" }),
            items.contains(URLQueryItem(name: "state", value: state)),
            items.allSatisfy({ $0.name != "iss" || $0.value == issuer }),
            let code = items.first(where: { $0.name == "code" })?.value, !code.isEmpty
        else { throw QREnrollmentError.invalidCallback }
        return [
            "client_id": "nephos-ios", "grant_type": "authorization_code", "redirect_uri": Self.redirect,
            "code": code, "code_verifier": verifier,
        ]
    }
}

enum QREnrollmentClient {
    typealias Browser = @MainActor @Sendable (URL) async throws -> URL

    static func authorize(_ qr: EnrollmentQR, discovery: OIDCDiscovery, browser: Browser) async throws
        -> (AuthorizationRequest, [String: String])
    {
        if let link = qr.enrollment {
            let completion = try await browser(link)
            guard completion.absoluteString == "nephos://oauth/enrolled" else {
                throw QREnrollmentError.invalidCallback
            }
        }
        try Task.checkCancellation()
        let request = AuthorizationRequest()
        let callback = try await browser(request.url(endpoint: discovery.authorizationEndpoint))
        try Task.checkCancellation()
        return (request, try request.fields(callback: callback, issuer: discovery.issuer))
    }

    static func signIn(_ qr: EnrollmentQR, browser: Browser) async throws -> Credentials {
        let config = try await HTTP.json(
            ServerConfig.self, HTTP.request(qr.server.appendingPathComponent("v1/config")))
        let connection = Connection(baseURL: qr.server, config: config, allowDevelopmentHTTP: false)
        let discovery = try await AuthSession.discovery(connection)
        let (request, fields) = try await authorize(qr, discovery: discovery, browser: browser)
        let key = DPoPKey(signingKey: try DeviceSigningKey.generate())
        let (data, response) = try await OAuthTransport.post(discovery.tokenEndpoint, fields: fields, key: key)
        guard response.statusCode == 200 else { throw QREnrollmentError.invalidCallback }
        let tokens = try OAuthResponse.tokens(data, status: response.statusCode)
        guard let idToken = tokens.idToken, let refresh = tokens.refreshToken else {
            throw ClientError.invalid("The server did not issue a persistent OIDC session.")
        }
        let subject = try await JWTVerifier.verify(
            idToken, discovery: discovery, clientID: config.clientId, purpose: .authorization(nonce: request.nonce))
        try await JWTVerifier.verifyAccess(
            tokens.accessToken, discovery: discovery, clientID: config.clientId, subject: subject)
        let thumbprint = try key.thumbprint
        try RefreshTokenClaims.validateResponseCredential(
            refresh, issuer: discovery.issuer, clientID: config.clientId, subject: subject, thumbprint: thumbprint)
        return Credentials(
            connection: connection, subject: subject, nonce: request.nonce, accessToken: tokens.accessToken,
            refreshToken: refresh, expiresAt: Date().addingTimeInterval(tokens.expiresIn),
            deviceKey: key.signingKey.persisted, deviceThumbprint: thumbprint)
    }
}
