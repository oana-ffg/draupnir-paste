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
/// Archive headers one maintenance call reads to index them.
const INDEX_FILES: usize = 64;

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

/// Archive files without a database row, found by listing the archive folder
/// once per launch and after the archive moves.
#[derive(Default)]
pub(crate) struct Scan {
    /// Files still to index, or None before the folder was listed.
    unknown: Option<Vec<String>>,
    /// Files listed this launch that could not be read.
    unreadable: usize,
}

/// Who reads archive search results. Agents get visible text only, and their
/// queries never match OCR.
#[derive(PartialEq, Clone, Copy)]
pub(crate) enum Reader {
    Owner,
    Agent,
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

// Framing: encrypted JSON header length, encrypted JSON, optional encrypted
// blob. The authenticated header binds the blob hash so search skips images.
// Without an expected header digest, authentication alone vouches for a file.
fn read_archive(
    root: &Path,
    key: &[u8; 32],
    id: &str,
    expected: Option<&str>,
    mode: ReadMode,
) -> Result<(Value, String)> {
    let mut file = File::open(archive_path(root, id))?;
    let mut size = [0; 4];
    file.read_exact(&mut size)?;
    let size = u32::from_le_bytes(size) as usize;
    ensure!(size <= MAX_HEADER, "oversized archive header");
    let mut bytes = vec![0; size];
    file.read_exact(&mut bytes)?;
    let hash = digest(&bytes);
    ensure!(
        expected.is_none_or(|expected| expected == hash),
        "archive header mismatch"
    );
    let mut item: Value =
        serde_json::from_slice(&decrypt(key, &bytes, &format!("archive-v1:{id}"))?)?;
    ensure!(s(&item, "id") == id, "archive identity mismatch");
    if mode != ReadMode::Header {
        let blob = read_limited(file, MAX_BLOB)?;
        ensure!(
            digest(&blob) == req(&item, "blobDigest")?,
            "archive payload mismatch"
        );
        if !blob.is_empty() {
            let plain = decrypt(key, &blob, id)?;
            if mode == ReadMode::Restore {
                item["data"] = Value::String(b64(plain));
            }
        }
    }
    Ok((item, hash))
}

/// Record the searchable fields of an archive file, unless its row now
/// describes a different file.
fn index(db: &Connection, id: &str, hash: &str, item: &Value) -> Result<()> {
    db.execute(
        "INSERT INTO archives(id,digest,created,indexed,kind,device,source,label,purpose,text,ocr)
         VALUES(?1,?2,?3,1,?4,?5,?6,?7,?8,?9,?10)
         ON CONFLICT(id) DO UPDATE SET created=excluded.created,indexed=1,
           kind=excluded.kind,device=excluded.device,source=excluded.source,
           label=excluded.label,purpose=excluded.purpose,text=excluded.text,ocr=excluded.ocr
         WHERE digest=excluded.digest",
        params![
            id,
            hash,
            item["created"].as_i64(),
            s(item, "kind"),
            s(item, "device"),
            s(item, "source"),
            s(item, "label"),
            s(item, "purpose"),
            s(item, "text"),
            s(item, "ocr"),
        ],
    )?;
    Ok(())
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
        if self.archive != archive {
            self.scan = Scan::default();
        }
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
        self.index_archive(&mut work)?;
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
        // Progress of indexing shows as `more`; only unreadable files are a problem.
        problems.extend(
            self.index_problems()?
                .into_iter()
                .filter(|p| p["code"] == "archive_unreadable"),
        );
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

    fn read_own(&self, id: &str, expected: &str, mode: ReadMode) -> Result<Value> {
        let root = self.archive.as_deref().context("archive unconfigured")?;
        Ok(read_archive(root, &self.key, id, Some(expected), mode)?.0)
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
            match self.read_own(id, &hash, ReadMode::Verify) {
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
        self.read_own(id, &hash, ReadMode::Verify)?;
        let tx = self.db.transaction()?;
        index(&tx, id, &hash, &value)?;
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
        Ok(match self.read_own(id, &hash, ReadMode::Verify) {
            Ok(_) => Preserved::Verified,
            Err(_) if !self.archive_ready() => Preserved::Unavailable,
            // Reported as a persistent problem by sync.
            Err(_) => Preserved::Lost,
        })
    }

    /// Search the archive index, newest first, never opening archive files.
    /// Items the detector flags today are left out.
    pub fn archive_search(&self, q: &Value, reader: Reader) -> Result<Value> {
        let query = s(q, "query");
        let (limit, fields, columns) = match reader {
            Reader::Owner => (
                q["limit"].as_i64().unwrap_or(50).clamp(1, 200),
                "text||ocr||label||purpose",
                "",
            ),
            Reader::Agent => (50, "text||label||purpose", "{text label purpose} : "),
        };
        let (filter, term) = match store::phrase(query) {
            Some(phrase) => (
                "rowid IN (SELECT rowid FROM archive_search WHERE archive_search MATCH ?1)".into(),
                format!("{columns}{phrase}"),
            ),
            None => (
                format!("(?1='' OR instr(lower({fields}),lower(?1))>0)"),
                query.to_owned(),
            ),
        };
        let (created, anchor) = store::before(q)?;
        let mut statement = self.db.prepare(&format!(
            "SELECT id,kind,text,ocr,created,device,source,label FROM archives
             WHERE indexed=1 AND {filter}
             AND (created,rowid) < (?2, coalesce((SELECT rowid FROM archives WHERE id=?3), 9223372036854775807))
             ORDER BY created DESC,rowid DESC"
        ))?;
        let mut rows = statement.query(params![term, created, anchor])?;
        let mut items = Vec::new();
        while items.len() < limit as usize
            && let Some(row) = rows.next()?
        {
            let (text, ocr): (String, String) = (row.get(2)?, row.get(3)?);
            if policy::classify(&text) != policy::Class::Ordinary
                || policy::classify(&ocr) != policy::Class::Ordinary
            {
                continue;
            }
            let id: String = row.get(0)?;
            let created: i64 = row.get(4)?;
            items.push(match reader {
                Reader::Owner => json!({
                    "id": id,
                    "kind": row.get::<_, String>(1)?,
                    "text": text.chars().take(512).collect::<String>(),
                    "created": created,
                    "device": row.get::<_, String>(5)?,
                    "source": row.get::<_, String>(6)?,
                    "label": row.get::<_, String>(7)?,
                }),
                Reader::Agent => json!({
                    "id": id,
                    "created": created,
                    "text": policy::visible(&text).chars().take(512).collect::<String>(),
                }),
            });
        }
        if reader == Reader::Agent {
            return Ok(json!({"items":items}));
        }
        let mut problems = self.index_problems()?;
        if self.archive.is_some() && !self.archive_ready() {
            problems.push(problem(
                sync::STORAGE,
                "Archive storage is not connected. Search works; restoring waits for it.",
            ));
        }
        Ok(json!({"items":items,"problems":problems}))
    }

    /// Unsearchable archive files, as problems.
    fn index_problems(&self) -> Result<Vec<Value>> {
        let (waiting, unreadable): (i64, i64) = self.db.query_row(
            "SELECT count(*) FILTER (WHERE indexed=0),count(*) FILTER (WHERE indexed<0) FROM archives",
            [],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        let unreadable = unreadable + self.scan.unreadable as i64;
        let mut problems = Vec::new();
        if waiting > 0 {
            problems.push(problem(
                "archive_indexing",
                format!("{waiting} archived items are not searchable yet. Maintenance indexes them while archive storage is connected."),
            ));
        }
        if unreadable > 0 {
            problems.push(problem(
                "archive_unreadable",
                format!("{unreadable} archive files cannot be read and are skipped. Check the archive drive."),
            ));
        }
        Ok(problems)
    }

    /// Index archive files that search cannot find yet: items archived before
    /// the index existed and files without a row, such as those of a database
    /// restored from an older copy. Unreadable files are counted and skipped.
    fn index_archive(&mut self, work: &mut Work) -> Result<()> {
        let Some(root) = self.archive.clone().filter(|root| root.is_dir()) else {
            return Ok(());
        };
        if self.scan.unknown.is_none() {
            self.db
                .execute("UPDATE archives SET indexed=0 WHERE indexed<0", [])?;
            let unknown = match self.unknown_files(&root) {
                Err(_) if !root.is_dir() => return Ok(()),
                listed => listed.map_err(|_| {
                    coded(
                        sync::STORAGE,
                        "The archive folder cannot be listed. Check access to it.",
                    )
                })?,
            };
            self.scan = Scan {
                unknown: Some(unknown),
                unreadable: 0,
            };
        }
        let mut budget = INDEX_FILES;
        let waiting = self
            .db
            .prepare("SELECT id,digest FROM archives WHERE indexed=0 LIMIT ?")?
            .query_map([INDEX_FILES as i64 + 1], |r| {
                Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        for (id, hash) in waiting {
            if budget == 0 {
                work.more = true;
                return Ok(());
            }
            budget -= 1;
            match read_archive(&root, &self.key, &id, Some(&hash), ReadMode::Header) {
                Ok((item, _)) => index(&self.db, &id, &hash, &item)?,
                Err(_) if !root.is_dir() => return Ok(()),
                Err(_) => {
                    self.db.execute(
                        "UPDATE archives SET indexed=-1 WHERE id=? AND digest=?",
                        [&id, &hash],
                    )?;
                }
            }
        }
        let unknown = self.scan.unknown.as_mut().context("archive not listed")?;
        let batch = unknown.split_off(unknown.len().saturating_sub(budget));
        work.more |= !unknown.is_empty();
        for id in batch {
            if !self.adopt(&root, &id)? {
                // Storage left mid-batch: list the folder again next time.
                self.scan.unknown = None;
                return Ok(());
            }
        }
        Ok(())
    }

    /// Archive files in `root` without a row.
    fn unknown_files(&self, root: &Path) -> Result<Vec<String>> {
        let mut known = self.db.prepare("SELECT 1 FROM archives WHERE id=?")?;
        let mut ids = Vec::new();
        for entry in fs::read_dir(root)? {
            let name = entry?.file_name();
            let Some(id) = name.to_str().and_then(|name| name.strip_suffix(".clip")) else {
                continue;
            };
            if uuid::Uuid::parse_str(id).is_ok_and(|uuid| uuid.to_string() == id)
                && !known.exists([id])?
            {
                ids.push(id.to_owned());
            }
        }
        Ok(ids)
    }

    /// Index an archive file without a row, or remove it when its item was
    /// deleted by hand. False when storage left meanwhile.
    fn adopt(&mut self, root: &Path, id: &str) -> Result<bool> {
        let path = archive_path(root, id);
        // Rows appear while archiving, and files awaiting removal are gone.
        if self
            .db
            .prepare("SELECT 1 FROM archives WHERE id=?")?
            .exists([id])?
            || self
                .db
                .prepare("SELECT 1 FROM garbage WHERE path=?")?
                .exists([path_str(&path)?])?
        {
            return Ok(true);
        }
        if self
            .db
            .prepare("SELECT 1 FROM tombstones WHERE id=? AND manual")?
            .exists([id])?
        {
            defer(&self.db, &path)?;
            return Ok(true);
        }
        match read_archive(root, &self.key, id, None, ReadMode::Header) {
            Ok((item, hash)) => index(&self.db, id, &hash, &item)?,
            Err(_) if !root.is_dir() => return Ok(false),
            Err(_) => self.scan.unreadable += 1,
        }
        Ok(true)
    }

    /// Restore an archived item into history. It keeps the agent visibility
    /// it was archived with. Replies like `capture`.
    pub fn archive_restore(&mut self, id: &str) -> Result<Value> {
        let hash: String = store::found(
            self.db
                .query_row("SELECT digest FROM archives WHERE id=?", [id], |r| r.get(0)),
            "archived item",
        )?;
        let mut item = self.read_own(id, &hash, ReadMode::Restore).map_err(|_| {
            if self.archive_ready() {
                coded(
                    "error",
                    "The archived copy is damaged and cannot be restored.",
                )
            } else {
                coded(
                    sync::STORAGE,
                    "Archive storage is not connected. Reconnect it.",
                )
            }
        })?;
        let restored = self.capture(&item, Origin::Restore);
        wipe(&mut item);
        restored
    }

    /// Delete an archived item here and, by signed deletion, on every device.
    pub fn archive_delete(&mut self, id: &str) -> Result<Value> {
        check(
            self.db
                .prepare("SELECT 1 FROM archives WHERE id=?")?
                .exists([id])?,
            "not_found",
            "archived item not found",
        )?;
        self.delete(id, true)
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
    impl Store {
        fn native_search(&self, q: &Value) -> Result<Value> {
            self.archive_search(q, Reader::Owner)
        }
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
        // The owner's search matches OCR text too; an agent's never does.
        let ocr = json!({"op":"archive.search","agent":"test","query":"landscape"});
        assert_eq!(store.agent(&agent::request(ocr))?, json!({"items":[]}));
        assert_eq!(
            store.native("archiveSearch", &json!({"query":"landscape"}))?,
            json!({"items":[{"id":id,"kind":"png","text":"pic\u{202e}ture","created":0,
                "device":"test","source":"test","label":""}],"problems":[]})
        );
        let capture = store.agent(&agent::request(
            json!({"op":"archive.restore","agent":"test","purpose":"Review","id":id}),
        ))?;
        let restored = req(&capture, "id")?;
        assert_ne!(id, restored);
        assert_eq!(store.full(restored)?["data"], b64(b"image contents"));
        // The item left history, yet deleting it from the archive still
        // deletes it on every device.
        assert_eq!(
            store.native("archiveDelete", &json!({"id":id}))?,
            json!({"problems":[]})
        );
        assert!(!file.exists());
        assert_eq!(count(&store, "archives")?, 0);
        assert!(
            store
                .db
                .prepare("SELECT 1 FROM pending WHERE op='delete' AND id=?")?
                .exists([&id])?
        );
        for op in ["archiveDelete", "archiveRestore"] {
            let missing = store.native(op, &json!({"id":id})).unwrap_err();
            assert_eq!(code_of(&missing), "not_found");
        }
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
        store.archive_restore(&id)?;
        // Once history no longer holds it, damage blocks restore, but neither
        // search nor other items.
        let mut bytes = fs::read(&file)?;
        bytes[4] ^= 1;
        fs::write(&file, bytes)?;
        assert_eq!(code_of(&store.archive_restore(&id).unwrap_err()), "error");
        let found = store.archive_search(&json!({"query":"pic"}), Reader::Owner)?;
        assert_eq!(found["items"][0]["id"], id);
        let healthy = store.archive_search(&json!({"query":"healthy"}), Reader::Owner)?;
        store.archive_restore(req(&healthy["items"][0], "id")?)?;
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
        store.archive_restore(&id)?;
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

    fn reopen(root: &tempfile::TempDir, store: Store) -> Result<Store> {
        let blobs = store.blobs.clone();
        drop(store);
        let q =
            json!({"db":root.path().join("db"),"blobs":blobs,"device":"test","key":b64([42;32])});
        Ok(Store::open(&q)?.0)
    }
    fn ids(reply: &Value) -> Vec<&str> {
        reply["items"]
            .as_array()
            .unwrap()
            .iter()
            .map(|item| item["id"].as_str().unwrap())
            .collect()
    }
    fn note(store: &mut Store, text: &str, label: &str, created: i64) -> Result<String> {
        let capture = store.capture(
            &json!({"kind":"text","text":text,"label":label,"source":"editor"}),
            Origin::Local,
        )?;
        let id = req(&capture, "id")?.to_owned();
        store.db.execute(
            "UPDATE clips SET created=? WHERE id=?",
            params![created, id],
        )?;
        Ok(id)
    }

    #[test]
    fn search_reads_only_the_index_newest_first_in_pages() -> Result<()> {
        let (root, mut store, image) = archived_store()?;
        let first = note(&mut store, "first note", "", 1)?;
        let second = note(&mut store, "second note", "board", 2)?;
        let short = note(&mut store, "ab", "", 3)?;
        for id in [&image, &first, &second, &short] {
            store.archive_one(id)?;
        }
        // Unplugged storage shows that no query opens a file.
        let archive = store.archive.clone().unwrap();
        fs::rename(&archive, root.path().join("unplugged"))?;
        let search = |store: &Store, q: Value| store.native_search(&q);
        let all = search(&store, json!({}))?;
        assert_eq!(ids(&all), [&short, &second, &first, &image]);
        assert_eq!(codes(&all), [sync::STORAGE]);
        let page = search(&store, json!({"limit":2}))?;
        assert_eq!(ids(&page), [&short, &second]);
        let next = search(
            &store,
            json!({"limit":2,"before":{"created":2,"id":second}}),
        )?;
        assert_eq!(ids(&next), [&first, &image]);
        assert_eq!(
            ids(&search(&store, json!({"query":"NOTE"}))?),
            [&second, &first]
        );
        assert_eq!(ids(&search(&store, json!({"query":"ab"}))?), [&short]);
        assert_eq!(ids(&search(&store, json!({"query":"boa"}))?), [&second]);
        assert_eq!(
            ids(&search(&store, json!({"query":"landscape"}))?),
            [&image]
        );
        assert_eq!(
            search(&store, json!({"query":"second"}))?["items"][0],
            json!({"id":second,"kind":"text","text":"second note","created":2,
                "device":"test","source":"editor","label":"board"})
        );
        let error = store.archive_restore(&first).unwrap_err();
        assert_eq!(code_of(&error), sync::STORAGE);
        fs::rename(root.path().join("unplugged"), &archive)?;
        assert_eq!(codes(&search(&store, json!({}))?), Vec::<&str>::new());
        Ok(())
    }

    #[test]
    fn items_flagged_today_never_leave_the_archive_index() -> Result<()> {
        let (_root, mut store, image) = archived_store()?;
        let note = note(&mut store, "plain note", "", 0)?;
        store.maintain(&unsynced())?;
        store.native("grantArchive", &json!({}))?;
        store.db.execute(
            "UPDATE archives SET text=? WHERE id=?",
            params![TEST_SECRET, image],
        )?;
        store.db.execute(
            "UPDATE archives SET ocr=? WHERE id=?",
            params![TEST_SECRET, note],
        )?;
        for query in ["", "PRIVATE KEY", "note", "pic"] {
            let found = store.archive_search(&json!({"query":query}), Reader::Owner)?;
            assert_eq!(found["items"], json!([]), "{query}");
        }
        let agent = json!({"op":"archive.search","agent":"test","query":"PRIVATE KEY"});
        assert_eq!(store.agent(&agent::request(agent))?, json!({"items":[]}));
        Ok(())
    }

    #[test]
    fn unreadable_files_are_skipped_and_counted() -> Result<()> {
        let (_root, mut store, image) = archived_store()?;
        let note = note(&mut store, "kept note", "", 0)?;
        store.maintain(&unsynced())?;
        assert_eq!(count(&store, "clips")?, 0);
        let file = archive_path(store.archive.as_ref().unwrap(), &image);
        let mut bytes = fs::read(&file)?;
        bytes[4] ^= 1;
        fs::write(&file, bytes)?;
        // Indexed before the damage: found, but only the other one restores.
        let both_found = store.native_search(&json!({}))?;
        let mut found = ids(&both_found);
        found.sort_unstable();
        let mut both = [image.as_str(), note.as_str()];
        both.sort_unstable();
        assert_eq!(found, both);
        assert_eq!(
            code_of(&store.archive_restore(&image).unwrap_err()),
            "error"
        );
        // Indexing again, as after an upgrade, skips and counts it.
        store.db.execute("UPDATE archives SET indexed=0", [])?;
        let result = store.maintain(&unsynced())?;
        assert_eq!(codes(&result), ["archive_unreadable"]);
        assert_eq!(result["more"], false);
        let found = store.native_search(&json!({}))?;
        assert_eq!(ids(&found), [&note]);
        assert_eq!(codes(&found), ["archive_unreadable"]);
        store.archive_restore(&note)?;
        Ok(())
    }

    #[test]
    fn the_index_is_rebuilt_from_archive_files() -> Result<()> {
        let (root, mut store, image) = archived_store()?;
        let deleted = note(&mut store, "deleted elsewhere", "", 0)?;
        store.maintain(&unsynced())?;
        let archive = store.archive.clone().unwrap();
        // A file this installation cannot read is never adopted.
        fs::write(
            archive_path(&archive, &uuid::Uuid::new_v4().to_string()),
            b"not an archive",
        )?;
        // The rows are lost, and another device deleted one item by hand.
        store.db.execute("DELETE FROM archives", [])?;
        store
            .db
            .execute("INSERT INTO tombstones VALUES(?,1,0)", [&deleted])?;
        let mut store = reopen(&root, store)?;
        let result = store.maintain(&unsynced())?;
        assert_eq!(codes(&result), ["archive_unreadable"]);
        assert_eq!(ids(&store.native_search(&json!({}))?), [&image]);
        assert!(!archive_path(&archive, &deleted).exists());
        let restored = store.archive_restore(&image)?;
        assert_eq!(
            store.full(req(&restored, "id")?)?["data"],
            b64(b"image contents")
        );
        Ok(())
    }

    #[test]
    fn a_version_three_archive_is_searchable_after_upgrade() -> Result<()> {
        // Archive files and rows as version 3 wrote them.
        let (root, mut store, image) = archived_store()?;
        store.maintain(&unsynced())?;
        let rows = store
            .db
            .prepare("SELECT id,digest,created FROM archives")?
            .query_map([], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, i64>(2)?,
                ))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        let (blobs, archive) = (store.blobs.clone(), store.archive.clone().unwrap());
        drop(store);
        let path = root.path().join("v3");
        let key = b64([42; 32]);
        let (db, _) = Store::connect(
            &json!({"db":path,"key":key}),
            rusqlite::OpenFlags::default(),
        )?;
        db.execute_batch(include_str!("schema.sql"))?;
        db.execute_batch(include_str!("migrations/0002_local.sql"))?;
        db.execute_batch(include_str!("migrations/0003_sync.sql"))?;
        db.pragma_update(None, "user_version", 3)?;
        for (id, hash, created) in rows {
            db.execute(
                "INSERT INTO archives VALUES(?,?,?)",
                params![id, hash, created],
            )?;
        }
        db.execute(
            "INSERT INTO settings VALUES('paths',?)",
            [serde_json::to_string(&(&blobs, Some(&archive)))?],
        )?;
        drop(db);
        // The archive drive is absent during the upgrade.
        let unplugged = root.path().join("unplugged");
        fs::rename(&archive, &unplugged)?;
        let q = json!({"db":path,"blobs":blobs,"device":"test","key":key});
        let (mut store, _) = Store::open(&q)?;
        assert_eq!(
            store.maintain(&unsynced())?,
            json!({"problems":[],"more":false})
        );
        let waiting = store.native_search(&json!({}))?;
        assert_eq!(waiting["items"], json!([]));
        assert_eq!(codes(&waiting), ["archive_indexing", sync::STORAGE]);
        fs::rename(&unplugged, &archive)?;
        assert_eq!(
            store.maintain(&unsynced())?,
            json!({"problems":[],"more":false})
        );
        let found = store.native_search(&json!({"query":"landscape"}))?;
        assert_eq!(
            found,
            json!({"items":[{"id":image,"kind":"png","text":"pic\u{202e}ture","created":0,
                "device":"test","source":"test","label":""}],"problems":[]})
        );
        let restored = store.archive_restore(&image)?;
        assert_eq!(
            store.full(req(&restored, "id")?)?["data"],
            b64(b"image contents")
        );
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
