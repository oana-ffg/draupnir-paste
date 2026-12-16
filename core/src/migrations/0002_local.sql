-- Local history changes (classification tiers, thumbnails, search). Version 2.

-- Possible secrets stay on this device, masked, outside agent reach.
ALTER TABLE clips ADD COLUMN private INTEGER NOT NULL DEFAULT 0;

-- Content identity for duplicate suppression. Rows from version 1 are filled
-- in by Store::fill_digests, which can read their encrypted attachments.
ALTER TABLE clips ADD COLUMN digest BLOB;
CREATE INDEX by_digest ON clips(digest);

-- Keyset paging walks (created, rowid) backwards; an ascending index serves
-- that order from its end.
DROP INDEX by_time;
CREATE INDEX by_created ON clips(created);

-- Encrypted with the database, never synced, removed with their clip.
CREATE TABLE thumbs(id TEXT PRIMARY KEY, data BLOB NOT NULL);
CREATE TRIGGER thumb_removed AFTER DELETE ON clips BEGIN
    DELETE FROM thumbs WHERE id=old.id;
END;
CREATE TRIGGER thumb_moved AFTER UPDATE OF id ON clips BEGIN
    UPDATE thumbs SET id=new.id WHERE id=old.id;
END;

-- Which item an agent request touched and how it ended.
ALTER TABLE audit ADD COLUMN item TEXT NOT NULL DEFAULT '';
ALTER TABLE audit ADD COLUMN outcome TEXT NOT NULL DEFAULT '';

-- Only whether a source item was imported matters, never where it went.
ALTER TABLE imports DROP COLUMN id;

-- Overwrite deleted text inside the search index, then rewrite the index once
-- so text deleted before this upgrade is gone too.
INSERT INTO search(search, rank) VALUES('secure-delete', 1);
INSERT INTO search(search) VALUES('optimize');
