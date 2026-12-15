import AppKit

/// The footprint probe's profile keeps everything to itself: a private
/// directory under TMPDIR, preferences and keys in memory, no Secure Enclave
/// and a pasteboard of its own.
func verifyProbeProfile(_ workspace: URL) throws {
    let profile = try Profile.probe(environment: ["TMPDIR": workspace.path])
    try expect(profile.probe && profile.enclave == nil)
    try expect(profile.directory.deletingLastPathComponent().standardizedFileURL == workspace.standardizedFileURL)
    let mode = try FileManager.default.attributesOfItem(atPath: profile.directory.path)[.posixPermissions] as? Int
    try expect(mode == 0o700)
    try expect(profile.pasteboard.name != .general)
    // The agent socket must fit in sockaddr_un (104 bytes) under a CI checkout's build directory.
    try expect(profile.directory.lastPathComponent.count <= 11)

    let preferences = profile.preferences
    try expect(preferences.device == "Mac" && preferences.integer(.shortcut) == nil && !preferences.bool(.paused))
    preferences.set(true, .paused)
    preferences.set(3, .shortcut)
    try expect(preferences.bool(.paused) && preferences.integer(.shortcut) == 3)
    preferences.set(nil, .paused)
    try expect(!preferences.bool(.paused))

    let keys = profile.keys
    try keys.add(.cloud, "one", nil)
    do {
        try keys.add(.cloud, "two", nil)
        throw Failure("Added a Keychain item twice")
    } catch let error as Failure where error.errorDescription?.hasPrefix("Keychain") == true {}
    try expect(try keys.read(.cloud) == "one")
    try keys.delete(.cloud)
    try keys.delete(.cloud)
    try expect(try keys.read(.cloud) == nil)
}

/// The production app keeps its data directory and Keychain service; any
/// other bundle identifier gets its own, so it never meets production history.
func verifyIdentity() throws {
    let support = URL(fileURLWithPath: "/Users/someone/Library/Application Support", isDirectory: true)
    let production = Identity(bundle: "com.firefungames.draupnir", applicationSupport: support)
    try expect(production.directory.path == "/Users/someone/Library/Application Support/Draupnir")
    try expect(production.keychainService == "com.firefungames.draupnir")
    try expect(Profile.standard(production).directory == production.directory)
    let others = [Identity(bundle: "org.example.draupnir.dev", applicationSupport: support),
                  Identity(bundle: "com.firefungames.draupnir.dev", applicationSupport: support),
                  Identity(bundle: "COM.FIREFUNGAMES.DRAUPNIR", applicationSupport: support),
                  Identity(bundle: nil, applicationSupport: support)]
    for other in others {
        try expect(other.directory != production.directory && other.keychainService != production.keychainService)
        try expect(other.directory.deletingLastPathComponent() == production.directory.deletingLastPathComponent())
        // The agent socket lives in the data directory, so it differs too, and its path still fits in sockaddr_un.
        try expect(other.directory.appending(path: "agent.sock").path.utf8.count < 104)
    }
    try expect(Set(others.map(\.directory)).count == others.count && Set(others.map(\.keychainService)).count == others.count)
    try expect(Identity(bundle: "org.example.draupnir.dev", applicationSupport: support) == others[0])
}
