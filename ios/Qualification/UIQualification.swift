import CryptoKit
import SwiftUI
import UIKit

@main
final class QualificationApp: UIResponder, UIApplicationDelegate {
    var window: UIWindow?

    func application(
        _ application: UIApplication,
        didFinishLaunchingWithOptions options: [UIApplication.LaunchOptionsKey: Any]? = nil
    ) -> Bool {
        let window = UIWindow(frame: UIScreen.main.bounds)
        self.window = window
        let environment = ProcessInfo.processInfo.environment
        window.overrideUserInterfaceStyle = environment["NEPHOS_UI_THEME"] == "dark" ? .dark : .light
        window.rootViewController = UIHostingController(rootView: MediaStyle.background.ignoresSafeArea())
        window.makeKeyAndVisible()
        Task { @MainActor in
            do {
                try await showRequestedScreen(environment)
            } catch {
                show("QR_ERROR=\(errorCode(error))")
            }
        }
        return true
    }

    private func showRequestedScreen(_ environment: [String: String]) async throws {
        switch environment["NEPHOS_UI_SCREEN"] {
        case "generic-file-upload":
            guard let raw = environment["NEPHOS_FILE_UPLOAD_ORIGIN"], let origin = URL(string: raw) else {
                throw FileUploadError.invalid("Missing loopback upload fixture.")
            }
            try await FileUploadQualification.start(origin: origin)
            show("Generic file uploads queued")
        case "local-gallery":
            window?.rootViewController = galleryController(serverVideo: environment["NEPHOS_SERVER_VIDEO"] == "1")
        case "qr-native-checks":
            try await Task.detached { try Keychain.checkMigration() }.value
            try await checkBootstrap()
            show("QR native checks passed")
        case "passkey-fixture":
            #if DEBUG && UI_QUALIFICATION && targetEnvironment(simulator)
                await checkPasskeyFixture(environment["NEPHOS_PASSKEY_FIXTURE"])
            #else
                throw QREnrollmentError.invalidQR
            #endif
        case "qr-image-contract":
            guard let path = Bundle.main.object(forInfoDictionaryKey: "QualificationImagePath") as? String
            else { throw QREnrollmentError.invalidQR }
            let qr = try await Task.detached {
                let image = try Data(contentsOf: URL(fileURLWithPath: path))
                return try EnrollmentQR.parse(QRImageDecoder.payload(image))
            }.value
            guard qr.enrollment != nil else { throw QREnrollmentError.invalidQR }
            try await checkBootstrap(enrollment: qr)
            show("Enrollment image and PKCE passed")
        default:
            try await KeychainStorage().remove()
            let model = SignInModel()
            await model.restore()
            if environment["NEPHOS_UI_SCREEN"] == "invalid-qr" { await model.accept("not-a-nephos-code") }
            window?.rootViewController = UIHostingController(rootView: AppRootView(model: model))
        }
    }

    private func galleryController(serverVideo: Bool) -> UIViewController {
        if serverVideo { return UIHostingController(rootView: ServerVideoQualification()) }
        return UIHostingController(rootView: LocalGalleryQualification())
    }

    #if DEBUG && UI_QUALIFICATION && targetEnvironment(simulator)
        private func fixtureQR(at origin: URL) async throws -> EnrollmentQR {
            var request = HTTP.request(origin.appendingPathComponent("fixture/qr"))
            request.setValue("image/png", forHTTPHeaderField: "Accept")
            let image = try await HTTP.data(request, maximum: 32 * 1024 * 1024)
            let qr = try await Task.detached {
                try EnrollmentQR.parse(QRImageDecoder.payload(image))
            }.value
            guard qr.server == origin, qr.enrollment != nil else { throw QREnrollmentError.invalidQR }
            return qr
        }

        private func fixtureCallback(for url: URL, origin: URL) async throws -> URL {
            guard URLPolicy.sameOrigin(origin, url) else { throw QREnrollmentError.invalidQR }
            var post = HTTP.request(
                origin.appendingPathComponent("fixture/browser"), method: "POST",
                body: Data(url.absoluteString.utf8), contentType: "text/plain; charset=utf-8")
            post.setValue("text/plain", forHTTPHeaderField: "Accept")
            post.timeoutInterval = 90
            let response = try await HTTP.data(post, maximum: 32 * 1024)
            guard let text = String(data: response, encoding: .utf8),
                let callback = URL(string: text.trimmingCharacters(in: .newlines), encodingInvalidCharacters: false)
            else { throw QREnrollmentError.invalidCallback }
            return callback
        }

        private func verifyRevokedRefresh(_ current: Credentials) async throws {
            do {
                _ = try await AuthSession.renewCredentials(current)
                throw ClientError.invalid("Revocation was not enforced.")
            } catch ClientError.signedOut {}
        }

        private func checkPasskeyFixture(_ raw: String?) async {
            struct Libraries: Decodable, Sendable { let items: [UploadLibrary] }
            var stage = "origin"
            let store = KeychainStorage()
            do {
                guard let raw, let origin = URL(string: raw), let port = origin.port, (1...65535).contains(port),
                    raw == "https://localhost:\(port)", Bundle.main.bundleIdentifier == "app.nephos.ui-qualification"
                else { throw QREnrollmentError.invalidQR }
                stage = "reset"
                try await store.remove()
                stage = "image"
                let qr = try await fixtureQR(at: origin)
                stage = "discovery"
                let signedIn = try await QREnrollmentClient.signIn(qr) { url in
                    let setup = url == qr.enrollment
                    stage = setup ? "enrollment" : "authorization"
                    let callback = try await self.fixtureCallback(for: url, origin: origin)
                    stage = setup ? "enrolled" : "exchange"
                    return callback
                }
                stage = "keychain"
                try await store.update { $0.save(signedIn) }
                guard let restored = try await KeychainStorage().vault().current,
                    restored.subject == signedIn.subject, restored.refreshToken == signedIn.refreshToken,
                    restored.deviceKey == signedIn.deviceKey
                else { throw ClientError.signedOut }
                stage = "renewal"
                let session = AuthSession(credentials: restored, store: store)
                let access = try await session.recoverAccessToken(rejected: restored.accessToken)
                guard let renewed = try await store.vault().current, renewed.accessToken == access,
                    renewed.deviceThumbprint == restored.deviceThumbprint, renewed.subject == restored.subject,
                    renewed.refreshToken == session.credentials?.refreshToken
                else { throw ClientError.signedOut }
                stage = "catalog"
                let api = API(connection: renewed.connection, auth: session)
                defer { api.invalidate() }
                _ = try await api.json(Libraries.self, "v1/libraries", query: [URLQueryItem(name: "limit", value: "1")])
                stage = "revoke"
                guard let current = try await store.vault().current else { throw ClientError.signedOut }
                try await AuthSession.revokeCredentials(current)
                stage = "revoked-refresh"
                try await verifyRevokedRefresh(current)
                stage = "cleanup"
                try await session.signOut()
                guard try await store.vault().current == nil else { throw ClientError.signedOut }
                show("Passkey fixture passed")
            } catch {
                let code = errorCode(error)
                do { try await store.remove() } catch { stage = "cleanup" }
                show("QR_STAGE=\(stage) QR_ERROR=\(code)")
            }
        }
    #endif

    private func checkBootstrap(enrollment: EnrollmentQR? = nil) async throws {
        let origin = enrollment?.server.absoluteString ?? "https://photos.example.test"
        let issuer = origin + "/realms/nephos"
        let oidc = issuer + "/protocol/openid-connect"
        let discovery = OIDCDiscovery(
            issuer: issuer, authorizationEndpoint: URL(string: oidc + "/auth")!,
            tokenEndpoint: URL(string: oidc + "/token")!, jwksURI: URL(string: oidc + "/certs")!,
            revocationEndpoint: nil)
        for setup in [true, false] {
            var fields: [String: Any] = ["version": 2, "server": origin]
            if setup {
                fields["enrollment"] =
                    enrollment?.enrollment?.absoluteString
                    ?? issuer + "/login-actions/action-token?key=fixture&client_id=nephos-ios"
            }
            let data = try JSONSerialization.data(withJSONObject: fields)
            guard let payload = String(data: data, encoding: .utf8) else { throw QREnrollmentError.invalidQR }
            let qr = try EnrollmentQR.parse(payload)
            var needsSetup = setup
            var challenge: String?
            let (_, form) = try await QREnrollmentClient.authorize(qr, discovery: discovery) { url in
                if needsSetup {
                    guard url == qr.enrollment else { throw QREnrollmentError.invalidQR }
                    needsSetup = false
                    return URL(string: "nephos://oauth/enrolled")!
                }
                guard url.absoluteString.hasPrefix(oidc + "/auth?"),
                    let query = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems,
                    query.contains(URLQueryItem(name: "client_id", value: "nephos-ios")),
                    query.contains(URLQueryItem(name: "redirect_uri", value: "nephos://oauth/callback")),
                    query.contains(URLQueryItem(name: "response_type", value: "code")),
                    query.contains(URLQueryItem(name: "scope", value: "openid offline_access")),
                    query.contains(URLQueryItem(name: "code_challenge_method", value: "S256")),
                    !query.contains(where: { ["key", "code_verifier", "dpop_jkt"].contains($0.name) }),
                    let state = query.first(where: { $0.name == "state" })?.value
                else { throw QREnrollmentError.invalidCallback }
                challenge = query.first(where: { $0.name == "code_challenge" })?.value
                return URL(string: "nephos://oauth/callback?state=\(state)&code=fixture")!
            }
            guard !needsSetup, let verifier = form["code_verifier"], verifier.count == 43,
                challenge == Hashing.base64URL(Data(SHA256.hash(data: Data(verifier.utf8)))),
                form["grant_type"] == "authorization_code"
            else { throw QREnrollmentError.invalidCallback }
        }
    }

    private func errorCode(_ error: Error) -> String {
        if let error = error as? QREnrollmentError { return error.rawValue }
        if let error = error as? URLError { return "url:\(error.code.rawValue)" }
        if case ClientError.http(let status, _) = error { return "http:\(status)" }
        return "unexpected"
    }

    private func show(_ text: String) {
        window?.rootViewController = UIHostingController(rootView: Text(text))
    }
}
