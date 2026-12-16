-- Local history review fixes. Version 6.

-- The user declared the clip not a secret ("Not a secret" on a private clip,
-- or a rescue from the vault). The detector never flags it again, and agents
-- may read it when the user grants it.
ALTER TABLE clips ADD COLUMN declassified INTEGER NOT NULL DEFAULT 0;

-- When this device last saw a local copy agents may read: the start of the
-- agent read window. Unlike `created`, which a repeated copy on another device
-- moves forward through sync, only a local copy changes it.
ALTER TABLE clips ADD COLUMN seen INTEGER NOT NULL DEFAULT 0;
UPDATE clips SET seen=created WHERE visible;
CREATE INDEX by_seen ON clips(seen);

-- Position among clips of the same second: a repeated copy moves to the top
-- even within the second of the previous one. History lists by (created, ord).
ALTER TABLE clips ADD COLUMN ord INTEGER NOT NULL DEFAULT 0;
UPDATE clips SET ord=rowid;
DROP INDEX by_created;
CREATE INDEX by_order ON clips(created, ord);
CREATE INDEX by_ord ON clips(ord);

-- The detector generation that last classified the clip. Every clip written
-- before this version is classified again at open, in resumable batches.
ALTER TABLE clips ADD COLUMN checked INTEGER NOT NULL DEFAULT 0;
-- A peer may have cleared text our detector would refuse to share. Cache
-- that decision at ingestion, invalidated with checked on detector upgrades.
ALTER TABLE clips ADD COLUMN agent_blocked INTEGER NOT NULL DEFAULT 0;
CREATE INDEX by_checked ON clips(checked);

-- Mutating agent requests of the last 15 minutes, so a retry with the same
-- request ID gets the first reply, also after a restart. No payload: a keyed
-- fingerprint of the request, and a reply only when it carries no clip text.
-- A paste's receipt has no reply and refuses every retry.
CREATE TABLE receipts(
  agent TEXT NOT NULL,
  request TEXT NOT NULL,
  op TEXT NOT NULL,
  fingerprint BLOB NOT NULL,
  created INTEGER NOT NULL,
  reply TEXT,
  item TEXT NOT NULL,
  PRIMARY KEY(agent, request)
) WITHOUT ROWID;
CREATE INDEX receipts_by_created ON receipts(created);

-- Only the native shell receives the correlation ID of an approved paste.
-- Its report is independent of the approval and can be set exactly once.
ALTER TABLE audit ADD COLUMN paste_id TEXT;
ALTER TABLE audit ADD COLUMN delivery TEXT;
ALTER TABLE audit ADD COLUMN refusal TEXT;
CREATE UNIQUE INDEX audit_by_paste ON audit(paste_id) WHERE paste_id IS NOT NULL;
