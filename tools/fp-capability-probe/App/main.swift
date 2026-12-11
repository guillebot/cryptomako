import FileProvider
import Foundation

// CMProbe host: add [NAME] | rename NAME | list | remove | phase N | mode M | signal | url | store
let args = Array(CommandLine.arguments.dropFirst())
/// Display name used for add/rename (identifier stays "probe"); default "CMProbe".
let probeName = (args.first == "add" || args.first == "rename") && args.count > 1 ? args[1] : "CMProbe"
let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier("probe"), displayName: probeName)

func run() async throws {
    switch args.first {
    case "add":
        try await NSFileProviderManager.add(domain)
        print("added")
    case "rename":
        // Re-add with the same identifier and a new displayName (no remove first).
        try await NSFileProviderManager.add(domain)
        print("re-added as \(probeName)")
        print(try await NSFileProviderManager(for: domain)!.getUserVisibleURL(for: .rootContainer).path)
    case "list":
        for d in try await NSFileProviderManager.domains() {
            print("\(d.identifier.rawValue)\t\(d.displayName)\tdisconnected=\(d.isDisconnected)")
        }
    case "remove":
        try await NSFileProviderManager.remove(domain)
        print("removed")
    case "phase":
        ProbeControl.write("phase", args[1]); print("phase=\(args[1])")
        try await NSFileProviderManager(for: domain)?.signalEnumerator(for: .workingSet); print("signalled")
    case "mode":
        ProbeControl.write("mode", args[1]); print("mode=\(args[1])")
    case "signal":
        try await NSFileProviderManager(for: domain)?.signalEnumerator(for: .workingSet); print("signalled")
    case "store":
        print(ProbeControl.dir?.appendingPathComponent("store").path ?? "no group container")
    case "url":
        print(try await NSFileProviderManager(for: domain)!.getUserVisibleURL(for: .rootContainer).path)
    default:
        print("usage: add [NAME]|rename NAME|list|remove|phase N|mode M|signal|url|store")
    }
}

Task {
    do { try await run() } catch { print("error: \(error)") }
    exit(0)
}
dispatchMain()
