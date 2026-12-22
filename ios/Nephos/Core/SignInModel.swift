import Foundation
import Observation

@MainActor
@Observable
final class SignInModel {
    enum Screen: Equatable {
        case restoring, welcome, scanner, connecting, signedIn, recovery, qrError
    }

    private(set) var screen: Screen = .restoring
    private(set) var message = ""
    private(set) var serverName = ""
    private(set) var signingOut = false
    private(set) var accessDenied = false
    private(set) var catalogAPI: API? {
        didSet { oldValue?.invalidate() }
    }
    @ObservationIgnored private let store: any SessionStorage
    @ObservationIgnored private let browser: QREnrollmentClient.Browser
    @ObservationIgnored private let renew: (@MainActor (Credentials) async throws -> Credentials)?
    @ObservationIgnored private let validate: @MainActor (AuthSession) async throws -> Void
    @ObservationIgnored private var auth: AuthSession?
    @ObservationIgnored private var operation: Task<Void, Never>?
    @ObservationIgnored private var generation = UUID()

    init(
        store: any SessionStorage = KeychainStorage(),
        browser: @escaping QREnrollmentClient.Browser = { _ in throw QREnrollmentError.invalidCallback },
        renew: (@MainActor (Credentials) async throws -> Credentials)? = nil,
        validate: @escaping @MainActor (AuthSession) async throws -> Void = SignInModel.validateSession
    ) {
        self.store = store
        self.browser = browser
        self.renew = renew
        self.validate = validate
    }

    func restore() async {
        await run {
            if let session = self.auth, self.screen == .signedIn {
                try await self.validate(session)
                try Task.checkCancellation()
                self.connectCatalog(session)
                self.message = ""
                self.accessDenied = false
                return
            }
            let vault = try await self.store.vault()
            try Task.checkCancellation()
            if let saved = vault.current {
                try await self.establish(saved, restoringLocalContent: true)
            } else {
                self.screen = .welcome
            }
        }
    }

    func scan() {
        guard operation == nil else { return }
        message = ""
        screen = .scanner
    }

    func cancelScan() {
        guard screen == .scanner else { return }
        screen = .welcome
    }

    func scannerFailed(_ error: Error) {
        guard screen == .scanner else { return }
        message = error.localizedDescription
        screen = .qrError
    }

    func importImage(_ data: Data) async {
        await run {
            self.screen = .connecting
            let payload = try await Task.detached { try QRImageDecoder.payload(data) }.value
            try Task.checkCancellation()
            try await self.enroll(payload)
        }
    }

    func accept(_ payload: String) async {
        await run {
            self.screen = .connecting
            try await self.enroll(payload)
        }
    }

    func imageFailed(_ error: Error) {
        guard operation == nil else { return }
        message = error.localizedDescription
        screen = .qrError
    }

    func signOut(remotely: Bool = false) async {
        guard !signingOut else { return }
        signingOut = true
        defer { signingOut = false }
        generation = UUID()
        operation?.cancel()
        operation = nil
        catalogAPI = nil
        auth?.invalidate()
        auth = nil
        do {
            if remotely {
                guard let saved = try await store.vault().current else {
                    throw ClientError.invalid(
                        """
                        Remote sign-out was not confirmed. Finish restoring your session or choose device-only sign-out.
                        """
                    )
                }
                try await AuthSession.revokeCredentials(saved)
            }
            try await store.remove()
            accessDenied = false
            serverName = ""
            message = remotely ? "" : "Signed out on this device. The server session was not revoked."
            screen = .welcome
        } catch {
            screen = .recovery
            message = error.localizedDescription
        }
    }

    func handleExternalSignOut() async {
        guard !signingOut, screen == .signedIn else { return }
        signingOut = true
        defer { signingOut = false }
        generation = UUID()
        operation?.cancel()
        operation = nil
        catalogAPI = nil
        auth?.invalidate()
        auth = nil
        accessDenied = false
        do {
            try await store.remove()
            serverName = ""
            message = ClientError.signedOut.localizedDescription
            screen = .welcome
        } catch {
            screen = .recovery
            message = error.localizedDescription
        }
    }

    private func enroll(_ payload: String) async throws {
        let qr = try EnrollmentQR.parse(payload)
        let credentials = try await QREnrollmentClient.signIn(qr, browser: browser)
        try Task.checkCancellation()
        try await store.update { vault in
            try Task.checkCancellation()
            vault.save(credentials)
        }
        try Task.checkCancellation()
        try await establish(credentials)
    }

    private func establish(_ credentials: Credentials, restoringLocalContent: Bool = false) async throws {
        let session = AuthSession(credentials: credentials, store: store, renew: renew)
        catalogAPI = nil
        auth?.invalidate()
        auth = session
        serverName = credentials.connection.baseURL.host ?? credentials.connection.baseURL.absoluteString
        // Local Photos needs no server authorization. Protected requests still authenticate independently.
        if restoringLocalContent { screen = .signedIn }
        try await validate(session)
        try Task.checkCancellation()
        connectCatalog(session)
        screen = .signedIn
        accessDenied = false
        message = ""
    }

    private func connectCatalog(_ session: AuthSession) {
        guard catalogAPI == nil, let connection = session.credentials?.connection else { return }
        let cache = URLCache(memoryCapacity: 32 * 1024 * 1024, diskCapacity: 0)
        catalogAPI = API(connection: connection, auth: session, session: HTTP.makeSession(cache: cache))
    }

    func uploadScope(for libraryID: UUID) async throws -> String {
        guard let saved = auth?.credentials else { throw ClientError.signedOut }
        let installation = try await store.vault().installationID
        return UploadDestination(
            connection: saved.connection, subject: saved.subject, installationID: installation,
            libraryID: libraryID, libraryName: ""
        ).scope
    }

    private func run(_ work: @escaping @MainActor () async throws -> Void) async {
        guard !signingOut else { return }
        if let operation {
            await operation.value
            return
        }
        let version = generation
        let task = Task { @MainActor in
            do { try await work() } catch {
                guard self.generation == version else { return }
                await self.handle(error, version: version)
            }
        }
        operation = task
        await task.value
        if generation == version { operation = nil }
    }

    private func handle(_ error: Error, version: UUID) async {
        catalogAPI = nil
        if error is ClientError, case ClientError.signedOut = error {
            do {
                try await store.remove()
                guard generation == version else { return }
                auth?.invalidate()
                auth = nil
                accessDenied = false
                screen = .welcome
                message = error.localizedDescription
            } catch {
                guard generation == version else { return }
                screen = .recovery
                message = error.localizedDescription
            }
            return
        }
        if auth?.credentials != nil {
            screen = .signedIn
            accessDenied = (error as? ClientError)?.isForbidden == true
            message =
                AuthSession.isCancelled(error) ? "Connection interrupted. Please retry." : error.localizedDescription
            return
        }
        do {
            let vault = try await store.vault()
            guard generation == version else { return }
            screen = vault.current != nil ? .recovery : .qrError
            message =
                AuthSession.isCancelled(error) ? "Connection interrupted. Please retry." : error.localizedDescription
        } catch {
            guard generation == version else { return }
            screen = .recovery
            message = error.localizedDescription
        }
    }
}

extension SignInModel {
    static func validateSession(_ session: AuthSession) async throws {
        guard let saved = session.credentials else { throw ClientError.signedOut }
        let connection = saved.connection
        _ = try URLPolicy.validate(connection.baseURL.absoluteString)
        let config = try await HTTP.json(
            ServerConfig.self, HTTP.request(connection.baseURL.appendingPathComponent("v1/config")))
        let advertised = Connection(baseURL: connection.baseURL, config: config, allowDevelopmentHTTP: false)
        guard connection.hasSameIdentity(as: advertised) else {
            throw ClientError.invalid("The saved server identity changed. Contact your administrator.")
        }
        let api = API(connection: connection, auth: session)
        defer { api.invalidate() }
        _ = try await api.data(api.request("v1/libraries", query: [URLQueryItem(name: "limit", value: "1")]))
    }
}
