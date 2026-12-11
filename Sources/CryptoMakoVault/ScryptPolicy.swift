import Foundation

/// Bounds on the scrypt parameters read from `masterkey.cryptomator`.
///
/// The file lives in the bucket, so its cost parameters are untrusted input. A
/// huge N or r makes unlock allocate gigabytes (128 * r * N bytes) and hang.
/// Shared limits with the Windows, Linux, and iOS clients: N <= 2^20, r <= 16.
/// Cryptomator's own default is N = 2^15, r = 8.
public enum ScryptPolicy {
    public static let maxCostParam = 1 << 20
    public static let maxBlockSize = 16

    /// Throws `VaultError.unsafeKeyDerivation` unless N is a power of two in
    /// 2...2^20 and r is in 1...16.
    public static func check(costParam: Int, blockSize: Int) throws {
        guard costParam > 1, costParam & (costParam - 1) == 0 else {
            throw VaultError.unsafeKeyDerivation("scryptCostParam \(costParam) is not a power of two above 1")
        }
        guard costParam <= maxCostParam else {
            throw VaultError.unsafeKeyDerivation("scryptCostParam \(costParam) is above the limit \(maxCostParam)")
        }
        guard blockSize >= 1, blockSize <= maxBlockSize else {
            throw VaultError.unsafeKeyDerivation("scryptBlockSize \(blockSize) is outside 1...\(maxBlockSize)")
        }
    }

    private struct Params: Decodable {
        var scryptCostParam: Int
        var scryptBlockSize: Int
    }

    /// Checks the parameters inside raw `masterkey.cryptomator` JSON before any
    /// key derivation runs. Unparseable files fail as `unlockFailed`.
    public static func check(masterkeyFileData data: Data) throws {
        guard let params = try? JSONDecoder().decode(Params.self, from: data) else {
            throw VaultError.unlockFailed
        }
        try check(costParam: params.scryptCostParam, blockSize: params.scryptBlockSize)
    }
}
