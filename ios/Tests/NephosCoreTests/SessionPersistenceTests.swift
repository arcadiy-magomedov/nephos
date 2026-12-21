import Foundation
import XCTest

@testable import NephosCore

@MainActor
private final class MemorySessionStorage: SessionStorage {
    var data: Data
    var readFails = false
    var writeFails = false

    init(_ credentials: Credentials?) throws {
        var vault = EnrollmentVault()
        if let credentials { vault.save(credentials) }
        data = try JSONEncoder().encode(vault)
    }

    func vault() throws -> EnrollmentVault {
        if readFails { throw ClientError.invalid("Keychain locked") }
        return try JSONDecoder().decode(EnrollmentVault.self, from: data)
    }

    @discardableResult
    func update(_ change: @Sendable (inout EnrollmentVault) throws -> Void) throws -> EnrollmentVault {
        if writeFails { throw ClientError.invalid("Keychain write failed") }
        var value = try vault()
        try change(&value)
        data = try JSONEncoder().encode(value)
        return value
    }

    func remove() throws {
        if writeFails { throw ClientError.invalid("Keychain delete failed") }
        data = try JSONEncoder().encode(EnrollmentVault())
    }
}

@MainActor
private final class RenewalState {
    var offline = true
}

final class SessionPersistenceTests: XCTestCase {
    private func credentials(expiry: Date = .distantPast, key: Data = Data(), thumbprint: String = "fixture")
        -> Credentials
    {
        Credentials(
            connection: Connection(
                baseURL: URL(string: "https://photos.example.test")!,
                config: ServerConfig(
                    serverId: "test", issuer: "https://photos.example.test/realms/nephos",
                    clientId: "nephos-ios", maxUploadBytes: nil, chunkSize: nil),
                allowDevelopmentHTTP: false),
            subject: "test-account", nonce: "test-nonce", accessToken: "old-access",
            refreshToken: "offline-refresh", expiresAt: expiry, deviceKey: key, deviceThumbprint: thumbprint)
    }

    @MainActor
    func testBoundKeyRestoresAndCannotBeReplacedDuringRefresh() throws {
        let key = DPoPKey(signingKey: try DeviceSigningKey.generate())
        let thumbprint = try key.thumbprint
        let saved = credentials(key: key.signingKey.persisted, thumbprint: thumbprint)
        let store = try MemorySessionStorage(saved)
        let restored = try XCTUnwrap(store.vault().current)
        XCTAssertEqual(try restored.proofKey().thumbprint, thumbprint)
        let wrongKey = try DeviceSigningKey.generate()
        let mismatched = credentials(key: wrongKey.persisted, thumbprint: thumbprint)
        XCTAssertThrowsError(try mismatched.proofKey())
        XCTAssertThrowsError(try store.update { try $0.refresh(mismatched, previous: restored) })
        XCTAssertThrowsError(try credentials(thumbprint: thumbprint).proofKey())
        XCTAssertEqual(try store.vault().current?.deviceKey, saved.deviceKey)
    }

    func testOnlyDefinitiveInvalidGrantRequiresSignInAgain() throws {
        for reason in ["Offline user session not found", "Refresh token expired", "Token is not active", ""] {
            let data = try JSONSerialization.data(
                withJSONObject: ["error": "invalid_grant", "error_description": reason])
            XCTAssertThrowsError(try OAuthResponse.tokens(data, status: 400)) {
                guard case ClientError.signedOut = $0 else {
                    return XCTFail("Must invalidate the rejected refresh token")
                }
            }
        }
        for status in [400, 401, 403, 429, 500, 503] {
            XCTAssertThrowsError(
                try OAuthResponse.tokens(Data(#"{"error":"temporarily_unavailable"}"#.utf8), status: status)
            ) {
                guard case ClientError.http = $0 else { return XCTFail("Must preserve credentials on service errors") }
            }
        }
    }

    @MainActor
    func testRefreshIsSavedAndReusedAfterColdLaunch() async throws {
        let saved = credentials()
        let store = try MemorySessionStorage(saved)
        var calls = 0
        let renew: @MainActor (Credentials) async throws -> Credentials = { previous in
            calls += 1
            XCTAssertEqual(previous.refreshToken, "offline-refresh")
            var value = previous
            value.accessToken = "new-access"
            value.refreshToken = "new-refresh"
            value.expiresAt = Date().addingTimeInterval(300)
            return value
        }
        let first = AuthSession(credentials: saved, store: store, renew: renew)
        let access = try await first.accessToken()
        XCTAssertEqual(access, "new-access")
        let restored = try XCTUnwrap(store.vault().current)
        XCTAssertEqual(restored.refreshToken, "new-refresh")
        let relaunched = AuthSession(credentials: restored, store: store, renew: renew)
        let second = try await relaunched.accessToken()
        XCTAssertEqual(second, "new-access")
        XCTAssertEqual(calls, 1)
    }

    @MainActor
    func testConcurrentRequestsShareRefreshAndCannotResurrectAfterSignOut() async throws {
        let saved = credentials()
        let store = try MemorySessionStorage(saved)
        var completion: CheckedContinuation<Credentials, Error>?
        var calls = 0
        let auth = AuthSession(credentials: saved, store: store) { _ in
            calls += 1
            return try await withCheckedThrowingContinuation { completion = $0 }
        }
        let first = Task { try await auth.accessToken() }
        let second = Task { try await auth.accessToken() }
        while completion == nil { await Task.yield() }
        await Task.yield()
        XCTAssertEqual(calls, 1)
        try await auth.signOut()
        var renewed = saved
        renewed.accessToken = "late-response"
        renewed.expiresAt = .distantFuture
        completion?.resume(returning: renewed)
        for task in [first, second] {
            do {
                _ = try await task.value
                XCTFail("A cancelled refresh must not restore a signed-out session")
            } catch is CancellationError {}
        }
        XCTAssertNil(try store.vault().current)
        XCTAssertNil(auth.credentials)
    }

    @MainActor
    func testOfflineColdLaunchKeepsSessionAndRetryDoesNotNeedQR() async throws {
        let store = try MemorySessionStorage(credentials())
        let state = RenewalState()
        let model = SignInModel(
            store: store,
            renew: { previous in
                if state.offline { throw URLError(.notConnectedToInternet) }
                var result = previous
                result.expiresAt = .distantFuture
                return result
            },
            validate: { session in _ = try await session.accessToken() })
        XCTAssertEqual(model.screen, .restoring)
        await model.restore()
        XCTAssertEqual(model.screen, .signedIn)
        XCTAssertFalse(model.message.isEmpty)
        XCTAssertNotNil(try store.vault().current)
        state.offline = false
        await model.restore()
        XCTAssertEqual(model.screen, .signedIn)
        XCTAssertEqual(model.serverName, "photos.example.test")
        XCTAssertTrue(model.message.isEmpty)
    }

    @MainActor
    func testColdLaunchAndForegroundValidationNeverReplaceLocalContent() async throws {
        let store = try MemorySessionStorage(credentials(expiry: .distantFuture))
        var completion: CheckedContinuation<Void, Error>?
        var sessions: [ObjectIdentifier] = []
        let model = SignInModel(
            store: store,
            validate: { session in
                sessions.append(ObjectIdentifier(session))
                try await withCheckedThrowingContinuation { completion = $0 }
            })
        let coldLaunch = Task { await model.restore() }
        while completion == nil { await Task.yield() }
        XCTAssertEqual(model.screen, .signedIn)
        completion?.resume()
        await coldLaunch.value
        completion = nil
        let foreground = Task { await model.restore() }
        while completion == nil { await Task.yield() }
        XCTAssertEqual(model.screen, .signedIn)
        XCTAssertEqual(sessions.count, 2)
        XCTAssertEqual(sessions.first, sessions.last)
        completion?.resume()
        await foreground.value
        XCTAssertTrue(model.message.isEmpty)
    }

}

extension SessionPersistenceTests {
    @MainActor
    func testForegroundNetworkFailurePreservesContentAndRetryClearsWarning() async throws {
        let store = try MemorySessionStorage(credentials(expiry: .distantFuture))
        let state = RenewalState()
        state.offline = false
        let model = SignInModel(
            store: store,
            validate: { _ in
                if state.offline { throw URLError(.notConnectedToInternet) }
            })
        await model.restore()
        state.offline = true
        await model.restore()
        XCTAssertEqual(model.screen, .signedIn)
        XCTAssertFalse(model.message.isEmpty)
        XCTAssertNotNil(try store.vault().current)
        state.offline = false
        await model.restore()
        XCTAssertEqual(model.screen, .signedIn)
        XCTAssertTrue(model.message.isEmpty)
    }

    @MainActor
    func testWarmValidationFailureKeepsLocalContentEvenIfKeychainIsTemporarilyLocked() async throws {
        let store = try MemorySessionStorage(credentials(expiry: .distantFuture))
        let state = RenewalState()
        state.offline = false
        let model = SignInModel(
            store: store,
            validate: { _ in
                if state.offline { throw URLError(.notConnectedToInternet) }
            })
        await model.restore()
        store.readFails = true
        state.offline = true
        await model.restore()
        XCTAssertEqual(model.screen, .signedIn)
        XCTAssertFalse(model.message.isEmpty)
    }

    @MainActor
    func testValidationCompletingAfterSignOutCannotRestoreContent() async throws {
        let store = try MemorySessionStorage(credentials(expiry: .distantFuture))
        var completion: CheckedContinuation<Void, Error>?
        let model = SignInModel(
            store: store,
            validate: { _ in try await withCheckedThrowingContinuation { completion = $0 } })
        let restore = Task { await model.restore() }
        while completion == nil { await Task.yield() }
        await model.signOut()
        completion?.resume()
        await restore.value
        XCTAssertEqual(model.screen, .welcome)
        XCTAssertNil(try store.vault().current)
    }

    @MainActor
    func testRevocationReturnsToWelcomeAndClearsSavedSession() async throws {
        let store = try MemorySessionStorage(credentials(expiry: .distantFuture))
        let model = SignInModel(store: store, validate: { _ in throw ClientError.signedOut })
        await model.restore()
        XCTAssertEqual(model.screen, .welcome)
        XCTAssertFalse(model.message.isEmpty)
        XCTAssertNil(try store.vault().current)
    }

    @MainActor
    func testLockedKeychainDoesNotPretendUserHasSignedOut() async throws {
        let store = try MemorySessionStorage(credentials(expiry: .distantFuture))
        store.readFails = true
        let model = SignInModel(store: store, validate: { _ in })
        await model.restore()
        XCTAssertEqual(model.screen, .recovery)
        store.readFails = false
        await model.restore()
        XCTAssertEqual(model.screen, .signedIn)
        store.writeFails = true
        await model.signOut()
        XCTAssertEqual(model.screen, .recovery)
        XCTAssertNotNil(try store.vault().current)
        XCTAssertTrue(model.message.contains("delete failed"))
    }

    @MainActor
    func testRefreshPersistenceFailureKeepsOldCredentialsForRetry() async throws {
        let saved = credentials()
        let store = try MemorySessionStorage(saved)
        store.writeFails = true
        let auth = AuthSession(credentials: saved, store: store) { previous in
            var result = previous
            result.accessToken = "renewed"
            result.expiresAt = .distantFuture
            return result
        }
        do {
            _ = try await auth.accessToken()
            XCTFail("Must report failure to persist the renewed session")
        } catch ClientError.invalid {}
        XCTAssertEqual(auth.credentials?.accessToken, "old-access")
        XCTAssertEqual(try store.vault().current?.accessToken, "old-access")
        store.writeFails = false
        let result = try await auth.accessToken()
        XCTAssertEqual(result, "renewed")
    }
}
