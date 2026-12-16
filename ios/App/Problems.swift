/// Conditions that stay listed at the top of Settings, and counted on the
/// history screen, until they clear. Each source owns its entries: a new
/// report from a source replaces them, and an empty one clears them.
struct Problems {
    enum Source: CaseIterable {
        case history, pairing, imports, sync, syncFailure, maintenance, deletion, refresh
    }

    enum Action: Hashable {
        case resetSharing(OutboxKeyMissing), retryImports, syncNow, forgetPairing, setHistoryAside, acknowledge
    }

    struct Entry: Hashable {
        /// A core code from docs/bridge.md, or one of this app's own.
        let code: String
        let message: String
        var actions: [Action] = []
    }

    private var entries: [Source: [Entry]] = [:]

    // One row per distinct problem even when two checks report the same
    // condition. Retain both sources until each has confirmed recovery.
    var all: [Entry] {
        var seen = Set<Entry>()
        return Source.allCases.flatMap { entries[$0] ?? [] }.filter { seen.insert($0).inserted }
    }

    mutating func set(_ source: Source, _ items: [Entry]) {
        entries[source] = items.isEmpty ? nil : items
    }

    /// The problems a core reply reports.
    mutating func set(_ source: Source, _ items: [CoreProblem]) {
        set(source, items.map { Entry(code: $0.code, message: $0.message) })
    }
}
