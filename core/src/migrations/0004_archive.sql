-- Archive index and storage spool changes. Version 4.

-- Searchable fields of each archived item, so search never opens archive
-- files. Items archived before this version keep indexed=0 until maintenance
-- reads their headers. indexed: 1 indexed, 0 waiting, -1 unreadable.
ALTER TABLE archives ADD COLUMN indexed INTEGER NOT NULL DEFAULT 0;
ALTER TABLE archives ADD COLUMN kind TEXT NOT NULL DEFAULT '';
ALTER TABLE archives ADD COLUMN device TEXT NOT NULL DEFAULT '';
ALTER TABLE archives ADD COLUMN source TEXT NOT NULL DEFAULT '';
ALTER TABLE archives ADD COLUMN label TEXT NOT NULL DEFAULT '';
ALTER TABLE archives ADD COLUMN purpose TEXT NOT NULL DEFAULT '';
ALTER TABLE archives ADD COLUMN text TEXT NOT NULL DEFAULT '';
ALTER TABLE archives ADD COLUMN ocr TEXT NOT NULL DEFAULT '';
CREATE INDEX archives_by_created ON archives(created);

-- Same tokenizer and deletion guarantee as history search.
CREATE VIRTUAL TABLE archive_search USING fts5(text,ocr,label,purpose,tokenize='trigram');
INSERT INTO archive_search(archive_search, rank) VALUES('secure-delete', 1);
CREATE TRIGGER archive_added AFTER INSERT ON archives BEGIN
 INSERT INTO archive_search(rowid,text,ocr,label,purpose) VALUES(new.rowid,new.text,new.ocr,new.label,new.purpose);
END;
CREATE TRIGGER archive_indexed AFTER UPDATE OF text,ocr,label,purpose ON archives BEGIN
 DELETE FROM archive_search WHERE rowid=old.rowid;
 INSERT INTO archive_search(rowid,text,ocr,label,purpose) VALUES(new.rowid,new.text,new.ocr,new.label,new.purpose);
END;
CREATE TRIGGER archive_removed AFTER DELETE ON archives BEGIN
 DELETE FROM archive_search WHERE rowid=old.rowid;
END;

-- Cleanup journal. A claimed file is being written or removed without the
-- history lock; `tried` is when its last removal failed.
ALTER TABLE garbage ADD COLUMN claimed INTEGER NOT NULL DEFAULT 0;
ALTER TABLE garbage ADD COLUMN tried INTEGER NOT NULL DEFAULT 0;
