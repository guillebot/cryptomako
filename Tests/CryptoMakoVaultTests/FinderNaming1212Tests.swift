import XCTest
@testable import CryptoMakoShared

/// 1.2.12 Finder naming: the domain displayName is the vault name (or the custom
/// "Name in Finder") without a "CryptoMako - " prefix, and never empty or a bare
/// "CryptoMako". Imported vaults follow the same rule next to a legacy vault.
final class FinderNaming1212Tests: XCTestCase {
    private func settings() -> VaultSettings {
        var s = VaultSettings()
        s.storageMode = .s3
        s.endpoint = "https://s3.example.invalid"
        s.bucket = "test-bucket"
        return s
    }

    func testPrefixIsStripped() {
        XCTAssertEqual(VaultFinderName.strippingAppPrefix("CryptoMako - vault"), "vault")
        XCTAssertEqual(VaultFinderName.strippingAppPrefix("CryptoMako - CryptoMako - sch-backup"), "sch-backup")
        XCTAssertEqual(VaultFinderName.strippingAppPrefix("cryptomako-Optimum"), "Optimum")
        XCTAssertEqual(VaultFinderName.strippingAppPrefix("kapps1"), "kapps1")
        XCTAssertEqual(VaultFinderName.defaultFinderName(forVaultName: "CryptoMako - Optimum"), "Optimum")
        XCTAssertEqual(VaultFinderName.storedFinderName("CryptoMako - Work"), "Work")
        XCTAssertEqual(VaultFinderName.effectiveFinderName(custom: "CryptoMako - Photos", vaultName: "x"), "Photos")
    }

    func testNeverBareAppNameOrEmpty() {
        for (custom, name) in [(nil, "CryptoMako"), ("CryptoMako", "CryptoMako"), ("CryptoMako - ", "CryptoMako"),
                               ("CryptoMako - CryptoMako", "kapps1"), (nil, ""), ("  ", "CryptoMako - CryptoMako")] as [(String?, String)] {
            let shown = VaultFinderName.effectiveFinderName(custom: custom, vaultName: name)
            XCTAssertFalse(shown.isEmpty, "\(String(describing: custom)) / \(name)")
            XCTAssertFalse(VaultFinderName.isBareAppName(shown), "\(String(describing: custom)) / \(name) -> \(shown)")
        }
        XCTAssertEqual(VaultFinderName.effectiveFinderName(custom: "CryptoMako - CryptoMako", vaultName: "kapps1"), "kapps1")
    }

    func testSidebarNote() {
        XCTAssertEqual(VaultFinderName.sidebarName(forDisplayName: "kapps1"), "CryptoMako - kapps1")
        let help = VaultFieldLabels.finderNameHelp(vaultName: "kapps1")
        XCTAssertTrue(help.contains("“CryptoMako - kapps1”"))
        XCTAssertTrue(help.contains("“CryptoMako”"))
        XCTAssertTrue(help.contains(".noindex"))
    }

    /// Stored profiles from 1.2.6–1.2.11 with a prefixed custom name load without it.
    func testStoredPrefixedCustomNameLoadsStripped() throws {
        let p = VaultProfile(name: "vault", settings: settings(), finderName: "CryptoMako - TruenasVault")
        XCTAssertEqual(p.finderName, "TruenasVault")
        XCTAssertEqual(p.effectiveFinderName, "TruenasVault")
    }

    /// Import of a legacy source named "CryptoMako" (custom Finder name "CryptoMako")
    /// into a Mac that already has a legacy vault: the new profile is non-legacy and
    /// its displayName is the vault name, never "CryptoMako".
    func testImportedLegacySourceNextToLegacyProfileGetsVaultName() {
        let legacy = VaultProfile(id: "legacy", name: "truenas-vault", settings: settings(),
                                  domainIdentifier: "cryptomako.LEGACY", usesLegacyStorage: true)
        let source = VaultProfile(name: "kapps1", settings: settings(), usesLegacyStorage: true, finderName: "CryptoMako")
        let payload = VaultExportPayload(profile: source, s3SecretKey: "TEST-SECRET-NOT-REAL", vaultPassword: "dummy-vault-password")
        let plan = VaultImportPlanner.plan(payload, existing: [legacy], newID: "NEW")
        XCTAssertFalse(plan.profile.usesLegacyStorage)
        XCTAssertNil(plan.profile.domainIdentifier)
        XCTAssertNil(plan.profile.finderName)
        XCTAssertEqual(plan.profile.name, "kapps1")
        XCTAssertEqual(plan.profile.effectiveFinderName, "kapps1")
        XCTAssertEqual(legacy.domainIdentifier, "cryptomako.LEGACY")
    }

    func testImportedSourceNamedCryptoMakoShowsVault() {
        let legacy = VaultProfile(id: "legacy", name: "truenas-vault", settings: settings(), usesLegacyStorage: true)
        let payload = VaultExportPayload(
            profile: VaultProfile(name: "CryptoMako", settings: settings(), usesLegacyStorage: true),
            s3SecretKey: "TEST-SECRET-NOT-REAL", vaultPassword: "dummy-vault-password"
        )
        let plan = VaultImportPlanner.plan(payload, existing: [legacy], newID: "NEW")
        XCTAssertEqual(plan.profile.effectiveFinderName, "Vault")
    }

    /// Source carried the old prefixed default as its custom Finder name.
    func testImportedPrefixedFinderNameIsStrippedAndUnique() {
        let existing = VaultProfile(id: "a", name: "kapps1", settings: settings(), finderName: "kapps1")
        let payload = VaultExportPayload(
            profile: VaultProfile(name: "other", settings: settings(), finderName: "CryptoMako - kapps1"),
            s3SecretKey: "", vaultPassword: ""
        )
        let plan = VaultImportPlanner.plan(payload, existing: [existing], newID: "NEW")
        XCTAssertEqual(plan.profile.finderName, "kapps1 2")
        XCTAssertEqual(plan.profile.effectiveFinderName, "kapps1 2")
    }

    /// Renaming the vault in the app changes the displayName it registers, so the
    /// next re-add (rename or unlock) renames the Finder location in place.
    func testRenameChangesDisplayNameUnlessCustomNameSet() {
        var p = VaultProfile(name: "CryptoMako", settings: settings())
        XCTAssertEqual(p.effectiveFinderName, "Vault")
        p.name = "kapps1"
        XCTAssertEqual(p.effectiveFinderName, "kapps1")
        p.finderName = "Optimum"
        p.name = "renamed"
        XCTAssertEqual(p.effectiveFinderName, "Optimum")
    }
}
