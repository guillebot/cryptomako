import Foundation

/// Pure, testable pieces of the "Add SMB share" flow (no NetFS / AppKit / Network.framework).
/// The app target wires these to NetFS, NWConnection and NSWorkspace.

/// A validated smb:// target for the add flow.
public struct SMBAddTarget: Equatable, Sendable {
    public let normalized: String
    public let host: String
    public let port: Int?
    public let share: String

    /// TCP port used for the reachability preflight (explicit URL port, else 445).
    public var probePort: Int { port ?? 445 }

    public static func parse(_ raw: String) throws -> SMBAddTarget {
        let normalized = try SMBSourceURL.normalize(raw)
        guard let url = URL(string: normalized), let host = url.host, !host.isEmpty else {
            throw SMBSourceURL.ParseError.missingHost
        }
        guard let share = SMBSourceURL.shareName(from: normalized), !share.isEmpty else {
            throw SMBSourceURL.ParseError.missingShare
        }
        if let port = url.port, !(1...65535).contains(port) {
            throw SMBSourceURL.ParseError.notSMB
        }
        return SMBAddTarget(normalized: normalized, host: host, port: url.port, share: share)
    }
}

/// Result of the quick TCP reachability check before mounting.
public enum SMBPreflightOutcome: Equatable, Sendable {
    case reachable
    /// Could not decide (for example Local Network privacy not granted yet). Mounting continues.
    case inconclusive
    case refused
    case noRoute
    case nameNotResolved
    case timedOut
    case failed(Int32)
}

public enum SMBPreflight {
    /// Short budget for the TCP check (seconds).
    public static let defaultTimeout: TimeInterval = 4

    /// Classify a failed TCP connect.
    /// - Parameters:
    ///   - posixErrno: POSIX errno from the connection error, if any.
    ///   - dnsFailed: The host name could not be resolved.
    ///   - localNetworkDenied: macOS Local Network privacy blocked the probe (not a server problem).
    ///   - timedOut: The probe hit its deadline without a verdict.
    public static func classify(
        posixErrno: Int32?,
        dnsFailed: Bool = false,
        localNetworkDenied: Bool = false,
        timedOut: Bool = false
    ) -> SMBPreflightOutcome {
        if localNetworkDenied { return .inconclusive }
        if dnsFailed { return .nameNotResolved }
        if let posixErrno {
            switch posixErrno {
            case ECONNREFUSED: return .refused
            case EHOSTUNREACH, ENETUNREACH, EHOSTDOWN, ENETDOWN: return .noRoute
            case ETIMEDOUT: return .timedOut
            case EPERM, EACCES: return .inconclusive
            default: return .failed(posixErrno)
            }
        }
        if timedOut { return .timedOut }
        return .inconclusive
    }

    /// Whether mounting may continue after this outcome.
    public static func allowsMount(_ outcome: SMBPreflightOutcome) -> Bool {
        switch outcome {
        case .reachable, .inconclusive: return true
        default: return false
        }
    }

    /// User-facing message for a blocking outcome (nil when mounting may continue).
    public static func failureMessage(_ outcome: SMBPreflightOutcome, host: String, port: Int) -> String? {
        let lead = "Can't reach \(host) on port \(port)"
        let tail = "Check the server name or IP address, that the server is on and on this network, and that SMB file sharing is enabled. Nothing was added."
        switch outcome {
        case .reachable, .inconclusive:
            return nil
        case .refused:
            return "\(lead): the connection was refused. \(tail)"
        case .noRoute:
            return "\(lead): no route to the server. \(tail)"
        case .nameNotResolved:
            return "\(lead): the server name could not be found. \(tail)"
        case .timedOut:
            return "\(lead): no answer within \(Int(defaultTimeout)) seconds. \(tail)"
        case .failed(let code):
            return "\(lead) (error \(code)). \(tail)"
        }
    }
}

/// How a NetFS mount failure should be handled by the add flow.
public enum SMBMountFailureKind: Equatable, Sendable {
    /// Credentials are needed that we do not have: macOS Connect to Server may help.
    case needsSystemConnectUI
    case authFailed
    case shareNotFound
    case unreachable
    case notSupported
    case cancelled
    case other
}

public enum SMBNetFSStatus {
    // NetFS / NetAuth error codes (NetFS.framework headers).
    public static let netAuthNoSharesAvailable: Int32 = -6003
    public static let netAuthGuestNotSupported: Int32 = -6004
    public static let userCanceled: Int32 = -128

    public static func classify(_ status: Int32, passwordProvided: Bool) -> SMBMountFailureKind {
        switch status {
        case ENOENT, netAuthNoSharesAvailable:
            return .shareNotFound
        case EAUTH, EACCES, -1, netAuthGuestNotSupported:
            return passwordProvided ? .authFailed : .needsSystemConnectUI
        case EPERM:
            // Often Local Network privacy for the app; Finder's Connect to Server is not affected.
            return .needsSystemConnectUI
        case ECONNREFUSED, EHOSTUNREACH, ENETUNREACH, EHOSTDOWN, ENETDOWN, ETIMEDOUT:
            return .unreachable
        case ENOTSUP, EPROTONOSUPPORT:
            return .notSupported
        case ECANCELED, userCanceled:
            return .cancelled
        default:
            return .other
        }
    }
}

/// Progress phases shown in the Add SMB sheet.
public enum SMBAddPhase: Equatable, Sendable {
    case checkingServer
    case mounting
    case waitingForSystemConnect(seconds: Int)

    public var label: String {
        switch self {
        case .checkingServer: return "Checking the server…"
        case .mounting: return "Mounting the share…"
        case .waitingForSystemConnect(let s):
            return "Waiting for macOS Connect to Server (up to \(s) s). Finish or cancel that dialog, or click Cancel here."
        }
    }
}

public enum SMBMountPoller {
    public struct TimedOut: Error, Equatable {}

    /// Poll until check() returns a mount, the timeout passes, or the task is cancelled.
    /// Cooperative: checks Task.isCancelled every round and sleeps with a cancellable sleep.
    public static func waitForMount<T: Sendable>(
        timeout: Duration,
        interval: Duration,
        check: @Sendable () async -> T?,
        sleep: @Sendable (Duration) async throws -> Void = { try await Task.sleep(for: $0) }
    ) async throws -> T {
        let rounds = max(1, Int((timeout / interval).rounded(.up)))
        for _ in 0..<rounds {
            try Task.checkCancellation()
            if let found = await check() { return found }
            try await sleep(interval)
        }
        try Task.checkCancellation()
        if let found = await check() { return found }
        throw TimedOut()
    }
}

/// Run blocking work on a background queue but give control back as soon as the task is cancelled.
/// Work that cannot be interrupted keeps running; its late result is ignored.
public enum SMBCancellable {
    public static func run<T: Sendable>(
        _ work: @escaping @Sendable () throws -> T
    ) async throws -> T {
        let gate = ResumeGate<T>()
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<T, Error>) in
                guard gate.install(cont) else { return }
                DispatchQueue.global(qos: .userInitiated).async {
                    gate.resume(Result { try work() })
                }
            }
        } onCancel: {
            gate.resume(.failure(CancellationError()))
        }
    }

    private final class ResumeGate<T: Sendable>: @unchecked Sendable {
        private let lock = NSLock()
        private var continuation: CheckedContinuation<T, Error>?
        private var finished = false

        /// Returns false if already cancelled (continuation resumed immediately).
        func install(_ cont: CheckedContinuation<T, Error>) -> Bool {
            lock.lock()
            if finished {
                lock.unlock()
                cont.resume(throwing: CancellationError())
                return false
            }
            continuation = cont
            lock.unlock()
            return true
        }

        func resume(_ result: Result<T, Error>) {
            lock.lock()
            if finished {
                lock.unlock()
                return
            }
            finished = true
            let cont = continuation
            continuation = nil
            lock.unlock()
            cont?.resume(with: result)
        }
    }
}

public enum SMBAddFlowError: Error, LocalizedError, Equatable {
    case preflightFailed(String)

    public var errorDescription: String? {
        switch self {
        case .preflightFailed(let s): return s
        }
    }
}

/// preflight → mount → commit. Commit (persist) runs only after a successful mount and never after cancellation.
public enum SMBAddFlow {
    @MainActor
    public static func run<Mounted: Sendable>(
        target: SMBAddTarget,
        onPhase: @MainActor (SMBAddPhase) -> Void = { _ in },
        preflight: @escaping @Sendable (SMBAddTarget) async -> SMBPreflightOutcome,
        mount: @escaping @Sendable (SMBAddTarget) async throws -> Mounted,
        commit: @MainActor (Mounted) throws -> Bool
    ) async throws -> Bool {
        onPhase(.checkingServer)
        let outcome = await preflight(target)
        try Task.checkCancellation()
        if let message = SMBPreflight.failureMessage(outcome, host: target.host, port: target.probePort) {
            throw SMBAddFlowError.preflightFailed(message)
        }
        onPhase(.mounting)
        let mounted = try await mount(target)
        try Task.checkCancellation()
        return try commit(mounted)
    }
}
