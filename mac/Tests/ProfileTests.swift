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
    try keys.add(.cloud, "one")
    do {
        try keys.add(.cloud, "two")
        throw Failure("Added a Keychain item twice")
    } catch let error as Failure where error.errorDescription?.hasPrefix("Keychain") == true {}
    try expect(try keys.read(.cloud) == "one")
    try keys.delete(.cloud)
    try keys.delete(.cloud)
    try expect(try keys.read(.cloud) == nil)
}
