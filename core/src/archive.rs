use super::*;
use rusqlite::{Connection, OptionalExtension, params};
use std::fs::{self, File};
use std::io::{ErrorKind, Read, Write};
use std::path::{Path, PathBuf};

const MAX_HEADER: usize = 8 * 1024 * 1024;
const MAX_BLOB: usize = 25 * 1024 * 1024 + 40;
/// Archive files written or verified per maintenance call.
const ARCHIVE_FILES: usize = 16;
/// Clip content archived or verified per maintenance call. The call holds the
/// history lock, so a slow drive must not keep it long. The first file of a
/// call always runs, so one larger attachment still makes progress.
const ARCHIVE_BYTES: u64 = 2 * 1024 * 1024;

pub(super) fn storage_problem(waiting: i64) -> Value {
    problem(
        sync::STORAGE,
        format!("Reconnect storage. {waiting} items are waiting for it."),
    )
}

pub(super) fn repaired_problem(repaired: usize) -> Value {
    problem(
        "archive_repaired",
        format!("Replaced {repaired} damaged archive files from history. Check the archive drive."),
    )
}

/// How `archive_one` found the preserved copy.
#[derive(PartialEq, Debug)]
pub(super) enum Archived {
    Verified,
    Written,
    /// The copy was damaged or missing and was written again.
    Repaired,
}

/// Whether a preserved copy can back a receipt.
pub(super) enum Preserved {
    Verified,
    Repaired,
    /// Archive storage is offline. Try again later.
    Unavailable,
    /// Damaged, and history no longer holds the item.
    Lost,
}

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

/// Bounded archive work of one maintenance call.
struct Work {
    files: usize,
    bytes: u64,
    /// Work was left for the next call.
    more: bool,
    failed: usize,
    repaired: usize,
    waiting: i64,
    error: Option<String>,
}

impl Default for Work {
    fn default() -> Self {
        Self {
            files: ARCHIVE_FILES,
            bytes: ARCHIVE_BYTES,
            more: false,
            failed: 0,
            repaired: 0,
            waiting: 0,
            error: None,
        }
    }
}

impl Work {
    /// Archive or verify one clip within the call's budget. Returns whether
    /// it is preserved. Failures keep it in history and are reported once per
    /// call with the first error.
    fn archive(&mut self, store: &mut Store, id: &str) -> bool {
        if self.files == 0 {
            self.more = true;
            return false;
        }
        let outcome = store.archive_size(id).and_then(|size| {
            if self.files < ARCHIVE_FILES && size > self.bytes {
                self.more = true;
                return Ok(None);
            }
            self.files -= 1;
            self.bytes = self.bytes.saturating_sub(size);
            store.archive_one(id).map(Some)
        });
        match outcome {
            Ok(Some(outcome)) => {
                if outcome == Archived::Repaired {
                    self.repaired += 1;
                }
                true
            }
            Ok(None) => false,
            Err(error) => {
                self.failed += 1;
                self.error.get_or_insert_with(|| error.to_string());
                false
            }
        }
    }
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

    /// Manual deletion, the primitive behind deleting from history and from
    /// the archive. It queues the signed deletion for every device. Files
    /// that cannot be removed yet stay journalled and are reported.
    pub fn delete(&mut self, id: &str, manual: bool) -> Result<Value> {
        self.remove_clip(id, manual, manual)?;
        let pending = drain(&self.db)?;
        let problems = if pending > 0 {
            vec![storage_problem(pending as i64)]
        } else {
            Vec::new()
        };
        Ok(json!({"problems":problems}))
    }

    pub(super) fn blobs_ready(&self) -> bool {
        self.blobs.is_dir()
    }

    pub(super) fn archive_ready(&self) -> bool {
        self.archive.as_deref().is_some_and(Path::is_dir)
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

    /// Expire history by the local retention setting. While sync is
    /// enabled, synced clips wait for the relay's tombstone, but never longer
    /// than `RELAY_HOLD` past retention unless an upload is still pending.
    /// With an archive, expirable clips are mirrored early so receipts reach
    /// the relay before items fall due, and verified once more before removal.
    pub fn maintain(&mut self, q: &Value) -> Result<Value> {
        let sync_enabled = q["syncEnabled"]
            .as_bool()
            .ok_or_else(|| coded("invalid", "maintain needs syncEnabled"))?;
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
        drain(&self.db)?;
        let mut work = Work::default();
        let days = self.days()?;
        if days > 0 {
            if self.archive.is_some() {
                self.mirror(&mut work)?;
            }
            self.expire(time - days * DAY, sync_enabled, &mut work)?;
        }
        // An expiry tombstone has done its job once the clip is gone.
        self.db.execute(
            "DELETE FROM tombstones WHERE NOT manual
             AND NOT EXISTS(SELECT 1 FROM clips WHERE clips.id=tombstones.id)",
            [],
        )?;
        let mut problems = Vec::new();
        if let Some(error) = work.error {
            problems.push(problem(
                "archive_failed",
                format!(
                    "Could not preserve {} items. They stay in history for retry. {error}",
                    work.failed
                ),
            ));
        }
        if work.repaired > 0 {
            problems.push(repaired_problem(work.repaired));
        }
        let pending = drain(&self.db)? as i64;
        if work.waiting + pending > 0 {
            problems.push(storage_problem(work.waiting + pending));
        }
        Ok(json!({"problems":problems,"more":work.more}))
    }

    fn mirror(&mut self, work: &mut Work) -> Result<()> {
        let unarchived = "SELECT id FROM clips WHERE hoardable AND NOT pinned AND label=''
             AND NOT EXISTS(SELECT 1 FROM archives a WHERE a.id=clips.id)";
        if !self.archive_ready() {
            work.waiting +=
                self.db
                    .query_row(&format!("SELECT count(*) FROM ({unarchived})"), [], |r| {
                        r.get::<_, i64>(0)
                    })?;
            return Ok(());
        }
        let ids = self
            .db
            .prepare(&format!("{unarchived} ORDER BY created LIMIT ?"))?
            // One more than fits, so a full batch reports `more`.
            .query_map([ARCHIVE_FILES as i64 + 1], |r| r.get::<_, String>(0))?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        for id in ids {
            work.archive(self, &id);
        }
        Ok(())
    }

    fn expire(&mut self, cutoff: i64, sync_enabled: bool, work: &mut Work) -> Result<()> {
        let candidates = self
            .db
            .prepare(
                "SELECT id,hoardable,
                   EXISTS(SELECT 1 FROM archives a WHERE a.id=clips.id),
                   NOT syncable OR NOT ?3
                   OR EXISTS(SELECT 1 FROM tombstones t WHERE t.id=clips.id)
                   OR (created<=?4 AND NOT EXISTS(SELECT 1 FROM pending p WHERE p.id=clips.id))
                 FROM clips WHERE created<=?1 AND grace<=?2 AND NOT pinned AND label=''",
            )?
            .query_map(
                params![cutoff, now(), sync_enabled, cutoff - sync::RELAY_HOLD],
                |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, bool>(1)?,
                        r.get::<_, bool>(2)?,
                        r.get::<_, bool>(3)?,
                    ))
                },
            )?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        for (id, hoardable, archived, due) in candidates {
            if !due {
                continue;
            }
            if hoardable && self.archive.is_some() {
                if !self.archive_ready() {
                    // Unarchived ones were counted by `mirror`.
                    if archived {
                        work.waiting += 1;
                    }
                    continue;
                }
                if !work.archive(self, &id) {
                    continue;
                }
            }
            self.remove_clip(&id, false, false)?;
        }
        Ok(())
    }

    /// Clip content `archive_one` writes or verifies for `id`.
    fn archive_size(&self, id: &str) -> Result<u64> {
        let (text, blob): (i64, bool) = self.db.query_row(
            "SELECT length(CAST(text AS BLOB))+length(CAST(ocr AS BLOB)),blob FROM clips WHERE id=?",
            [id],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        let attachment = if blob {
            fs::metadata(self.blobs.join(id))?.len()
        } else {
            0
        };
        Ok(text.unsigned_abs() + attachment)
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

    /// Preserve an active clip, or verify its preserved copy. A damaged or
    /// missing copy is written again while the archive drive is present.
    pub fn archive_one(&mut self, id: &str) -> Result<Archived> {
        ensure!(
            self.db
                .prepare("SELECT 1 FROM clips WHERE id=? AND hoardable")?
                .exists([id])?,
            "ineligible for preservation"
        );
        let mut outcome = Archived::Written;
        if let Some(hash) = self
            .db
            .query_row("SELECT digest FROM archives WHERE id=?", [id], |r| {
                r.get::<_, String>(0)
            })
            .optional()?
        {
            match self.read_archive(id, &hash, ReadMode::Verify) {
                Ok(_) => return Ok(Archived::Verified),
                Err(_) if !self.archive_ready() => {
                    return Err(coded(sync::STORAGE, "Archive storage is unavailable."));
                }
                Err(_) => {
                    let tx = self.db.transaction()?;
                    forget_archive(&tx, self.archive.as_deref(), id)?;
                    tx.commit()?;
                    drain(&self.db)?;
                    outcome = Archived::Repaired;
                }
            }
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
        Ok(outcome)
    }

    /// Check the preserved copy behind a receipt.
    pub(super) fn preserved(&mut self, id: &str) -> Result<Preserved> {
        if !self.archive_ready() {
            return Ok(Preserved::Unavailable);
        }
        let active = self
            .db
            .prepare("SELECT 1 FROM clips WHERE id=? AND hoardable")?
            .exists([id])?;
        if active {
            return match self.archive_one(id) {
                Ok(Archived::Repaired) => Ok(Preserved::Repaired),
                Ok(_) => Ok(Preserved::Verified),
                Err(_) if !self.archive_ready() => Ok(Preserved::Unavailable),
                Err(error) => Err(error),
            };
        }
        let hash: String =
            self.db
                .query_row("SELECT digest FROM archives WHERE id=?", [id], |r| r.get(0))?;
        Ok(match self.read_archive(id, &hash, ReadMode::Verify) {
            Ok(_) => Preserved::Verified,
            Err(_) if !self.archive_ready() => Preserved::Unavailable,
            // Reported as a persistent problem by sync.
            Err(_) => Preserved::Lost,
        })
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
    fn unsynced() -> Value {
        json!({"syncEnabled":false})
    }
    fn codes(result: &Value) -> Vec<&str> {
        result["problems"]
            .as_array()
            .unwrap()
            .iter()
            .map(|p| p["code"].as_str().unwrap())
            .collect()
    }
    #[test]
    fn encrypted_roundtrip_and_manual_delete() -> Result<()> {
        let (_root, mut store, id) = archived_store()?;
        assert_eq!(
            store.maintain(&unsynced())?,
            json!({"problems":[],"more":false})
        );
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
        assert_eq!(store.delete(&id, true)?, json!({"problems":[]}));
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
    fn damage_is_repaired_from_history_and_blocks_restore_without_it() -> Result<()> {
        let (_root, mut store, id) = archived_store()?;
        assert_eq!(store.archive_one(&id)?, Archived::Written);
        assert_eq!(store.archive_one(&id)?, Archived::Verified);
        let file = archive_path(store.archive.as_ref().unwrap(), &id);
        let mut bytes = fs::read(&file)?;
        *bytes.last_mut().unwrap() ^= 1;
        fs::write(&file, &bytes)?;
        store.capture(
            &json!({"kind":"text","text":"healthy","source":"test"}),
            Origin::Local,
        )?;
        store.db.execute("UPDATE clips SET created=0", [])?;
        assert_eq!(codes(&store.maintain(&unsynced())?), ["archive_repaired"]);
        assert_eq!(count(&store, "clips")?, 0);
        assert_eq!(count(&store, "archives")?, 2);
        store.archive_restore(&json!({"id":id}))?;
        // Once history no longer holds it, damage blocks restore.
        let mut bytes = fs::read(&file)?;
        bytes[4] ^= 1;
        fs::write(&file, bytes)?;
        assert!(store.archive_restore(&json!({"id":id})).is_err());
        assert!(store.archive_search(&json!({"query":"pic"})).is_err());
        store.delete_remote(&id, true)?;
        assert_eq!(count(&store, "archives")?, 1);
        assert!(
            !store
                .db
                .prepare("SELECT 1 FROM pending WHERE op='delete'")?
                .exists([])?
        );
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
    fn unplugged_archive_defers_expiry_but_not_manual_deletion() -> Result<()> {
        let (root, mut store, id) = archived_store()?;
        let archive = store.archive.clone().unwrap();
        let unplugged = root.path().join("unplugged");
        fs::rename(&archive, &unplugged)?;
        assert_eq!(codes(&store.maintain(&unsynced())?), [sync::STORAGE]);
        assert!(store.full(&id).is_ok());
        assert_eq!(count(&store, "archives")?, 0);
        fs::rename(&unplugged, &archive)?;
        store.archive_one(&id)?;
        fs::rename(&archive, &unplugged)?;
        // The deletion succeeds now. Only the file removal waits.
        assert_eq!(codes(&store.delete(&id, true)?), [sync::STORAGE]);
        assert_eq!(count(&store, "clips")?, 0);
        assert_eq!(count(&store, "archives")?, 0);
        assert_eq!(count(&store, "garbage")?, 1);
        fs::rename(unplugged, &archive)?;
        assert_eq!(
            store.maintain(&unsynced())?,
            json!({"problems":[],"more":false})
        );
        assert!(!archive_path(&archive, &id).exists());
        Ok(())
    }
    #[test]
    fn retention_protects_labels_pins_grace_and_unsent_items() -> Result<()> {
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
        store.maintain(&unsynced())?;
        assert_eq!(count(&store, "clips")?, 3);
        // Mirrored ahead of expiry.
        assert_eq!(count(&store, "archives")?, 1);
        store.db.execute("UPDATE clips SET grace=0", [])?;
        store.set_days(0, false)?;
        store.maintain(&unsynced())?;
        assert_eq!(count(&store, "clips")?, 3);
        store.set_days(30, false)?;
        // While synced, a clip that has not reached the relay stays.
        store.maintain(&json!({"syncEnabled":true}))?;
        assert_eq!(count(&store, "clips")?, 3);
        store.delete_remote(&id, false)?;
        assert_eq!(count(&store, "clips")?, 2);
        assert_eq!(count(&store, "archives")?, 1);
        store.delete_remote(&id, true)?;
        assert_eq!(count(&store, "archives")?, 0);
        Ok(())
    }

    #[test]
    fn each_maintenance_call_archives_a_bounded_batch() -> Result<()> {
        let (root, mut store) = test_store();
        store.paths(&json!({"blobs":store.blobs,"archive":root.path().join("archive")}))?;
        let large = b64(vec![7; 1536 * 1024]);
        for n in 0..3 {
            store.capture(
                &json!({"kind":"png","text":format!("large {n}"),"source":"test","data":large}),
                Origin::Native,
            )?;
        }
        // The first file of a call always runs; a second would exceed the byte budget.
        for archived in 1..=3 {
            assert_eq!(store.maintain(&unsynced())?["more"], archived < 3);
            assert_eq!(count(&store, "archives")?, archived);
        }
        for n in 0..=ARCHIVE_FILES {
            store.capture(
                &json!({"kind":"text","text":format!("small {n}"),"source":"test"}),
                Origin::Native,
            )?;
        }
        assert_eq!(store.maintain(&unsynced())?["more"], true);
        assert_eq!(count(&store, "archives")?, 3 + ARCHIVE_FILES as i64);
        assert_eq!(store.maintain(&unsynced())?["more"], false);
        assert_eq!(count(&store, "archives")?, 4 + ARCHIVE_FILES as i64);
        Ok(())
    }

    #[test]
    fn vault_expiry_ignores_regular_history_policy() -> Result<()> {
        let (_root, mut store) = test_store();
        store.set_days(0, false)?;
        store.deposit("expired", now() - 30 * DAY, "test", "password", &json!({}))?;
        store.deposit("fresh", now(), "test", "password", &json!({}))?;
        store.maintain(&unsynced())?;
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
