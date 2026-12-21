import AuthenticationServices
import UIKit

@MainActor
final class PasskeyBrowser: NSObject, ASWebAuthenticationPresentationContextProviding {
    private let window: UIWindow
    private var session: ASWebAuthenticationSession?
    private var pending: CheckedContinuation<URL, Error>?

    private init(window: UIWindow) { self.window = window }

    func presentationAnchor(for session: ASWebAuthenticationSession) -> ASPresentationAnchor { window }

    static func open(_ url: URL) async throws -> URL {
        guard
            let window = UIApplication.shared.connectedScenes.compactMap({ $0 as? UIWindowScene })
                .first(where: { $0.activationState == .foregroundActive })?.keyWindow
        else { throw ClientError.invalid("Return to Nephos and scan the code again.") }
        return try await PasskeyBrowser(window: window).present(url)
    }

    private func present(_ url: URL) async throws -> URL {
        try await withTaskCancellationHandler {
            try Task.checkCancellation()
            return try await withCheckedThrowingContinuation { continuation in
                pending = continuation
                let browser = ASWebAuthenticationSession(
                    url: url, callbackURLScheme: "nephos"
                ) { [weak self] callback, error in
                    let cancelled = (error as? ASWebAuthenticationSessionError)?.code == .canceledLogin
                    Task { @MainActor in
                        self?.finish(callback, cancelled: cancelled)
                    }
                }
                session = browser
                browser.presentationContextProvider = self
                browser.prefersEphemeralWebBrowserSession = true
                if !browser.start() { finish(nil, cancelled: false) }
            }
        } onCancel: {
            Task { @MainActor in
                self.session?.cancel()
                self.finish(nil, cancelled: true)
            }
        }
    }

    private func finish(_ callback: URL?, cancelled: Bool) {
        defer {
            pending = nil
            session = nil
        }
        if cancelled {
            pending?.resume(throwing: CancellationError())
        } else if let callback {
            pending?.resume(returning: callback)
        } else {
            pending?.resume(throwing: QREnrollmentError.invalidCallback)
        }
    }
}
