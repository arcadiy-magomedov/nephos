import Foundation

protocol SessionStorage: Sendable {
    func vault() async throws -> EnrollmentVault
    @discardableResult
    func update(_ change: @Sendable (inout EnrollmentVault) throws -> Void) async throws -> EnrollmentVault
    func remove() async throws
}

actor KeychainStorage: SessionStorage {
    func vault() throws -> EnrollmentVault { try Keychain.vault() }
    @discardableResult
    func update(_ change: @Sendable (inout EnrollmentVault) throws -> Void) throws -> EnrollmentVault {
        try Keychain.update(change)
    }

    func remove() throws { try Keychain.remove() }
}

// Foreground validation and background transfers can both notice expiry.
// Redeem a rotating refresh token only once, including across AuthSession instances.
actor SessionRenewal {
    static let shared = SessionRenewal()
    private var tasks: [String: Task<Credentials, Error>] = [:]

    func refresh(_ saved: Credentials, store: any SessionStorage) async throws -> Credentials {
        if let task = tasks[saved.nonce] { return try await task.value }
        let task = Task {
            guard let latest = try await store.vault().current, latest.nonce == saved.nonce,
                latest.subject == saved.subject, latest.connection.hasSameIdentity(as: saved.connection)
            else { throw CancellationError() }
            if latest.accessToken != saved.accessToken, latest.expiresAt.timeIntervalSinceNow > 60 {
                return latest
            }
            let updated = try await AuthSession.renewCredentials(latest)
            try await store.update { try $0.refresh(updated, previous: latest) }
            return updated
        }
        tasks[saved.nonce] = task
        defer { tasks[saved.nonce] = nil }
        return try await task.value
    }
}
extension EnrollmentVault {
    mutating func refresh(_ credentials: Credentials, previous: Credentials) throws {
        let account = AccountIdentity.key(connection: previous.connection, subject: previous.subject)
        guard activeAccount == account, current?.nonce == previous.nonce,
            current?.refreshToken == previous.refreshToken, current?.deviceKey == credentials.deviceKey,
            credentials.deviceKey == previous.deviceKey, credentials.deviceThumbprint == previous.deviceThumbprint,
            credentials.subject == previous.subject, credentials.nonce == previous.nonce,
            credentials.connection.hasSameIdentity(as: previous.connection)
        else { throw CancellationError() }
        current = credentials
    }
}

enum OAuthResponse {
    static func tokens(_ data: Data, status: Int) throws -> TokenResponse {
        if status == 400,
            let fields = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
            fields["error"] as? String == "invalid_grant"
        {
            throw ClientError.signedOut
        }
        guard (200..<300).contains(status) else {
            throw ClientError.http(status, "Session renewal failed. Your saved session has been kept; retry later.")
        }
        let tokens = try JSONDecoder().decode(TokenResponse.self, from: data)
        guard tokens.tokenType.lowercased() == "bearer", tokens.expiresIn.isFinite,
            tokens.expiresIn > 0, !tokens.accessToken.isEmpty, tokens.refreshToken?.isEmpty != true
        else { throw ClientError.invalid("Unsupported token response. Your saved session has been kept.") }
        return tokens
    }
}
