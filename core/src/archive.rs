use super::*;
use rusqlite::{Connection, OptionalExtension, params};
use std::fs::{self, File};
use std::io::{ErrorKind, Read, Write};
use std::path::{Path, PathBuf};

const MAX_HEADER: usize = 8 * 1024 * 1024;
const MAX_BLOB: usize = 25 * 1024 * 1024 + 40;

fn directory_paths(q: &Value) -> Result<(PathBuf, Option<PathBuf>)> {
    let blobs = store::dir(req(q, "blobs")?)?;
    let archive = q["archive"]
        .as_str()
        .filter(|v| !v.is_empty())
        .map(store::dir)
        .transpose()?;
    Ok((blobs, archive))
}

fn path_str(path: &Path) -> Result<&str> {
    path.to_str().context("non-Unicode storage path")
}

pub(super) fn defer(db: &Connection, path: &Path) -> Result<()> {
    db.execute("INSERT OR IGNORE INTO garbage VALUES(?)", [path_str(path)?])?;
    Ok(())
}

pub(super) fn retain(db: &Connection, path: &Path) -> Result<()> {
    db.execute("DELETE FROM garbage WHERE path=?", [path_str(path)?])?;
    Ok(())
}

// The single writer journals each new file before writing its first byte. A
// crash before the commit leaves only the destination scheduled for cleanup.
pub(super) fn stage(db: &Connection, path: &Path, parts: &[&[u8]]) -> Result<()> {
    let mut file = File::options().create_new(true).write(true).open(path)?;
    defer(db, path)?;
    for bytes in parts {
        file.write_all(bytes)?;
    }
    file.sync_all()?;
    #[cfg(unix)]
    File::open(path.parent().context("storage path has no parent")?)?.sync_all()?;
    Ok(())
}

fn drain(db: &Connection) -> Result<usize> {
    let mut stmt = db.prepare("SELECT path FROM garbage")?;
    let paths = stmt
        .query_map([], |r| r.get::<_, String>(0))?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    let mut pending = 0;
    for path in paths {
        match fs::remove_file(&path) {
            Ok(()) => {}
            Err(e)
                if e.kind() == ErrorKind::NotFound
                    && Path::new(&path).parent().is_some_and(Path::is_dir) => {}
            Err(_) => {
                pending += 1;
                continue;
            }
        }
        retain(db, Path::new(&path))?;
    }
    Ok(pending)
}

fn cleanup(db: &Connection) -> Result<()> {
    let pending = drain(db)?;
    ensure!(
        pending == 0,
        "{pending} encrypted files await removal. Reconnect storage and check write access."
    );
    Ok(())
}

fn read_limited(mut file: File, max: usize) -> Result<Vec<u8>> {
    let mut bytes = Vec::new();
    Read::by_ref(&mut file)
        .take(max as u64 + 1)
        .read_to_end(&mut bytes)?;
    ensure!(bytes.len() <= max, "oversized storage record");
    Ok(bytes)
}

fn digest(bytes: &[u8]) -> String {
    blake3::hash(bytes).to_hex().to_string()
}

fn archive_path(root: &Path, id: &str) -> PathBuf {
    root.join(format!("{id}.clip"))
}

fn forget_archive(db: &Connection, root: Option<&Path>, id: &str) -> Result<bool> {
    let found = db.execute("DELETE FROM archives WHERE id=?", [id])? > 0;
    if found {
        defer(db, &archive_path(root.context("archive unconfigured")?, id))?;
    }
    Ok(found)
}

#[derive(PartialEq)]
enum ReadMode {
    Header,
    Verify,
    Restore,
}

impl Store {
    pub fn storage_paths(db: &Connection, q: &Value) -> Result<(PathBuf, Option<PathBuf>)> {
        // An iOS app group container may move between launches.
        if cfg!(target_os = "ios") {
            return directory_paths(q);
        }
        // Paths saved by the migration transaction take precedence over a stale UI preference.
        if let Some(paths) = db
            .query_row("SELECT v FROM settings WHERE k='paths'", [], |r| {
                r.get::<_, String>(0)
            })
            .optional()?
        {
            return Ok(serde_json::from_str(&paths)?);
        }
        let paths = directory_paths(q)?;
        db.execute(
            "INSERT INTO settings VALUES('paths',?)",
            [serde_json::to_string(&paths)?],
        )?;
        Ok(paths)
    }

    pub fn paths(&mut self, q: &Value) -> Result<Value> {
        cleanup(&self.db)?;
        let (blobs, archive) = directory_paths(q)?;
        for root in std::iter::once(&blobs).chain(archive.as_ref()) {
            stage(&self.db, &root.join(uuid::Uuid::new_v4().to_string()), &[])?;
        }
        cleanup(&self.db)?;
        let mut moves = Vec::new();
        if self.blobs != blobs {
            for id in self
                .db
                .prepare("SELECT id FROM clips WHERE blob")?
                .query_map([], |r| r.get::<_, String>(0))?
            {
                let id = id?;
                moves.push((self.blobs.join(&id), blobs.join(&id)));
            }
        }
        if archive != self.archive
            && let Some(old) = &self.archive
        {
            for id in self
                .db
                .prepare("SELECT id FROM archives")?
                .query_map([], |r| r.get::<_, String>(0))?
            {
                let id = id?;
                let dest = archive
                    .as_ref()
                    .context("select a destination for existing archived items")?;
                moves.push((archive_path(old, &id), archive_path(dest, &id)));
            }
        }
        for (src, dest) in &moves {
            let bytes = read_limited(File::open(src)?, MAX_HEADER + MAX_BLOB + 4)?;
            stage(&self.db, dest, &[&bytes])?;
            let expected = digest(&bytes);
            drop(bytes);
            ensure!(
                digest(&read_limited(File::open(dest)?, MAX_HEADER + MAX_BLOB + 4)?) == expected,
                "copy verification failed"
            );
        }
        let tx = self.db.transaction()?;
        tx.execute(
            "INSERT OR REPLACE INTO settings VALUES('paths',?)",
            [serde_json::to_string(&(&blobs, &archive))?],
        )?;
        for (src, dest) in moves {
            retain(&tx, &dest)?;
            defer(&tx, &src)?;
        }
        tx.commit()?;
        self.blobs = blobs;
        self.archive = archive;
        let mut result = json!({});
        if let Err(e) = cleanup(&self.db) {
            result["warning"] = json!(e.to_string());
        }
        Ok(result)
    }

    pub fn delete(&mut self, id: &str, manual: bool) -> Result<Value> {
        self.remove_clip(id, manual, manual)?;
        if manual {
            cleanup(&self.db)?;
        } else {
            drain(&self.db)?;
        }
        Ok(json!({}))
    }

    pub fn delete_remote(&mut self, id: &str, manual: bool) -> Result<()> {
        self.remove_clip(id, manual, false)?;
        // An unplugged volume must not block processing further tombstones.
        // Pending removals remain journalled and reported by maintenance.
        drain(&self.db)?;
        Ok(())
    }

    fn remove_clip(&mut self, id: &str, purge: bool, publish: bool) -> Result<()> {
        let tx = self.db.transaction()?;
        let clip = tx
            .query_row("SELECT blob,syncable FROM clips WHERE id=?", [id], |r| {
                Ok((r.get::<_, bool>(0)?, r.get::<_, bool>(1)?))
            })
            .optional()?;
        if let Some((blob, syncable)) = clip {
            if blob {
                defer(&tx, &self.blobs.join(id))?;
            }
            tx.execute("DELETE FROM clips WHERE id=?", [id])?;
            tx.execute("DELETE FROM pending WHERE id=? AND op!='delete'", [id])?;
            if publish && syncable {
                store::queue(&tx, id, "delete")?;
            }
        }
        if purge && forget_archive(&tx, self.archive.as_deref(), id)? && publish && clip.is_none() {
            store::queue(&tx, id, "delete")?;
        }
        tx.commit()?;
        self.grants.remove(id);
        Ok(())
    }

    pub fn maintain(&mut self) -> Result<Value> {
        let time = now();
        self.slots.prune(time);
        self.grants.retain(|_, expires| *expires > time);
        self.prune_audit(time)?;
        let tx = self.db.transaction()?;
        tx.execute("DELETE FROM vault WHERE created<=?", [time - 30 * DAY])?;
        tx.execute(
            "DELETE FROM epochs WHERE NOT EXISTS(
                SELECT 1 FROM vault WHERE vault.epoch=epochs.epoch
            )",
            [],
        )?;
        tx.commit()?;
        let days: i64 = self.days()?;
        let synced = self
            .db
            .prepare("SELECT 1 FROM settings WHERE k='account'")?
            .exists([])?;
        let mut warnings = Vec::new();
        drain(&self.db)?;
        let mut failed = 0;
        if days > 0 {
            let mut statement = self.db.prepare(
                "SELECT id,hoardable,syncable FROM clips
                 WHERE created<=? AND grace<=? AND NOT pinned AND label=''",
            )?;
            let expired = statement
                .query_map(params![time - days * DAY, time], |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, bool>(1)?,
                        r.get::<_, bool>(2)?,
                    ))
                })?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            drop(statement);
            for (id, hoardable, syncable) in expired {
                if hoardable
                    && self.archive.is_some()
                    && let Err(e) = self.archive_one(&id)
                {
                    if failed == 0 {
                        warnings.push(format!("Preservation failed. {e}"));
                    }
                    failed += 1;
                    continue;
                }
                if !synced || !syncable {
                    self.remove_clip(&id, false, false)?;
                }
            }
        }
        if failed > 0 {
            warnings.push(format!("Retained {failed} items in history for retry."));
        }
        if let Err(e) = cleanup(&self.db) {
            warnings.push(e.to_string());
        }
        if warnings.is_empty() {
            Ok(json!({}))
        } else {
            Ok(json!({"warning":warnings.join(" ")}))
        }
    }

    // Framing: encrypted JSON header length, encrypted JSON, optional encrypted
    // blob. The authenticated header binds the blob hash so search skips images.
    fn read_archive(&self, id: &str, expected: &str, mode: ReadMode) -> Result<Value> {
        let mut file = File::open(archive_path(
            self.archive.as_deref().context("archive unconfigured")?,
            id,
        ))?;
        let mut size = [0; 4];
        file.read_exact(&mut size)?;
        let size = u32::from_le_bytes(size) as usize;
        ensure!(size <= MAX_HEADER, "oversized archive header");
        let mut bytes = vec![0; size];
        file.read_exact(&mut bytes)?;
        ensure!(digest(&bytes) == expected, "archive header mismatch");
        let mut item: Value =
            serde_json::from_slice(&decrypt(&self.key, &bytes, &format!("archive-v1:{id}"))?)?;
        ensure!(s(&item, "id") == id, "archive identity mismatch");
        if mode != ReadMode::Header {
            let blob = read_limited(file, MAX_BLOB)?;
            ensure!(
                digest(&blob) == req(&item, "blobDigest")?,
                "archive payload mismatch"
            );
            if !blob.is_empty() {
                let plain = decrypt(&self.key, &blob, id)?;
                if mode == ReadMode::Restore {
                    item["data"] = Value::String(b64(plain));
                }
            }
        }
        Ok(item)
    }

    pub fn archive_one(&mut self, id: &str) -> Result<()> {
        ensure!(
            self.db
                .prepare("SELECT 1 FROM clips WHERE id=? AND hoardable")?
                .exists([id])?,
            "ineligible for preservation"
        );
        if let Some(hash) = self
            .db
            .query_row("SELECT digest FROM archives WHERE id=?", [id], |r| {
                r.get::<_, String>(0)
            })
            .optional()?
        {
            self.read_archive(id, &hash, ReadMode::Verify)?;
            return Ok(());
        }
        let path = archive_path(self.archive.as_deref().context("archive unconfigured")?, id);
        let (mut value, has_blob) = self.metadata(id)?;
        let blob = if has_blob {
            read_limited(File::open(self.blobs.join(id))?, MAX_BLOB)?
        } else {
            Vec::new()
        };
        ensure!(!has_blob || !blob.is_empty(), "empty active payload");
        value["blobDigest"] = json!(digest(&blob));
        let header = encrypt(
            &self.key,
            &serde_json::to_vec(&value)?,
            &format!("archive-v1:{id}"),
        )?;
        ensure!(header.len() <= MAX_HEADER, "oversized archive header");
        let hash = digest(&header);
        stage(
            &self.db,
            &path,
            &[&(header.len() as u32).to_le_bytes(), &header, &blob],
        )?;
        drop(blob);
        self.read_archive(id, &hash, ReadMode::Verify)?;
        let tx = self.db.transaction()?;
        tx.execute(
            "INSERT INTO archives VALUES(?,?,?)",
            params![id, hash, value["created"].as_i64()],
        )?;
        retain(&tx, &path)?;
        tx.commit()?;
        Ok(())
    }

    pub fn archive_search(&self, q: &Value) -> Result<Value> {
        let query = s(q, "query").to_lowercase();
        let limit = q["limit"].as_u64().unwrap_or(50).clamp(1, 200) as usize;
        let mut items = Vec::new();
        let mut statement = self
            .db
            .prepare("SELECT id,digest,created FROM archives ORDER BY created DESC,rowid DESC")?;
        let mut rows = statement.query([])?;
        while let Some(row) = rows.next()? {
            let id: String = row.get(0)?;
            let item = self.read_archive(&id, &row.get::<_, String>(1)?, ReadMode::Header)?;
            if policy::classify(s(&item, "text")) == policy::Class::Ordinary
                && policy::classify(s(&item, "ocr")) == policy::Class::Ordinary
                && ["text", "label", "purpose"]
                    .iter()
                    .any(|field| s(&item, field).to_lowercase().contains(&query))
            {
                let preview = policy::visible(s(&item, "text"))
                    .chars()
                    .take(512)
                    .collect::<String>();
                items.push(json!({"id":id,"created":row.get::<_,i64>(2)?,"text":preview}));
                if items.len() == limit {
                    break;
                }
            }
        }
        Ok(json!({"items":items}))
    }

    pub fn archive_restore(&mut self, q: &Value) -> Result<Value> {
        let id = req(q, "id")?;
        let hash: String =
            self.db
                .query_row("SELECT digest FROM archives WHERE id=?", [id], |r| r.get(0))?;
        let item = self.read_archive(id, &hash, ReadMode::Restore)?;
        self.capture(&item, Origin::Restore)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn archived_store() -> Result<(tempfile::TempDir, Store, String)> {
        let (root, mut store) = test_store();
        store.paths(&json!({"blobs":store.blobs,"archive":root.path().join("archive")}))?;
        let capture=store.capture(&json!({"kind":"png","text":"pic\u{202e}ture","ocr":"Blue landscape","source":"test","data":b64(b"image contents")}),Origin::Local)?;
        store.db.execute("UPDATE clips SET created=0", [])?;
        Ok((root, store, req(&capture, "id")?.to_owned()))
    }
    fn count(store: &Store, table: &str) -> Result<i64> {
        Ok(store
            .db
            .query_row(&format!("SELECT count(*) FROM {table}"), [], |r| r.get(0))?)
    }
    #[test]
    fn encrypted_roundtrip_and_manual_delete() -> Result<()> {
        let (_root, mut store, id) = archived_store()?;
        assert_eq!(store.maintain()?, json!({}));
        assert_eq!(count(&store, "clips")?, 0);
        assert_eq!(count(&store, "pending")?, 0);
        assert!(!store.blobs.join(&id).exists());
        let file = archive_path(store.archive.as_ref().unwrap(), &id);
        let bytes = fs::read(&file)?;
        for term in ["image contents", "Blue landscape"] {
            assert!(!bytes.windows(term.len()).any(|x| x == term.as_bytes()));
        }
        let query = agent::request(json!({"op":"archive.search","agent":"test","query":"PIC"}));
        assert!(store.agent(&query).is_err());
        store.native("grantArchive", &json!({}))?;
        let matches = store.agent(&agent::request(query))?;
        assert_eq!(
            matches,
            json!({"items":[{"id":id,"created":0,"text":"picture"}]})
        );
        assert_eq!(
            store.archive_search(&json!({"query":"landscape"}))?,
            json!({"items":[]})
        );
        let capture = store.agent(&agent::request(
            json!({"op":"archive.restore","agent":"test","purpose":"Review","id":id}),
        ))?;
        let restored = req(&capture, "id")?;
        assert_ne!(id, restored);
        assert_eq!(store.full(restored)?["data"], b64(b"image contents"));
        store.delete(&id, true)?;
        assert!(!file.exists());
        assert_eq!(count(&store, "archives")?, 0);
        assert!(
            store
                .db
                .prepare("SELECT 1 FROM pending WHERE op='delete' AND id=?")?
                .exists([&id])?
        );
        Ok(())
    }
    #[test]
    fn tampering_blocks_expiry_and_restore() -> Result<()> {
        let (_root, mut store, id) = archived_store()?;
        store.archive_one(&id)?;
        store.archive_one(&id)?;
        let file = archive_path(store.archive.as_ref().unwrap(), &id);
        let mut bytes = fs::read(&file)?;
        *bytes.last_mut().unwrap() ^= 1;
        fs::write(&file, &bytes)?;
        store.capture(
            &json!({"kind":"text","text":"healthy","source":"test"}),
            Origin::Local,
        )?;
        store.db.execute("UPDATE clips SET created=0", [])?;
        assert!(store.maintain()?["warning"].is_string());
        assert_eq!(count(&store, "clips")?, 1);
        assert_eq!(count(&store, "archives")?, 2);
        assert!(store.archive_restore(&json!({"id":id})).is_err());
        assert!(store.full(&id).is_ok());
        bytes[4] ^= 1;
        fs::write(&file, bytes)?;
        assert!(store.archive_search(&json!({"query":"pic"})).is_err());
        store.delete_remote(&id, true)?;
        assert_eq!(count(&store, "archives")?, 1);
        assert_eq!(count(&store, "pending")?, 0);
        assert!(!file.exists());
        Ok(())
    }

    #[test]
    fn move_is_verified_and_durable_after_collision() -> Result<()> {
        let (root, mut store, id) = archived_store()?;
        store.archive_one(&id)?;
        let old = store.blobs.clone();
        let old_file = archive_path(store.archive.as_ref().unwrap(), &id);
        let new = root.path().join("new");
        let archive = root.path().join("newarchive");
        fs::create_dir(&archive)?;
        let conflict = archive_path(&archive, &id);
        fs::write(&conflict, b"collision")?;
        let paths = json!({"blobs":new,"archive":archive});
        assert!(store.paths(&paths).is_err());
        assert_eq!(store.blobs, old);
        assert_eq!(fs::read(&conflict)?, b"collision");
        assert!(store.full(&id).is_ok());
        fs::rename(conflict, archive.join("preserved"))?;
        store.paths(&paths)?;
        assert!(!old.join(&id).exists() && !old_file.exists());
        assert_eq!(count(&store, "garbage")?, 0);
        assert_eq!(
            Store::storage_paths(&store.db, &json!({"blobs":old}))?,
            (store.blobs.clone(), store.archive.clone())
        );
        assert!(store.full(&id).is_ok());
        store.archive_restore(&json!({"id":id}))?;
        Ok(())
    }

    #[test]
    fn unplug_defers_expiry_and_retries_manual_cleanup() -> Result<()> {
        let (root, mut store, id) = archived_store()?;
        let archive = store.archive.clone().unwrap();
        let unplugged = root.path().join("unplugged");
        fs::rename(&archive, &unplugged)?;
        assert!(store.maintain()?["warning"].is_string());
        assert!(store.full(&id).is_ok());
        assert_eq!(count(&store, "archives")?, 0);
        fs::rename(&unplugged, &archive)?;
        store.archive_one(&id)?;
        fs::rename(&archive, &unplugged)?;
        assert!(store.delete(&id, true).is_err());
        assert_eq!(count(&store, "clips")?, 0);
        assert_eq!(count(&store, "archives")?, 0);
        assert_eq!(count(&store, "garbage")?, 1);
        fs::rename(unplugged, &archive)?;
        assert_eq!(store.maintain()?, json!({}));
        assert!(!archive_path(&archive, &id).exists());
        Ok(())
    }
    #[test]
    fn retention_protects_labels_pins_grace_and_synced_items() -> Result<()> {
        let (_root, mut store, id) = archived_store()?;
        for (pinned, label) in [(true, ""), (false, "board")] {
            store.capture(
                &json!({"kind":"text","text":"test","pinned":pinned,"label":label,"source":"test"}),
                Origin::Local,
            )?;
        }
        store
            .db
            .execute("UPDATE clips SET created=0,grace=?", [now() + DAY])?;
        store.maintain()?;
        assert_eq!(count(&store, "clips")?, 3);
        store.db.execute("UPDATE clips SET grace=0", [])?;
        store.set_days(0, false)?;
        store.maintain()?;
        assert_eq!(count(&store, "clips")?, 3);
        store.set_days(30, false)?;
        store
            .db
            .execute("INSERT INTO settings VALUES('account','test')", [])?;
        store.maintain()?;
        assert_eq!(count(&store, "clips")?, 3);
        assert_eq!(count(&store, "archives")?, 1);
        store.delete_remote(&id, false)?;
        assert_eq!(count(&store, "clips")?, 2);
        assert_eq!(count(&store, "archives")?, 1);
        store.delete_remote(&id, true)?;
        assert_eq!(count(&store, "archives")?, 0);
        Ok(())
    }

    #[test]
    fn vault_expiry_ignores_regular_history_policy() -> Result<()> {
        let (_root, mut store) = test_store();
        store.set_days(0, false)?;
        store.deposit("expired", now() - 30 * DAY, "test", "password", &json!({}))?;
        store.deposit("fresh", now(), "test", "password", &json!({}))?;
        store.maintain()?;
        assert_eq!(count(&store, "vault")?, 1);
        assert_eq!(count(&store, "epochs")?, 1);
        assert!(
            store
                .db
                .prepare("SELECT 1 FROM vault JOIN epochs USING(epoch) WHERE id='fresh'")?
                .exists([])?
        );
        Ok(())
    }
}
