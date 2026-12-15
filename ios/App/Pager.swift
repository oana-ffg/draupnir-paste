/// Keyset paging over the core's `list`, newest first. The cursor is the last
/// clip of the last page as the core returned it, not of the deduplicated
/// list: when the anchor was deleted the core repeats clips, and a page of
/// repeats must still move the cursor on.
struct Pager: Sendable {
    private(set) var clips: [Clip] = []
    private(set) var cursor: Clip?
    /// The core may hold older clips.
    private(set) var more = true

    /// Load up to `count` more clips. `fetch(cursor, limit)` returns one page
    /// older than the cursor (all clips for a nil cursor).
    mutating func load(_ count: Int, fetch: (Clip?, Int) async throws -> [Clip]) async throws {
        var added = 0
        while more && added < count {
            let limit = min(200, count - added)
            let page = try await fetch(cursor, limit)
            var seen = Set(clips.map(\.id))
            let fresh = page.filter { seen.insert($0.id).inserted }
            clips += fresh
            added += fresh.count
            more = page.count == limit
            guard let last = page.last, last.id != cursor?.id else {
                // An empty page, or one that did not move: nothing older.
                more = false
                return
            }
            cursor = last
        }
    }
}
