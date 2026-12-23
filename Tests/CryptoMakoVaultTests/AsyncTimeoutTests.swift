import CryptoMakoShared
import Foundation
import XCTest

final class AsyncTimeoutTests: XCTestCase {
    func testReturnsTrueWhenOperationCompletesBeforeDeadline() async {
        let start = Date()
        let completed = await AsyncTimeout.run(seconds: 2.0) {
            try? await Task.sleep(for: .milliseconds(20))
        }
        let elapsed = Date().timeIntervalSince(start)
        XCTAssertTrue(completed)
        XCTAssertLessThan(elapsed, 1.0, "Completed operation should return immediately without waiting for the timer")
    }

    func testReturnsFalsePromptlyWhenOperationIgnoresCancellation() async {
        let start = Date()
        let completed = await AsyncTimeout.run(seconds: 0.1) {
            // Simulate a non-cancellable XPC call (like NSFileProviderManager.waitForStabilization)
            // that ignores Swift task cancellation and blocks much longer than the timeout.
            await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
                DispatchQueue.global().asyncAfter(deadline: .now() + 5.0) {
                    cont.resume()
                }
            }
        }
        let elapsed = Date().timeIntervalSince(start)
        XCTAssertFalse(completed)
        XCTAssertLessThan(elapsed, 1.0, "Timeout must not wait for a non-cancellable operation to finish")
    }

    func testReturnsFalsePromptlyWhenOperationNeverResumes() async {
        let start = Date()
        let completed = await AsyncTimeout.run(seconds: 0.1) {
            await withUnsafeContinuation { (_: UnsafeContinuation<Void, Never>) in
                // Intentionally never resumed (simulates a permanently wedged XPC reply).
            }
        }
        let elapsed = Date().timeIntervalSince(start)
        XCTAssertFalse(completed)
        XCTAssertLessThan(elapsed, 1.0)
    }
}
