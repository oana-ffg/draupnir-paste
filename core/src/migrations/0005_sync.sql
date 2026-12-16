-- Sync review fixes. Version 5.

-- Authenticated reference to the immutable envelope. NULL for records
-- acquired by older software, until the first verified rescan or upload.
ALTER TABLE versions ADD COLUMN content TEXT;

-- Fields a queued upload changes (1 date, 2 pin, 4 label). In a merge with a
-- concurrent remote version the others take the remote value. NULL for
-- uploads queued before: they merge without dropping a pin or label.
ALTER TABLE pending ADD COLUMN edits INTEGER;
-- Only unpinned, unlabelled rows expire. A queued edit then needs just
-- its dates to merge with the authenticated current version.
ALTER TABLE pending ADD COLUMN expired_created INTEGER;
ALTER TABLE pending ADD COLUMN expired_grace INTEGER;
-- Version conflicts this upload met in a row: the second rescans, from the
-- third it waits behind every other upload.
ALTER TABLE pending ADD COLUMN conflicts INTEGER NOT NULL DEFAULT 0;

-- A replacement published after the relay expired the capture it replaces.
-- Both are one capture: a manual deletion of either deletes both.
CREATE TABLE lineage(id TEXT PRIMARY KEY, replaces TEXT NOT NULL);
CREATE INDEX lineage_replaces ON lineage(replaces);

-- History of a forgotten account stays here as local-only history: its IDs
-- never go to another account, and its queued operations wait in parked
-- until this device joins that account again.
CREATE TABLE detached(id TEXT PRIMARY KEY, account TEXT NOT NULL);
CREATE TABLE parked(
 account TEXT NOT NULL, id TEXT NOT NULL, op TEXT NOT NULL, nonce TEXT NOT NULL,
 edits INTEGER, expired_created INTEGER, expired_grace INTEGER, PRIMARY KEY(account, id));

-- Once withdrawn, this ID never syncs again. Explicitly declassified
-- copies get a new ID even when the withdrawal is still in flight.
CREATE TABLE withdrawals(
    id TEXT PRIMARY KEY,
    failures INTEGER NOT NULL DEFAULT 0,
    retry_at INTEGER NOT NULL DEFAULT 0
);

-- Retry only the failed operation or version. Keep attempts across restarts.
ALTER TABLE pending ADD COLUMN failures INTEGER NOT NULL DEFAULT 0;
ALTER TABLE pending ADD COLUMN retry_at INTEGER NOT NULL DEFAULT 0;
ALTER TABLE unapplied ADD COLUMN attempts INTEGER NOT NULL DEFAULT 0;
ALTER TABLE unapplied ADD COLUMN retry_at INTEGER NOT NULL DEFAULT 0;
ALTER TABLE archives ADD COLUMN receipt_after INTEGER NOT NULL DEFAULT 0;
ALTER TABLE archives ADD COLUMN receipt_failures INTEGER NOT NULL DEFAULT 0;
