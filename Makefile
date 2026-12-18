.PHONY: build test ci security sbom clean icon run

build:
	swift build -c release

test:
	swift test --parallel

ci: build test

security:
	chmod +x scripts/security-scan.sh
	./scripts/security-scan.sh

icon:
	chmod +x scripts/export-icon.sh
	./scripts/export-icon.sh

run:
	# The app is built by Xcode from project.yml (it is not a SwiftPM target).
	xcodegen generate
	xcodebuild -project CryptoMako.xcodeproj -scheme CryptoMako -configuration Debug -derivedDataPath .build/xcode-run build
	open .build/xcode-run/Build/Products/Debug/CryptoMako.app

sbom:
	@mkdir -p .build
	syft dir:. -o cyclonedx-json > .build/sbom.cyclonedx.json
	@echo "wrote .build/sbom.cyclonedx.json"

clean:
	swift package clean
	rm -rf .build
