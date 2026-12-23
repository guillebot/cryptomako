import Foundation
import os

/// Runs an async operation with a hard wall-clock deadline that returns immediately when
/// the deadline expires, even if `operation` ignores Swift task cancellation (for example,
/// an XPC call such as `NSFileProviderManager.waitForStabilization()`).
///
/// Unlike `withTaskGroup`, which always waits for every child task to finish before
/// returning, this resumes the caller's continuation as soon as either `operation`
/// completes or the deadline elapses. The operation's task is still cancelled on timeout
/// so cooperative work can stop early.
public enum AsyncTimeout {
    private struct State: Sendable {
        var done = false
        var workTask: Task<Void, Never>?
        var timerTask: Task<Void, Never>?
    }

    /// Runs `operation` with a `seconds` deadline.
    /// Returns `true` if `operation` finished before the deadline, or `false` if it timed out.
    public static func run(
        seconds: TimeInterval,
        operation: @escaping @Sendable () async -> Void
    ) async -> Bool {
        let clampedSeconds = max(0, seconds)
        let state = OSAllocatedUnfairLock(initialState: State())
        return await withCheckedContinuation { continuation in
            let workTask = Task {
                await operation()
                let result: (won: Bool, timer: Task<Void, Never>?) = state.withLock { s in
                    guard !s.done else { return (false, nil) }
                    s.done = true
                    let timer = s.timerTask
                    s.workTask = nil
                    s.timerTask = nil
                    return (true, timer)
                }
                if result.won {
                    result.timer?.cancel()
                    continuation.resume(returning: true)
                }
            }
            let timerTask = Task {
                if clampedSeconds > 0 {
                    try? await Task.sleep(for: .seconds(clampedSeconds))
                }
                let result: (won: Bool, work: Task<Void, Never>?) = state.withLock { s in
                    guard !s.done else { return (false, nil) }
                    s.done = true
                    let work = s.workTask
                    s.workTask = nil
                    s.timerTask = nil
                    return (true, work)
                }
                if result.won {
                    result.work?.cancel()
                    continuation.resume(returning: false)
                }
            }
            let tasksToCancel: (Task<Void, Never>?, Task<Void, Never>?) = state.withLock { s in
                if s.done {
                    return (workTask, timerTask)
                }
                s.workTask = workTask
                s.timerTask = timerTask
                return (nil, nil)
            }
            tasksToCancel.0?.cancel()
            tasksToCancel.1?.cancel()
        }
    }
}
