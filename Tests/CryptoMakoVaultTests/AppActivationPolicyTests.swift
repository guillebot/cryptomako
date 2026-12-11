import CryptoMakoShared
import XCTest

final class AppActivationPolicyTests: XCTestCase {
    private let statusBar = ActivationWindowState(isVisible: true, isMiniaturized: false, isUserFacing: false)
    private let mainVisible = ActivationWindowState(isVisible: true, isMiniaturized: false, isUserFacing: true)
    private let mainHidden = ActivationWindowState(isVisible: false, isMiniaturized: false, isUserFacing: true)
    private let mainMinimized = ActivationWindowState(isVisible: false, isMiniaturized: true, isUserFacing: true)
    private let sheet = ActivationWindowState(isVisible: true, isMiniaturized: false, isUserFacing: true, isSheet: true)

    private func decide(_ windows: [ActivationWindowState], hidden: Bool = false, awaiting: Bool = false,
                        current: AppActivationMode = .accessory) -> AppActivationMode {
        AppActivationPolicyDecision.policy(windows: windows, appIsHidden: hidden, awaitingWindow: awaiting, current: current)
    }

    func testNoWindowsIsMenuBarOnly() {
        XCTAssertEqual(decide([]), .accessory)
        XCTAssertEqual(decide([], current: .regular), .accessory)
    }

    func testStatusItemWindowAloneNeverCounts() {
        XCTAssertEqual(decide([statusBar]), .accessory)
    }

    func testVisibleMainWindowShowsInCmdTab() {
        XCTAssertEqual(decide([statusBar, mainVisible]), .regular)
    }

    func testClosedMainWindowReturnsToAccessory() {
        XCTAssertEqual(decide([statusBar, mainHidden], current: .regular), .accessory)
    }

    func testMinimizedWindowKeepsDockIcon() {
        XCTAssertEqual(decide([statusBar, mainMinimized]), .regular)
    }

    func testSheetAloneDoesNotCountButItsVisibleParentDoes() {
        XCTAssertEqual(decide([statusBar, sheet]), .accessory)
        XCTAssertEqual(decide([statusBar, mainVisible, sheet]), .regular)
    }

    func testSecondaryWindowKeepsRegularAfterMainCloses() {
        let about = ActivationWindowState(isVisible: true, isMiniaturized: false, isUserFacing: true)
        XCTAssertEqual(decide([statusBar, mainHidden, about], current: .regular), .regular)
    }

    func testHiddenAppKeepsCurrentMode() {
        XCTAssertEqual(decide([statusBar, mainHidden], hidden: true, current: .regular), .regular)
        XCTAssertEqual(decide([statusBar, mainHidden], hidden: true, current: .accessory), .accessory)
    }

    func testAwaitingWindowStaysRegularForDockReopen() {
        XCTAssertEqual(decide([statusBar], awaiting: true), .regular)
    }
}
