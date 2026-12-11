import CryptoMakoS3
import CryptoMakoShared
import CryptoMakoVault
import Foundation

/// Add Vault sheet helpers: look at the bucket/prefix and create a new vault there.
enum VaultCreation {
    enum ProbeState: Equatable {
        case unknown
        case checking
        case existingVault
        case empty
        case partial([String])
        case failed(String)
    }

    static func makeStore(settings: VaultSettings, secretKey: String) throws -> (S3ObjectStore, VaultLocation) {
        guard settings.isComplete, let endpoint = URL(string: settings.endpoint) else {
            throw NSError(domain: "CryptoMako", code: 20, userInfo: [NSLocalizedDescriptionKey: settings.s3EndpointProblem ?? "Fill in the endpoint, bucket and access key."])
        }
        let netPrefs = AppPreferences.load()
        let proxyPassword = try? CredentialStore.readSharedOrLocal(account: AppIdentifiers.proxyPasswordAccount)
        let store = try S3ObjectStore(
            settings: S3Settings(
                endpoint: endpoint,
                region: settings.region,
                bucket: settings.bucket,
                accessKey: settings.accessKey,
                secretKey: secretKey,
                pathStyle: true
            ),
            configureSession: { netPrefs.applyProxy(to: $0, password: proxyPassword) }
        )
        let location = VaultLocation(
            endpoint: endpoint,
            region: settings.region,
            bucket: settings.bucket,
            prefix: settings.prefix,
            accessKey: settings.accessKey
        )
        return (store, location)
    }

    static func probe(settings: VaultSettings, secretKey: String) async -> ProbeState {
        do {
            let (store, location) = try makeStore(settings: settings, secretKey: secretKey)
            defer { Task { try? await store.shutdown() } }
            switch try await VaultCreator.probe(store: store, location: location) {
            case .empty: return .empty
            case .existingVault: return .existingVault
            case .partialVault(let keys): return .partial(keys)
            }
        } catch {
            return .failed(S3ErrorExplainer.humanReadable(error, bucket: settings.bucket))
        }
    }

    /// Creates the vault on S3 (refuses if anything is there) and returns its jti.
    static func create(settings: VaultSettings, secretKey: String, password: String) async throws -> String? {
        let (store, location) = try makeStore(settings: settings, secretKey: secretKey)
        defer { Task { try? await store.shutdown() } }
        do {
            let session = try await VaultCreator.create(store: store, location: location, passphrase: password)
            return session.config.jti
        } catch let error as VaultCreator.CreateError {
            throw error
        } catch {
            // Raw S3 failures (e.g. 403 AccessDenied XML) become a plain sentence.
            throw NSError(domain: "CryptoMako", code: 21, userInfo: [
                NSLocalizedDescriptionKey: S3ErrorExplainer.humanReadable(error, bucket: settings.bucket),
            ])
        }
    }
}
