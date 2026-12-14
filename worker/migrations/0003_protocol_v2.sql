-- Protocol v2. Additive only: it never rebuilds a table, keeps every row and
-- credential, and the previous Worker keeps working against the result until
-- the new Worker is deployed. Tables the previous Worker fills by position
-- (uploads, operations, retired) keep their columns.

-- Device registry. Labels are encrypted by the devices; 0 means unknown.
ALTER TABLE devices ADD COLUMN created INTEGER NOT NULL DEFAULT 0;
ALTER TABLE devices ADD COLUMN last_seen INTEGER NOT NULL DEFAULT 0;
ALTER TABLE devices ADD COLUMN label TEXT;

-- The preservation deadline never precedes the relay's receive time, so a
-- slow client clock cannot make an item due before anyone could archive it.
-- Rows written before this migration have received=0 and keep their expiry.
ALTER TABLE history ADD COLUMN received INTEGER NOT NULL DEFAULT 0;
ALTER TABLE history ADD COLUMN due_at INTEGER
  GENERATED ALWAYS AS (CASE WHEN expires > 0 THEN max(expires, received) ELSE 0 END) VIRTUAL;
CREATE INDEX unpreserved_due ON history(due_at) WHERE expires > 0 AND preserved = 0;
CREATE INDEX preserved_due ON history(due_at) WHERE expires > 0 AND preserved = 1;
DROP INDEX due;

-- Signed manual deletions outlive tombstone pruning, so a snapshot after a
-- long absence still delivers them instead of mistaking them for expiry.
CREATE TABLE deletions (
    id TEXT PRIMARY KEY,
    cursor INTEGER UNIQUE NOT NULL,
    nonce TEXT NOT NULL,
    proof TEXT NOT NULL
);

-- One-time pairing tickets. Only the SHA-256 digest of a ticket is stored.
-- check_value is a root-keyed MAC the joiner must reproduce.
CREATE TABLE tickets (
    digest TEXT PRIMARY KEY,
    issuer TEXT NOT NULL,
    check_value TEXT NOT NULL,
    expires INTEGER NOT NULL,
    device TEXT
);
CREATE INDEX ticket_age ON tickets(expires);

-- A random epoch identifies this database. Clients rescan on a change.
CREATE TABLE meta (k TEXT PRIMARY KEY, v TEXT NOT NULL);
INSERT INTO meta VALUES ('epoch', lower(hex(randomblob(16))));
