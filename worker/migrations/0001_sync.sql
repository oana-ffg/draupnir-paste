CREATE TABLE devices (
    id TEXT PRIMARY KEY,
    digest TEXT UNIQUE NOT NULL,
    revoked INTEGER NOT NULL DEFAULT 0
);

-- The cursor advances on a new version, never on a preservation receipt.
CREATE TABLE history (
    cursor INTEGER PRIMARY KEY AUTOINCREMENT,
    id TEXT NOT NULL UNIQUE,
    nonce TEXT NOT NULL UNIQUE,
    expires INTEGER NOT NULL DEFAULT 0,
    cipher TEXT,
    object_key TEXT UNIQUE,
    deleted_at INTEGER NOT NULL DEFAULT 0,
    expired INTEGER NOT NULL DEFAULT 0,
    preserved INTEGER NOT NULL DEFAULT 0,
    CHECK ((cipher IS NOT NULL) + (object_key IS NOT NULL) + (deleted_at > 0) = 1)
);
CREATE INDEX due ON history(expires, preserved) WHERE expires > 0;
CREATE INDEX tombstones ON history(deleted_at) WHERE deleted_at > 0;

-- Keep tiny permanent replay guards even after pruning tombstones.
CREATE TABLE operations (nonce TEXT PRIMARY KEY, id TEXT NOT NULL);
CREATE TABLE retired (id TEXT PRIMARY KEY, cursor INTEGER UNIQUE NOT NULL);

-- Reserve every object before issuing a PUT URL. Only unreferenced objects
-- are collectible after both the PUT and the commit windows have closed.
CREATE TABLE uploads (
    object_key TEXT PRIMARY KEY,
    device TEXT NOT NULL,
    nonce TEXT NOT NULL,
    size INTEGER NOT NULL,
    deadline INTEGER NOT NULL
);
CREATE INDEX upload_age ON uploads(deadline);

CREATE TABLE maintenance (id INTEGER PRIMARY KEY CHECK(id=1), last_success INTEGER NOT NULL);
INSERT INTO maintenance VALUES (1, unixepoch());
