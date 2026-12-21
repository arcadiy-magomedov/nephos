import SwiftUI

@main
struct NephosApp: App {
    @UIApplicationDelegateAdaptor(UploadAppDelegate.self) private var appDelegate
    @State private var model = SignInModel(browser: { try await PasskeyBrowser.open($0) })

    var body: some Scene {
        WindowGroup { AppRootView(model: model) }
    }
}
