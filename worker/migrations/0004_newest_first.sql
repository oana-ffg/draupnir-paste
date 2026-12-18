-- A device far behind fills the gap newest capture day first (gap.js). Each
-- part of such a page reads about a page of rows through one of these
-- indexes: live v2 versions by capture day, live v1 versions and tombstones
-- by cursor. Signed deletions use their cursor's unique index.
CREATE INDEX gap_live ON history(anchor, cursor) WHERE deleted_at = 0 AND anchor IS NOT NULL;
CREATE INDEX gap_v1 ON history(cursor) WHERE deleted_at = 0 AND anchor IS NULL;
CREATE INDEX gap_ended ON history(cursor) WHERE deleted_at > 0;
