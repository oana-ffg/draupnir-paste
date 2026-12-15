-- Sync, retention and archive changes. Version 3.
-- Pin and label of the relay version last seen: the base for merging a
-- concurrent local edit field by field. NULL for versions seen before.
ALTER TABLE versions ADD COLUMN pinned INTEGER;
ALTER TABLE versions ADD COLUMN label TEXT;
-- Changes set aside instead of applied. Reason storage_unavailable retries
-- when storage returns, any other reason after a core update.
CREATE TABLE unapplied(
 id TEXT PRIMARY KEY, nonce TEXT NOT NULL, cursor INTEGER NOT NULL,
 reason TEXT NOT NULL, version TEXT NOT NULL, at INTEGER NOT NULL);
-- Account-wide deletions. A manual one blocks replays of the ID. An expiry
-- lets local retention remove the clip once it is eligible here.
CREATE TABLE tombstones(id TEXT PRIMARY KEY, manual INTEGER NOT NULL, at INTEGER NOT NULL);
