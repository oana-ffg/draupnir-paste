// A device far behind fills the gap (cursor, top] newest capture day first, so
// recent clips arrive before old ones. Rows go by position, descending: rank,
// then cursor. A live v2 version ranks by its capture day. A live v1 version
// carries no capture day and ranks -1, after every dated clip. Tombstones and
// signed deletions rank -2 and come last, in stream order: their position holds
// the negated cursor, so an expiry reaches the device before the expiry of a
// replacement made from it, as in the stream. Capture days are never negative.
// `before` is the position of the last row the device applied.
//
// Each part below reads one rank's rows through its own index, with explicit
// cursor bounds. A page reads about a page of rows, plus, once the day it
// stopped in runs out, the older rows the device already has.

export const PAGE = 16;
export const LIVE_ROWS = `h.cursor, h.id, h.nonce, h.expires, h.keep, h.anchor, h.grace, h.expired, h.proof,
    h.cipher, h.metadata, h.object_key IS NOT NULL AS blob, h.deleted_at>0 AS deleted, u.size`;
export const HISTORY = "history h LEFT JOIN uploads u ON u.object_key=h.object_key";
export const DELETION_ROWS = `cursor, id, nonce, 0 AS expires, 0 AS keep, NULL AS anchor, 0 AS grace, 0 AS expired, proof,
    NULL AS cipher, NULL AS metadata, 0 AS blob, 1 AS deleted, NULL AS size`;

const V1 = -1;
const ENDED = -2;

// ?1 lower cursor bound (exclusive), ?2 upper cursor bound (inclusive),
// ?3 the rank of the position.
const PARTS = [
  // Live v2 versions of the day the last page stopped in, below its cursor.
  [`SELECT ${LIVE_ROWS}, h.anchor AS rank
    FROM history h INDEXED BY gap_live LEFT JOIN uploads u ON u.object_key=h.object_key
    WHERE h.deleted_at=0 AND h.anchor IS NOT NULL AND h.anchor=?3 AND h.cursor>?1 AND h.cursor<=?2
    ORDER BY h.cursor DESC LIMIT ${PAGE}`, "same"],
  // Live v2 versions of earlier days, through the index in page order. It
  // cannot skip the rows a device already has (cursor ?1 or below), so scan
  // only when the day above (cursor ?4 or below) leaves room on the page:
  // fewer than a page of rows and no blob, which ends a page by itself.
  // Without room the scan's upper bound becomes 0, an empty range. The cursor
  // bounds are kept out of the index (unary +), so statistics never turn the
  // scan into a skip-scan that reads the whole range for every page.
  [`SELECT ${LIVE_ROWS}, h.anchor AS rank
    FROM history h INDEXED BY gap_live LEFT JOIN uploads u ON u.object_key=h.object_key
    WHERE h.deleted_at=0 AND h.anchor IS NOT NULL AND +h.cursor>?1 AND +h.cursor<=?2
      AND h.anchor<(SELECT CASE WHEN count(*)<${PAGE} AND NOT coalesce(max(blob),0) THEN ?3 ELSE 0 END
        FROM (SELECT object_key IS NOT NULL AS blob FROM history INDEXED BY gap_live
          WHERE deleted_at=0 AND anchor IS NOT NULL AND anchor=?3 AND cursor>?1 AND cursor<=?4
          ORDER BY cursor DESC LIMIT ${PAGE}))
    ORDER BY h.anchor DESC, h.cursor DESC LIMIT ${PAGE}`, "older"],
  [`SELECT ${LIVE_ROWS}, ${V1} AS rank
    FROM history h INDEXED BY gap_v1 LEFT JOIN uploads u ON u.object_key=h.object_key
    WHERE h.deleted_at=0 AND h.anchor IS NULL AND h.cursor>?1 AND h.cursor<=?2
    ORDER BY h.cursor DESC LIMIT ${PAGE}`, V1],
  [`SELECT ${LIVE_ROWS}, ${ENDED} AS rank
    FROM history h INDEXED BY gap_ended LEFT JOIN uploads u ON u.object_key=h.object_key
    WHERE h.deleted_at>0 AND h.cursor>?1 AND h.cursor<=?2
    ORDER BY h.cursor LIMIT ${PAGE}`, ENDED],
  [`SELECT ${DELETION_ROWS}, ${ENDED} AS rank FROM deletions
    WHERE cursor>?1 AND cursor<=?2
    ORDER BY cursor LIMIT ${PAGE}`, ENDED],
];

export function position(value) {
  return Array.isArray(value) && value.length === 2 && value.every(Number.isSafeInteger);
}

// The second half of a row's position.
const key = row => row.rank === ENDED ? -row.cursor : row.cursor;

// The statements of one gap page. A part whose rank lies above the position
// is exhausted; the part at the position continues after it.
export function gapStatements(DB, from, top, before) {
  const [rank, after] = before ?? [Number.MAX_SAFE_INTEGER, Number.MAX_SAFE_INTEGER];
  // The cursor range (lower, upper] a part of rank `own` still reads.
  const range = own => own > rank ? [from, from]
    : own < rank ? [from, top]
    : own === ENDED ? [Math.max(from, -after), top]
    : [from, Math.min(top, after - 1)];
  return PARTS.map(([sql, own]) => {
    if (own === "same") return DB.prepare(sql).bind(...range(rank), rank);
    if (own === "older") return DB.prepare(sql).bind(from, top, rank, range(rank)[1]);
    return DB.prepare(sql).bind(...range(own));
  });
}

// Rows of one gap page, in order.
export function gapRows(parts) {
  return parts.flatMap(part => part.results)
    .sort((a, b) => b.rank - a.rank || key(b) - key(a))
    .slice(0, PAGE);
}
