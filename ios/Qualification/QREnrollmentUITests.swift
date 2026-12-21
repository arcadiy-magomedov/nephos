import XCTest

final class QREnrollmentUITests: XCTestCase {
    private func app(screen: String) -> XCUIApplication {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "app.nephos.ui-qualification")
        app.launchEnvironment = ["NEPHOS_UI_SCREEN": screen]
        return app
    }
    func testNativePasskeyBootstrapAndLegacySessionRemoval() {
        let app = app(screen: "qr-native-checks")
        app.launch()
        XCTAssertTrue(app.staticTexts["QR native checks passed"].waitForExistence(timeout: 30), app.debugDescription)
    }
    func testRealImageEnrollmentAndPKCE() {
        let app = app(screen: "qr-image-contract")
        app.launch()
        XCTAssertTrue(
            app.staticTexts["Enrollment image and PKCE passed"].waitForExistence(timeout: 30),
            "QR_STAGE=image-contract")
    }
    func testPasskeyFixture() throws {
        let origin = try XCTUnwrap(ProcessInfo.processInfo.environment["NEPHOS_PASSKEY_FIXTURE"])
        let app = app(screen: "passkey-fixture")
        app.launchEnvironment["NEPHOS_PASSKEY_FIXTURE"] = origin
        app.launch()
        let result = app.staticTexts.matching(
            NSPredicate(format: "label == 'Passkey fixture passed' OR label BEGINSWITH 'QR_STAGE='")
        ).firstMatch
        guard result.waitForExistence(timeout: 240) else { return XCTFail("QR_STAGE=timeout") }
        if result.label != "Passkey fixture passed" { XCTFail(result.label) }
    }
    func testPrimaryLoginHasCameraAndPhotosWithoutManualDiscoveryOrPIN() {
        let app = app(screen: "onboarding-flow")
        app.launch()
        XCTAssertTrue(app.buttons["onboarding.scanQR"].waitForExistence(timeout: 20), app.debugDescription)
        XCTAssertTrue(app.buttons["onboarding.importQR"].exists)
        XCTAssertFalse(app.textFields["onboarding.serverURL"].exists)
        XCTAssertFalse(app.textFields["onboarding.email"].exists)
        XCTAssertFalse(app.textFields["onboarding.pin"].exists)
        app.buttons["onboarding.scanQR"].tap()
        if app.alerts.buttons["Don’t Allow"].waitForExistence(timeout: 5) { app.alerts.buttons["Don’t Allow"].tap() }
        XCTAssertTrue(
            app.descendants(matching: .any).matching(identifier: "onboarding.qrError").firstMatch
                .waitForExistence(timeout: 10), app.debugDescription)
        XCTAssertTrue(app.buttons["onboarding.importQR"].waitForExistence(timeout: 10))
    }
    func testInvalidQRCanRetryAndImport() {
        let app = app(screen: "invalid-qr")
        app.launch()
        XCTAssertTrue(app.staticTexts["Couldn't sign in"].waitForExistence(timeout: 20))
        XCTAssertTrue(app.buttons["Scan again"].isHittable)
        XCTAssertTrue(app.buttons["onboarding.importQR"].isHittable)
    }

    func testLightAndDarkLandingSupportLargestDynamicTypeAndLandscape() throws {
        XCUIDevice.shared.orientation = .portrait
        defer { XCUIDevice.shared.orientation = .portrait }
        for theme in ["light", "dark"] {
            let app = app(screen: "onboarding-flow")
            app.launchEnvironment["NEPHOS_UI_THEME"] = theme
            app.launchArguments = ["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"]
            app.launch()
            XCTAssertTrue(app.staticTexts["Nephos"].waitForExistence(timeout: 20))
            scrollToPhotoPicker(in: app)
            XCTAssertTrue(app.buttons["onboarding.scanQR"].isHittable)
            XCTAssertTrue(app.buttons["onboarding.importQR"].isHittable)
            let portrait = XCTAttachment(screenshot: app.screenshot())
            portrait.name = "sign-in-\(theme)-large-text"
            portrait.lifetime = .keepAlways
            add(portrait)
            XCUIDevice.shared.orientation = .landscapeLeft
            let landscape = XCTNSPredicateExpectation(
                predicate: NSPredicate { _, _ in app.frame.width > app.frame.height }, object: app)
            wait(for: [landscape], timeout: 10)
            scrollToPhotoPicker(in: app)
            let rotated = XCTAttachment(screenshot: app.screenshot())
            rotated.name = "sign-in-\(theme)-large-text-landscape"
            rotated.lifetime = .keepAlways
            add(rotated)
            XCUIDevice.shared.orientation = .portrait
            app.terminate()
        }
    }
    private func scrollToPhotoPicker(in app: XCUIApplication) {
        let picker = app.buttons["onboarding.importQR"]
        for _ in 0..<5 {
            if picker.isHittable { break }
            app.scrollViews.firstMatch.swipeUp()
        }
        XCTAssertTrue(picker.isHittable, app.debugDescription)
    }
}
