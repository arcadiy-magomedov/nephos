import Foundation

enum QREnrollmentError: String, LocalizedError {
    case invalidQR, invalidCallback

    var errorDescription: String? {
        switch self {
        case .invalidQR: "Scan a Nephos passkey setup or server QR code."
        case .invalidCallback: "Sign-in was not completed. If you created a passkey, scan the server QR code."
        }
    }
}

struct EnrollmentQR: Sendable {
    let server: URL
    let enrollment: URL?

    private init(server: URL, enrollment: URL?) {
        self.server = server
        self.enrollment = enrollment
    }

    static func parse(_ raw: String) throws -> Self {
        guard raw.utf8.count <= 4096,
            let fields = try? JSONSerialization.jsonObject(with: Data(raw.utf8)) as? [String: Any],
            Set(fields.keys).isSubset(of: ["version", "server", "enrollment"]),
            let keys = try? NSRegularExpression(pattern: "\"(?:[^\"\\\\]|\\\\.)*\"\\s*:"),
            keys.numberOfMatches(in: raw, range: NSRange(raw.startIndex..., in: raw)) == fields.count,
            fields["version"] as? Int == 2, let origin = fields["server"] as? String,
            let server = URL(string: origin, encodingInvalidCharacters: false), validServer(server, origin: origin)
        else { throw QREnrollmentError.invalidQR }
        guard let field = fields["enrollment"] else { return Self(server: server, enrollment: nil) }
        guard let link = field as? String,
            link.hasPrefix(origin + "/realms/nephos/login-actions/action-token?"),
            let url = URL(string: link, encodingInvalidCharacters: false), url.absoluteString == link,
            let parts = URLComponents(url: url, resolvingAgainstBaseURL: false), parts.fragment == nil,
            let items = parts.queryItems, items.count == 2,
            items.contains(URLQueryItem(name: "client_id", value: "nephos-ios")),
            let key = items.first(where: { $0.name == "key" })?.value, !key.isEmpty,
            key.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "-_.".contains($0)) })
        else { throw QREnrollmentError.invalidQR }
        return Self(server: server, enrollment: url)
    }

    private static func validServer(_ server: URL, origin: String) -> Bool {
        #if DEBUG && UI_QUALIFICATION && targetEnvironment(simulator)
            if let port = server.port, (1...65535).contains(port), origin == "https://localhost:\(port)",
                origin == ProcessInfo.processInfo.environment["NEPHOS_PASSKEY_FIXTURE"]
            {
                return true
            }
        #endif
        guard let host = server.host, origin == "https://\(host)", host == host.lowercased(),
            host.utf8.count <= 253
        else { return false }
        let labels = host.split(separator: ".", omittingEmptySubsequences: false)
        return labels.count >= 2 && labels.last?.allSatisfy(\.isLetter) == true
            && labels.allSatisfy {
                (1...63).contains($0.utf8.count) && !$0.hasPrefix("-") && !$0.hasSuffix("-")
                    && $0.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") }
            }
    }
}

struct Credentials: Codable, Sendable {
    let connection: Connection
    let subject: String
    let nonce: String
    var accessToken: String
    var refreshToken: String?
    var expiresAt: Date
    let deviceKey: Data
    let deviceThumbprint: String

    func proofKey() throws -> DPoPKey {
        let key = DPoPKey(signingKey: DeviceSigningKey(persisted: deviceKey))
        guard try key.thumbprint == deviceThumbprint else {
            throw ClientError.invalid("The saved device key does not match this session.")
        }
        return key
    }
}

struct EnrollmentVault: Codable, Sendable {
    var installationID = UUID()
    var current: Credentials?

    var activeAccount: String? {
        current.map { AccountIdentity.key(connection: $0.connection, subject: $0.subject) }
    }

    mutating func save(_ credentials: Credentials) { current = credentials }
}
