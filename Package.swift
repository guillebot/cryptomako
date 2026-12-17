// swift-tools-version: 5.10

import PackageDescription

let package = Package(
    name: "cryptomako",
    platforms: [
        .macOS(.v14),
    ],
    products: [
        .executable(name: "cryptomako", targets: ["CryptoMakoCLI"]),
        .library(name: "CryptoMakoVault", targets: ["CryptoMakoVault"]),
        .library(name: "CryptoMakoS3", targets: ["CryptoMakoS3"]),
        .library(name: "CryptoMakoShared", targets: ["CryptoMakoShared"]),
        .library(name: "CryptoMakoLogging", targets: ["CryptoMakoLogging"]),
    ],
    dependencies: [
        .package(url: "https://github.com/cryptomator/cryptolib-swift.git", .upToNextMinor(from: "1.1.0")),
        .package(url: "https://github.com/apple/swift-argument-parser.git", from: "1.5.0"),
    ],
    targets: [
        // Shared log-level switch (prefs key logLevel) and redaction; no dependencies.
        .target(
            name: "CryptoMakoLogging",
            swiftSettings: [
                .enableUpcomingFeature("StrictConcurrency"),
            ]
        ),
        .target(
            name: "CryptoMakoS3",
            dependencies: ["CryptoMakoLogging"],
            // Already warning-clean; fail the build if new noise lands here.
            swiftSettings: [
                .unsafeFlags(["-warnings-as-errors"]),
            ]
        ),
        .target(
            name: "CryptoMakoShared",
            dependencies: ["CryptoMakoLogging"],
            swiftSettings: [
                .enableUpcomingFeature("StrictConcurrency"),
            ]
        ),
        // Built here purely so `swift build` type-checks the extension; the
        // shipping appex is compiled from these same sources by Xcode.
        .target(
            name: "CryptoMakoFileProvider",
            dependencies: [
                "CryptoMakoVault",
                "CryptoMakoS3",
                "CryptoMakoShared",
            ]
        ),
        .target(
            name: "CryptoMakoVault",
            dependencies: [
                "CryptoMakoS3",
                "CryptoMakoShared",
                .product(name: "CryptomatorCryptoLib", package: "cryptolib-swift"),
            ],
            swiftSettings: [
                .enableUpcomingFeature("StrictConcurrency"),
            ]
        ),
        .executableTarget(
            name: "CryptoMakoCLI",
            dependencies: [
                "CryptoMakoVault",
                "CryptoMakoShared",
                .product(name: "ArgumentParser", package: "swift-argument-parser"),
            ]
        ),
        .testTarget(
            name: "CryptoMakoVaultTests",
            dependencies: [
                "CryptoMakoVault",
                "CryptoMakoS3",
                "CryptoMakoShared",
                "CryptoMakoLogging",
                // Working-set refresh mapping (metadata-only update rules).
                "CryptoMakoFileProvider",
            ]
        ),
    ]
)
