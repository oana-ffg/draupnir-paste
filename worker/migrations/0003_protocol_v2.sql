-- Protocol v2. It never rebuilds a table and keeps every row and credential.
-- Protocol v1 clients are refused afterwards (HTTP 426) and keep their
-- history and queue until they are updated.

-- Preflight: every manual deletion must carry its proof, which v2 clients
-- require. The four existing clients always sent one. If this fails, nothing
-- below has run; see the README before retrying.
CREATE TABLE IF NOT EXISTS preflight (proofless INTEGER CHECK (proofless = 0));
INSERT INTO preflight SELECT count(*) FROM history WHERE deleted_at > 0 AND expired = 0 AND proof IS NULL;
DROP TABLE preflight;

-- Device registry. Labels are encrypted by the devices; 0 means unknown.
ALTER TABLE devices ADD COLUMN created INTEGER NOT NULL DEFAULT 0;
ALTER TABLE devices ADD COLUMN last_seen INTEGER NOT NULL DEFAULT 0;
ALTER TABLE devices ADD COLUMN label TEXT;

-- When the relay received a version. An item never falls due before it, so
-- a slow client clock cannot make it due before anyone could archive it.
-- Rows written before this migration have 0.
ALTER TABLE history ADD COLUMN received INTEGER NOT NULL DEFAULT 0;
-- Authenticated edits overlay the original inline cipher or R2 object.
-- NULL on all v1 rows, full uploads, expiries and deletions.
ALTER TABLE history ADD COLUMN metadata TEXT;
-- Retention inputs of a v2 version, each rounded up to a day: keep (pinned or
-- labelled), anchor (capture date) and grace (end of an unpin grace period).
-- The sweep applies the account policy to them, so a policy change needs no
-- uploads. NULL anchor marks a v1 version, which keeps its expires.
ALTER TABLE history ADD COLUMN keep INTEGER;
ALTER TABLE history ADD COLUMN anchor INTEGER;
ALTER TABLE history ADD COLUMN grace INTEGER NOT NULL DEFAULT 0;
CREATE INDEX live_anchor ON history(anchor) WHERE deleted_at = 0 AND keep = 0;

-- The account retention policy in days (0 keeps everything), the time a
-- device set it, and a MAC under the account root over both. Until a device
-- sets it nothing expires. It replaces the encrypted v1 policy record, which
-- only devices could read. Retiring that record keeps its cursor issued, so
-- no client mistakes this for a restore.
CREATE TABLE policy (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    days INTEGER NOT NULL,
    at INTEGER NOT NULL,
    nonce TEXT NOT NULL,
    mac TEXT NOT NULL
);
INSERT OR REPLACE INTO retired SELECT id, cursor FROM history WHERE id = '00000000-0000-4000-8000-000000000001';
DELETE FROM history WHERE id = '00000000-0000-4000-8000-000000000001';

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

-- A random epoch identifies this database. Clients rescan on a change. The
-- account key check (k='keycheck') is added by the first verified device.
CREATE TABLE meta (k TEXT PRIMARY KEY, v TEXT NOT NULL);
INSERT INTO meta VALUES ('epoch', lower(hex(randomblob(16))));
