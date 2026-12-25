//! Storage files: the encrypted archive and its search index, the cleanup
//! journal, storage moves and maintenance. File work that grows with the
//! data runs between short holds of the history lock, so captures, sync and
//! agents never wait for a slow drive.
use super::*;
use rusqlite::{Connection, OptionalExtension, ToSql, params};
use std::collections::HashSet;
use std::fs::{self, File};
use std::io::{ErrorKind, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::{Arc, PoisonError, TryLockError};
use zeroize::Zeroizing;

const MAX_HEADER: usize = 8 * 1024 * 1024;
const MAX_BLOB: usize = 25 * 1024 * 1024 + 40;
const MAX_FILE: usize = MAX_HEADER + MAX_BLOB + 4;
/// Archive files written or verified per maintenance call.
const ARCHIVE_FILES: usize = 16;
/// Clip content archived or verified per maintenance call, so each call ends
/// soon. The first file of a call always runs, so one larger attachment
/// still makes progress.
const ARCHIVE_BYTES: u64 = 2 * 1024 * 1024;
/// Archive headers one maintenance call reads to index them.
const INDEX_FILES: usize = 64;
/// Clips one maintenance call considers for expiry.
const EXPIRE_BATCH: usize = 256;
/// Journalled files one cleanup batch removes.
const DRAIN_BATCH: i64 = 256;
/// Copy rounds of a storage move before it gives up on a busy history.
const MOVE_ROUNDS: usize = 16;
const CLEANUP_BUSY: &str = "Storage cleanup is in progress. Try again shortly.";

pub(super) fn storage_problem(waiting: i64) -> Value {
    problem(
        sync::STORAGE,
        format!("Reconnect storage. {waiting} items are waiting for it."),
    )
}

pub(super) fn attachment_problem(waiting: i64) -> Value {
    problem(
        sync::STORAGE,
        format!(
            "{waiting} items are waiting for storage. Reconnect the drive or restore the missing files. If the original content can be matched, copying it again also repairs the attachment."
        ),
    )
}

fn deletion_reply(pending: i64) -> Value {
    let problems = if pending > 0 {
        vec![storage_problem(pending)]
    } else {
        Vec::new()
    };
    json!({"problems":problems})
}

/// Preserve database and busy failures, but classify file I/O uniformly.
pub(super) fn write_error(error: anyhow::Error) -> anyhow::Error {
    if error.downcast_ref::<std::io::Error>().is_some() && code_of(&error) == "error" {
        return error.context(Coded {
            code: sync::STORAGE,
            message: "Could not write a file. Check storage access and available space.".into(),
        });
    }
    error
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

/// Progress through files awaiting indexing or reclassification.
#[derive(Default)]
pub(crate) struct Scan {
    /// Files still to index, or None before the folder was listed.
    unknown: Option<Vec<String>>,
    /// Files listed this launch that could not be read.
    unreadable: usize,
    /// Last masked row tried this pass, including missing or damaged files.
    masked_after: i64,
}

/// Who reads archive search results. Agents get visible text only, and their
/// queries never match OCR.
#[derive(PartialEq, Clone, Copy)]
pub(crate) enum Reader {
    Owner,
    Agent,
}

/// The history store, locked only for each step of an operation.
pub(crate) trait Shared {
    fn with<T>(&self, f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T>;
}

/// The app's open history.
struct Global;

impl Shared for Global {
    fn with<T>(&self, f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T> {
        with_store(f)
    }
}

/// A store its caller holds exclusively, such as inside another locked
/// operation.
impl Shared for Mutex<&mut Store> {
    fn with<T>(&self, f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T> {
        let mut store = self
            .lock()
            .map_err(|_| anyhow::anyhow!("restart required after core failure"))?;
        f(&mut store)
    }
}

/// One operation across its lock holds. History reopened in between ends it.
struct Session<'a, S: Shared> {
    shared: &'a S,
    file_work: Arc<Mutex<()>>,
}

impl<'a, S: Shared> Session<'a, S> {
    fn new(shared: &'a S) -> Result<Self> {
        let file_work = shared.with(|store| Ok(store.file_work.clone()))?;
        Ok(Self { shared, file_work })
    }

    fn with<T>(&self, f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T> {
        self.shared.with(|store| {
            check(
                Arc::ptr_eq(&store.file_work, &self.file_work),
                "busy",
                "History was reopened. Try again.",
            )?;
            f(store)
        })
    }
}

/// Operations whose file work runs without the history lock.
pub(crate) fn run(op: &str, q: &Value) -> Result<Value> {
    match op {
        "maintain" => maintain(&Global, q),
        "paths" => move_storage(&Global, q),
        "archiveRestore" => restore(&Global, req(q, "id")?, Reader::Owner),
        _ => Err(coded("invalid", "unknown operation")),
    }
}

/// What file work needs from the store.
struct Files {
    archive: Option<PathBuf>,
    key: Zeroizing<[u8; 32]>,
}

/// Resolve aliases even when the last components have not been created.
/// In particular, SQLite may omit the Windows verbatim prefix on db.path().
fn prospective(path: &Path) -> Result<PathBuf> {
    check(path.is_absolute(), "invalid", "absolute directory required")?;
    for ancestor in path.ancestors() {
        match ancestor.canonicalize() {
            Ok(base) => {
                let tail = path.strip_prefix(ancestor)?;
                check(
                    !tail
                        .components()
                        .any(|c| c == std::path::Component::ParentDir),
                    "invalid",
                    "Cannot resolve a missing parent directory.",
                )?;
                return Ok(base.join(tail));
            }
            Err(e) if e.kind() == ErrorKind::NotFound => continue,
            Err(e) => {
                return Err(anyhow::Error::from(e).context(Coded {
                    code: sync::STORAGE,
                    message: "Cannot check storage folders. Check directory access.".into(),
                }));
            }
        }
    }
    Err(coded(
        sync::STORAGE,
        "Storage is unavailable. Reconnect it.",
    ))
}

fn directory_paths(q: &Value, spool: &Path) -> Result<(PathBuf, Option<PathBuf>)> {
    let blobs = req(q, "blobs")?;
    let archive = q["archive"].as_str().filter(|v| !v.is_empty());
    let a = archive.map(|p| prospective(Path::new(p))).transpose()?;
    check_storage_roots(spool, &prospective(Path::new(blobs))?, a.as_deref())?;
    let blobs = store::dir(blobs)?;
    let archive = archive.map(store::dir).transpose()?;
    check_storage_roots(spool, &blobs, archive.as_deref())?;
    Ok((blobs, archive))
}

fn check_storage_roots(spool: &Path, blobs: &Path, archive: Option<&Path>) -> Result<()> {
    let reserved = prospective(spool)?;
    let inside = |path: &Path| {
        let mut parts = path.components();
        reserved.components().all(|c| {
            parts.next().is_some_and(|p| {
                p == c
                    || (cfg!(any(windows, target_vendor = "apple"))
                        && p.as_os_str().eq_ignore_ascii_case(c.as_os_str()))
            })
        })
    };
    check(
        !inside(blobs) && !archive.is_some_and(inside),
        "invalid",
        "The attachment spool is reserved.",
    )
}

pub(super) fn path_str(path: &Path) -> Result<&str> {
    path.to_str().context("non-Unicode storage path")
}

// The cleanup journal. Each new file is journalled before its first byte is
// written and kept when its transaction commits, so a crash leaves only
// files to remove. A claimed entry is being written or removed without the
// history lock: nothing else creates or removes that file meanwhile.

pub(super) fn defer(db: &Connection, path: &Path) -> Result<()> {
    db.execute(
        "INSERT OR IGNORE INTO garbage(path) VALUES(?)",
        [path_str(path)?],
    )?;
    Ok(())
}

pub(super) fn retain(db: &Connection, path: &Path) -> Result<()> {
    db.execute("DELETE FROM garbage WHERE path=?", [path_str(path)?])?;
    Ok(())
}

fn claimed(db: &Connection, path: &Path) -> Result<bool> {
    Ok(db
        .prepare("SELECT 1 FROM garbage WHERE path=? AND claimed")?
        .exists([path_str(path)?])?)
}

/// A missing name on an unplugged volume is no evidence that the file
/// is gone. Keep its removal journalled until the directory is reachable.
fn confirmed_absent(path: &Path, error: &std::io::Error) -> bool {
    error.kind() == ErrorKind::NotFound && path.parent().is_some_and(Path::is_dir)
}

/// Record one destination before exclusive creation. Never journal an
/// existing file. If interrupted before confirmation, cleanup may remove
/// only an empty reservation, since writing cannot have started.
fn ensure_absent(path: &Path) -> Result<()> {
    match fs::symlink_metadata(path) {
        Ok(_) => Err(coded(sync::STORAGE, "A destination file already exists.")),
        Err(error) if confirmed_absent(path, &error) => Ok(()),
        Err(error) => Err(write_error(error.into())),
    }
}

fn begin_file(db: &Connection, path: &Path, claimed: bool, size: i64) -> Result<()> {
    db.execute(
        "INSERT INTO garbage(path,claimed,spooled,creating) VALUES(?,?,?,1)",
        params![path_str(path)?, claimed, size],
    )?;
    Ok(())
}

fn confirm_file(db: &Connection, path: &Path, created: &std::io::Result<File>) -> Result<()> {
    if created.is_ok() {
        ensure!(
            db.execute(
                "UPDATE garbage SET creating=0 WHERE path=? AND creating",
                [path_str(path)?]
            )? == 1,
            "lost file reservation"
        );
    } else {
        // Lost the exclusive create, so no file at this path belongs to us.
        retain(db, path)?;
    }
    Ok(())
}

fn reserve<S: Shared>(session: &Session<S>, path: &Path) -> Result<File> {
    ensure_absent(path)?;
    session.with(|store| {
        let known = store
            .db
            .prepare("SELECT 1 FROM garbage WHERE path=?")?
            .exists([path_str(path)?])?;
        check(!known, "busy", CLEANUP_BUSY)?;
        begin_file(&store.db, path, true, 0)
    })?;
    let file = create(path);
    session.with(|store| confirm_file(&store.db, path, &file))?;
    file.map_err(|e| write_error(e.into()))
}

/// Leave a claimed file to cleanup.
fn release(db: &Connection, path: &Path) -> Result<()> {
    db.execute(
        "UPDATE garbage SET claimed=0 WHERE path=?",
        [path_str(path)?],
    )?;
    Ok(())
}

fn create(path: &Path) -> std::io::Result<File> {
    File::options().create_new(true).write(true).open(path)
}

fn fill(mut file: File, path: &Path, parts: &[&[u8]]) -> Result<()> {
    for bytes in parts {
        file.write_all(bytes)?;
    }
    file.sync_all()?;
    sync_dir(path)
}

/// Make a new or renamed directory entry durable.
#[cfg(unix)]
pub(super) fn sync_dir(path: &Path) -> Result<()> {
    File::open(path.parent().context("storage path has no parent")?)?.sync_all()?;
    Ok(())
}

/// Windows cannot flush a directory. NTFS journals the entry itself.
#[cfg(not(unix))]
pub(super) fn sync_dir(_path: &Path) -> Result<()> {
    Ok(())
}

/// Charge any new encrypted attachment before writing its first byte,
/// including temporary repairs and rekeys. Until the row switches, the
/// original and the staged file both consume space.
pub(super) fn stage(db: &Connection, path: &Path, sealed: &[u8]) -> Result<i64> {
    check(!claimed(db, path)?, "busy", CLEANUP_BUSY)?;
    let size = if path.parent() == Some(store::spool(db)?.as_path()) {
        let size = sealed.len() as i64;
        check(
            store::spool_used(db)? <= store::SPOOL_LIMIT - size,
            sync::STORAGE,
            "The local attachment spool is full. Reconnect storage.",
        )?;
        size
    } else {
        0
    };
    ensure_absent(path)?;
    // A previous unclaimed removal may already have removed this name.
    retain(db, path)?;
    begin_file(db, path, false, size)?;
    let file = create(path);
    confirm_file(db, path, &file)?;
    fill(file?, path, &[sealed])?;
    Ok(size)
}

/// Replace a file's content while holding the lock: written beside it and
/// renamed over it, so a crash leaves the old or the new file whole and at
/// most a journalled leftover.
pub(super) fn replace(db: &Connection, path: &Path, sealed: &[u8]) -> Result<()> {
    let name = path.file_name().context("storage path has no name")?;
    let written = path.with_file_name(format!(
        "{}.{}",
        name.to_string_lossy(),
        uuid::Uuid::new_v4()
    ));
    stage(db, &written, sealed)?;
    fs::rename(&written, path)?;
    sync_dir(path)?;
    retain(db, &written)
}

/// Remove a journalled file. One already gone counts only while its folder
/// is present, so an unplugged drive keeps it journalled.
fn remove(path: &Path) -> bool {
    match fs::remove_file(path) {
        Ok(()) => true,
        Err(error) => confirmed_absent(path, &error),
    }
}

/// Remove files an operation just journalled, while it holds the lock: at
/// most an attachment and an archive file. Returns how many still wait.
pub(super) fn remove_now(db: &Connection, paths: &[PathBuf]) -> Result<i64> {
    let mut pending = 0;
    for path in paths {
        // A claimed file is cleanup's already.
        if claimed(db, path)? {
            continue;
        }
        if remove(path) {
            retain(db, path)?;
        } else {
            pending += 1;
            db.execute(
                "UPDATE garbage SET tried=? WHERE path=?",
                params![now(), path_str(path)?],
            )?;
        }
    }
    Ok(pending)
}

/// Remove one batch of journalled files without the lock, failed ones last.
/// Returns whether a full batch made progress, so more may wait.
fn drain<S: Shared>(session: &Session<S>) -> Result<bool> {
    let batch = session.with(|store| {
        Ok(store
            .db
            .prepare(
                "UPDATE garbage SET claimed=1 WHERE rowid IN
                   (SELECT rowid FROM garbage WHERE NOT claimed ORDER BY tried,rowid LIMIT ?)
                 RETURNING path,creating",
            )?
            .query_map([DRAIN_BATCH], |r| {
                Ok((r.get::<_, String>(0)?, r.get::<_, bool>(1)?))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?)
    })?;
    let full = batch.len() as i64 == DRAIN_BATCH;
    let outcomes: Vec<(String, bool)> = batch
        .into_iter()
        .map(|(path, creating)| {
            // An unconfirmed reservation cannot own a nonempty file or link.
            let removed = if creating {
                match fs::symlink_metadata(&path) {
                    Ok(m) if !m.is_file() || m.len() != 0 => true,
                    Ok(_) => remove(Path::new(&path)),
                    Err(error) => confirmed_absent(Path::new(&path), &error),
                }
            } else {
                remove(Path::new(&path))
            };
            (path, removed)
        })
        .collect();
    session.with(|store| {
        let tx = store.db.transaction()?;
        for (path, removed) in &outcomes {
            if *removed {
                tx.execute("DELETE FROM garbage WHERE path=?", [path])?;
            } else {
                tx.execute(
                    "UPDATE garbage SET claimed=0,tried=? WHERE path=?",
                    params![now(), path],
                )?;
            }
        }
        tx.commit()?;
        Ok(())
    })?;
    Ok(full && outcomes.iter().any(|(_, removed)| *removed))
}

/// Copy spooled attachments back in bounded batches. Only switch the row
/// after authenticating the source and reading the new file back. The
/// cleanup journal covers a crash before or after this transaction.
fn drain_spool<S: Shared>(session: &Session<S>, files: &Files) -> Result<bool> {
    let ids = session.with(|store| {
        if !store.blobs_ready() {
            return Ok(Vec::new());
        }
        Ok(store
            .db
            .prepare(
                "SELECT id FROM clips WHERE spooled>0 AND spool_after<=?
            ORDER BY spool_after,rowid LIMIT ?",
            )?
            .query_map(params![now(), ARCHIVE_FILES as i64 + 1], |r| {
                r.get::<_, String>(0)
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?)
    })?;
    let mut budget = ARCHIVE_BYTES;
    for id in ids.iter().take(ARCHIVE_FILES) {
        let plan = session.with(|store| {
            let Some(size) = store
                .db
                .query_row(
                    "SELECT spooled FROM clips WHERE id=? AND spooled>0",
                    [id],
                    |r| r.get::<_, i64>(0),
                )
                .optional()?
            else {
                return Ok(None);
            };
            let src = store::attachment(&store.db, &store.blobs, id)?;
            let dest = store.blobs.join(id);
            if store
                .db
                .prepare("SELECT 1 FROM garbage WHERE path=?")?
                .exists([path_str(&dest)?])?
            {
                store.db.execute(
                    "UPDATE clips SET spool_after=? WHERE id=?",
                    params![now() + 60, id],
                )?;
                return Ok(None);
            }
            Ok(Some((size, src, dest)))
        })?;
        let Some((size, src, dest)) = plan else {
            continue;
        };
        if budget != ARCHIVE_BYTES && size as u64 > budget {
            return Ok(true);
        }
        budget = budget.saturating_sub(size as u64);
        let mut created = false;
        let copy = (|| -> Result<()> {
            let bytes = read_limited(File::open(&src)?, MAX_BLOB)?;
            ensure!(bytes.len() as i64 == size, "wrong attachment size");
            drop(Zeroizing::new(decrypt(&files.key, &bytes, id)?));
            let target = reserve(session, &dest)?;
            created = true;
            write_verified(&bytes, target, &dest)
        })();
        let copy = match copy {
            Err(error) if error.downcast_ref::<rusqlite::Error>().is_some() => return Err(error),
            outcome => outcome,
        };
        session.with(|store| {
            let tx = store.db.transaction()?;
            if copy.is_ok()
                && tx
                    .prepare("SELECT 1 FROM clips WHERE id=? AND spooled=?")?
                    .exists(params![id, size])?
            {
                store::retire_attachment(&tx, &store.blobs, id)?;
                tx.execute("UPDATE clips SET spooled=0,spool_after=0 WHERE id=?", [id])?;
                retain(&tx, &dest)?;
            } else if created {
                release(&tx, &dest)?;
            }
            if copy.is_err() {
                // Retain the source. Its row contributes to the persistent
                // storage_unavailable problem until it can be drained.
                tx.execute(
                    "UPDATE clips SET spool_after=? WHERE id=?",
                    params![now() + 60, id],
                )?;
            }
            tx.commit()?;
            Ok(())
        })?;
    }
    Ok(ids.len() > ARCHIVE_FILES)
}

/// Journalled files whose removal failed.
fn pending_removals(db: &Connection) -> Result<i64> {
    Ok(
        db.query_row("SELECT count(*) FROM garbage WHERE tried>0", [], |r| {
            r.get(0)
        })?,
    )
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

pub(super) fn archive_path(root: &Path, id: &str) -> PathBuf {
    root.join(format!("{id}.clip"))
}

#[derive(PartialEq)]
enum ReadMode {
    Header,
    Verify,
    Restore,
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
    read_record(&archive_path(root, id), key, id, expected, mode)
}

fn read_record(
    path: &Path,
    key: &[u8; 32],
    id: &str,
    expected: Option<&str>,
    mode: ReadMode,
) -> Result<(Value, String)> {
    let mut file = File::open(path)?;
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

/// Other IDs of the same capture: replacements published after the relay
/// expired it, what they replaced, and so on.
pub(super) fn lineage(db: &Connection, id: &str) -> Result<Vec<String>> {
    Ok(db
        .prepare(
            "WITH RECURSIVE members(id) AS (SELECT ?1
               UNION SELECT l.id FROM lineage l JOIN members m ON l.replaces=m.id
               UNION SELECT l.replaces FROM lineage l JOIN members m ON l.id=m.id)
             SELECT id FROM members WHERE id!=?1",
        )?
        .query_map([id], |r| r.get(0))?
        .collect::<rusqlite::Result<Vec<_>>>()?)
}

/// Remove a clip, its attachment and, when purged, its archived copy.
/// Returns the files journalled for removal.
pub(super) fn remove_clip(
    db: &Connection,
    blobs: &Path,
    archive: Option<&Path>,
    id: &str,
    purge: bool,
    publish: bool,
) -> Result<Vec<PathBuf>> {
    let mut removed = Vec::new();
    let clip = db
        .query_row("SELECT blob,syncable FROM clips WHERE id=?", [id], |r| {
            Ok((r.get::<_, bool>(0)?, r.get::<_, bool>(1)?))
        })
        .optional()?;
    if let Some((blob, syncable)) = clip {
        if blob {
            removed.push(store::retire_attachment(db, blobs, id)?);
        }
        if !purge && syncable {
            // Do not keep content, or a new clip that was never published.
            // Retain outstanding edits to a relay copy, even while unbound.
            for table in ["pending", "parked"] {
                db.execute(
                    &format!(
                        "UPDATE {table} SET (expired_created,expired_grace,edits)=
                     (SELECT created,grace,CASE WHEN declassified THEN coalesce(edits,?2)|?3 ELSE edits END
                      FROM clips WHERE id=?1)
                     WHERE id=?1 AND op='put' AND coalesce(edits,1)!=0 AND (
                       EXISTS(SELECT 1 FROM versions WHERE id=?1) OR
                       EXISTS(SELECT 1 FROM detached WHERE id=?1))"
                    ),
                    params![id,store::EDIT_LEGACY,store::EDIT_CLEARED],
                )?;
            }
        }
        db.execute("DELETE FROM clips WHERE id=?", [id])?;
        db.execute(
            "DELETE FROM pending WHERE id=? AND op!='delete' AND expired_created IS NULL",
            [id],
        )?;
        db.execute(
            "DELETE FROM parked WHERE id=?1 AND op='put' AND expired_created IS NULL
             AND account=(SELECT account FROM detached WHERE id=?1)",
            [id],
        )?;
        if publish && syncable {
            store::queue_delete(db, id)?;
        }
    }
    if purge && db.execute("DELETE FROM archives WHERE id=?", [id])? > 0 {
        removed.push(archive_path(archive.context("archive unconfigured")?, id));
        if publish && clip.is_none() {
            store::queue_delete(db, id)?;
        }
    }
    for path in &removed {
        defer(db, path)?;
    }
    Ok(removed)
}

/// Bounded archive work of one maintenance call.
struct Work {
    files: usize,
    bytes: u64,
    /// Work was left for the next call.
    more: bool,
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
            repaired: 0,
            waiting: 0,
            error: None,
        }
    }
}

impl Work {
    /// Take `size` bytes of the call's budget, or leave the file for the
    /// next call.
    fn afford(&mut self, size: u64) -> bool {
        if self.files == 0 || (self.files < ARCHIVE_FILES && size > self.bytes) {
            self.more = true;
            return false;
        }
        self.files -= 1;
        self.bytes = self.bytes.saturating_sub(size);
        true
    }

    /// Archive or verify one clip within the call's budget. Returns whether
    /// it is preserved. A failure keeps it in history and backs off its
    /// retries, so other clips keep their turn.
    fn preserve<S: Shared>(
        &mut self,
        session: &Session<S>,
        files: &Files,
        id: &str,
    ) -> Result<bool> {
        let result = preserve(session, files, id, &mut |size| self.afford(size));
        Ok(match result {
            Ok(Some(outcome)) => {
                if outcome == Archived::Repaired {
                    self.repaired += 1;
                }
                session.with(|store| store.retry(id, false))?;
                true
            }
            Ok(None) => false,
            Err(error) => {
                self.error.get_or_insert_with(|| error.to_string());
                session.with(|store| store.retry(id, true))?;
                false
            }
        })
    }
}

/// Fields a preservation receipt vouches for besides the content. A copy
/// whose header differs, such as after a repeated capture moved the date,
/// is written again.
const COVERED: &[&str] = &[
    "kind", "text", "ocr", "created", "device", "source", "label", "purpose",
];

/// An active clip to preserve: the digest of its archived copy, if any, the
/// item as history holds it and its attachment.
struct Plan {
    hash: Option<String>,
    item: Value,
    blob: Option<PathBuf>,
}

/// What verification found in an archive file.
enum Copy {
    /// Authentic, with this header.
    Intact(Value),
    /// Read but not authentic, or truncated.
    Damaged,
    /// Gone while its folder is present.
    Missing,
}

/// What a failed archive read says about the file. Any other read failure,
/// such as missing permission or a drive error, says nothing about the copy
/// and fails, so it never starts a repair.
fn failed_read(root: &Path, error: &anyhow::Error) -> Result<Copy> {
    if !root.is_dir() {
        return Err(coded(sync::STORAGE, "Archive storage is unavailable."));
    }
    match error
        .downcast_ref::<std::io::Error>()
        .map(std::io::Error::kind)
    {
        Some(ErrorKind::NotFound) => Ok(Copy::Missing),
        None | Some(ErrorKind::UnexpectedEof) => Ok(Copy::Damaged),
        Some(_) => Err(coded(
            sync::STORAGE,
            "An archive file cannot be read. Check the archive drive and its permissions.",
        )),
    }
}

fn verify(root: &Path, key: &[u8; 32], id: &str, hash: &str) -> Result<Copy> {
    match read_archive(root, key, id, Some(hash), ReadMode::Verify) {
        Ok((item, _)) => Ok(Copy::Intact(item)),
        Err(error) => failed_read(root, &error),
    }
}

/// Preserve an active clip, or verify its preserved copy. Files are read and
/// written between lock holds. A damaged, missing or outdated copy is
/// replaced from history through a separate file, so the old copy and its
/// manifest entry stay until the new one is verified. None when `afford`
/// declines the work for now, or the clip left history meanwhile.
fn preserve<S: Shared>(
    session: &Session<S>,
    files: &Files,
    id: &str,
    afford: &mut dyn FnMut(u64) -> bool,
) -> Result<Option<Archived>> {
    let root = files.archive.as_deref().context("archive unconfigured")?;
    let Plan {
        hash,
        mut item,
        blob,
    } = session.with(|store| store.plan(id))?;
    let result = preserve_planned(
        session,
        files,
        root,
        id,
        hash,
        &mut item,
        blob.as_deref(),
        afford,
    );
    wipe(&mut item);
    result
}

#[allow(clippy::too_many_arguments)]
fn preserve_planned<S: Shared>(
    session: &Session<S>,
    files: &Files,
    root: &Path,
    id: &str,
    hash: Option<String>,
    item: &mut Value,
    blob: Option<&Path>,
    afford: &mut dyn FnMut(u64) -> bool,
) -> Result<Option<Archived>> {
    let path = archive_path(root, id);
    let (outcome, written) = match &hash {
        None => {
            let size = s(item, "text").len() as u64
                + s(item, "ocr").len() as u64
                + blob.map_or(0, |blob| fs::metadata(blob).map_or(0, |m| m.len()));
            if !afford(size) {
                return Ok(None);
            }
            (Archived::Written, path.clone())
        }
        Some(hash) => {
            if !afford(fs::metadata(&path).map_or(0, |m| m.len())) {
                return Ok(None);
            }
            let outcome = match verify(root, &files.key, id, hash)? {
                Copy::Intact(header)
                    if COVERED.iter().all(|field| header[field] == item[field]) =>
                {
                    session.with(|store| store.damaged(id, hash, false))?;
                    return Ok(Some(Archived::Verified));
                }
                Copy::Intact(_) => Archived::Written,
                Copy::Damaged | Copy::Missing => {
                    session.with(|store| store.damaged(id, hash, true))?;
                    Archived::Repaired
                }
            };
            (outcome, root.join(format!("{id}.replacement")))
        }
    };
    let file = reserve(session, &written)?;
    match write_copy(file, files, &written, id, item, blob) {
        Ok(new) => session
            .with(|store| store.commit_copy(id, hash.as_deref(), &new, item, &written, &path))
            .map(|committed| committed.then_some(outcome)),
        Err(error) => session
            .with(|store| {
                release(&store.db, &written)?;
                remove_now(&store.db, std::slice::from_ref(&written))
            })
            .and(Err(error)),
    }
}

/// Write and read back an archive copy at `path`, after authenticating the
/// attachment it copies. Returns its header digest.
fn write_copy(
    file: File,
    files: &Files,
    path: &Path,
    id: &str,
    item: &mut Value,
    blob: Option<&Path>,
) -> Result<String> {
    let payload = match blob {
        Some(blob) => {
            let payload = read_limited(File::open(blob)?, MAX_BLOB)?;
            Zeroizing::new(decrypt(&files.key, &payload, id).context("damaged attachment")?);
            payload
        }
        None => Vec::new(),
    };
    item["blobDigest"] = json!(digest(&payload));
    let plain = Zeroizing::new(serde_json::to_vec(item)?);
    let header = encrypt(&files.key, &plain, &format!("archive-v1:{id}"))?;
    ensure!(header.len() <= MAX_HEADER, "oversized archive header");
    let hash = digest(&header);
    fill(
        file,
        path,
        &[&(header.len() as u32).to_le_bytes(), &header, &payload],
    )?;
    drop(payload);
    read_record(path, &files.key, id, Some(&hash), ReadMode::Verify)?;
    Ok(hash)
}

/// Clips due for expiry: past retention and grace, unprotected and, while
/// synced, confirmed by the relay's tombstone or long overdue without one
/// unless their upload is still pending.
// Re-check skew even after a lock-free archive write. A concurrent sync
// may have learned about the bad clock while maintenance was in progress.
const DUE: &str = "NOT EXISTS(SELECT 1 FROM settings WHERE k='clockSkew')
    AND checked>=0 AND created<=:cutoff AND grace<=:now AND NOT pinned AND label=''
    AND (NOT syncable OR NOT :sync
      OR EXISTS(SELECT 1 FROM detached d WHERE d.id=clips.id)
      OR EXISTS(SELECT 1 FROM tombstones t WHERE t.id=clips.id)
      OR (created<=:hold AND grace<=:grace_hold AND NOT EXISTS(SELECT 1 FROM pending p WHERE p.id=clips.id)))";

/// The expiry rule of one maintenance call.
struct Due {
    cutoff: i64,
    now: i64,
    sync: bool,
    hold: i64,
    grace_hold: i64,
}

impl Due {
    fn new(cutoff: i64, now: i64, sync: bool) -> Self {
        Self {
            cutoff,
            now,
            sync,
            hold: cutoff - sync::RELAY_HOLD,
            grace_hold: now - sync::RELAY_HOLD,
        }
    }

    fn params(&self) -> Vec<(&'static str, &dyn ToSql)> {
        vec![
            (":cutoff", &self.cutoff),
            (":now", &self.now),
            (":sync", &self.sync),
            (":hold", &self.hold),
            (":grace_hold", &self.grace_hold),
        ]
    }
}

/// Expire history by the local retention setting. While sync is enabled,
/// synced clips wait for the relay's tombstone, but never longer than
/// `RELAY_HOLD` past retention unless an upload is still pending. With an
/// archive, expirable clips are mirrored early so receipts reach the relay
/// before items fall due, and verified once more before removal. Each call
/// is bounded; `more` asks for another soon.
fn maintain<S: Shared>(shared: &S, q: &Value) -> Result<Value> {
    let sync_enabled = q["syncEnabled"]
        .as_bool()
        .ok_or_else(|| coded("invalid", "maintain needs syncEnabled"))?;
    let session = Session::new(shared)?;
    let _running = match session.file_work.try_lock() {
        Ok(guard) => guard,
        Err(TryLockError::Poisoned(poisoned)) => poisoned.into_inner(),
        Err(TryLockError::WouldBlock) => {
            return Err(coded("busy", "Storage work is already running."));
        }
    };
    let time = now();
    let (files, days) = session.with(|store| {
        store.housekeep(time)?;
        Ok((store.snapshot(), store.days()?))
    })?;
    let mut work = Work::default();
    work.more |= drain(&session)?;
    work.more |= drain_spool(&session, &files)?;
    work.more |= recheck_markup(&session, &files)?;
    index_archive(&session, &files, &mut work)?;
    if days > 0 {
        if files.archive.is_some() {
            let (rekeys, more) = session.with(|store| store.reborn(true))?;
            work.more |= more;
            for id in rekeys {
                session.with(|store| store.try_rebirth(&id))?;
            }
            work.waiting += session.with(|store| {
                Ok(store.db.query_row(
                    "SELECT count(*) FROM withdrawals w JOIN clips c USING(id)
                 WHERE c.syncable AND w.failures>0 AND (? OR c.spooled>0)",
                    [store.blobs_ready()],
                    |r| r.get::<_, i64>(0),
                )?)
            })?;
            mirror(&session, &files, &mut work)?;
        }
        let due = Due::new(time - days * DAY, time, sync_enabled);
        expire(&session, &files, &due, &mut work)?;
    }
    work.more |= drain(&session)?;
    session.with(|store| {
        // An expiry tombstone has done its job once the clip is gone.
        store.db.execute(
            "DELETE FROM tombstones WHERE NOT manual
             AND NOT EXISTS(SELECT 1 FROM clips WHERE clips.id=tombstones.id)",
            [],
        )?;
        let mut problems = Vec::new();
        // Failed clips are retried later, so the problem outlives this call.
        let failed: i64 = store.db.query_row(
            "SELECT count(*) FROM clips WHERE archive_failures>0
             AND NOT EXISTS(SELECT 1 FROM archives a WHERE a.id=clips.id)",
            [],
            |r| r.get(0),
        )?;
        if failed > 0 {
            problems.push(problem(
                "archive_failed",
                format!(
                    "Could not preserve {failed} items. They stay in history and are retried. {}",
                    work.error.as_deref().unwrap_or_default()
                )
                .trim_end()
                .to_owned(),
            ));
        }
        if work.repaired > 0 {
            problems.push(repaired_problem(work.repaired));
        }
        // Progress of indexing shows as `more`; only unreadable and damaged
        // files are a problem.
        problems.extend(
            store
                .index_problems()?
                .into_iter()
                .filter(|p| p["code"] == "archive_unreadable"),
        );
        let waiting = work.waiting + pending_removals(&store.db)? + store.waiting_for_storage()?;
        if waiting > 0 {
            let masked = store
                .db
                .prepare("SELECT 1 FROM clips WHERE checked<0")?
                .exists([])?;
            problems.push(if masked {
                attachment_problem(waiting)
            } else {
                storage_problem(waiting)
            });
        }
        Ok(json!({"problems":problems,"more":work.more}))
    })
}

/// A detector upgrade can leave an entire drive of markup to verify.
/// Retry one bounded pass, reading and classifying outside the history lock.
/// A failed file stays masked and reported until a later pass can read it.
fn recheck_markup<S: Shared>(session: &Session<S>, files: &Files) -> Result<bool> {
    let online = session.with(|s| Ok(s.blobs_ready()))?;
    let mut budget = Work::default();
    loop {
        // Fetch just one body at a time. A page of large plain-text
        // fallbacks can alone exceed a mobile extension's memory budget.
        let Some((row, id, kind, text, ocr, path)) = session.with(|s| {
            let next =
                s.db.query_row(
                    "SELECT rowid,id,kind,text,ocr FROM clips
                 WHERE checked<0 AND rowid>?1 AND (?2 OR spooled>0)
                 ORDER BY rowid LIMIT 1",
                    params![s.scan.masked_after, online],
                    |r| {
                        Ok((
                            r.get(0)?,
                            r.get::<_, String>(1)?,
                            r.get::<_, String>(2)?,
                            r.get::<_, String>(3)?,
                            r.get::<_, String>(4)?,
                        ))
                    },
                )
                .optional()?;
            let Some((row, id, kind, text, ocr)) = next else {
                s.scan.masked_after = 0;
                return Ok(None);
            };
            let path = store::attachment(&s.db, &s.blobs, &id)?;
            Ok(Some((row, id, kind, text, ocr, path)))
        })?
        else {
            return Ok(false);
        };
        let size =
            text.len() as u64 + ocr.len() as u64 + fs::metadata(&path).map_or(0, |m| m.len());
        if !budget.afford(size) {
            return Ok(true);
        }
        let verdict = match store::read_attachment_at(&path, &files.key, &id) {
            Ok(data) => {
                let data = Zeroizing::new(data);
                Some((
                    store::verdict(&kind, &text, &ocr, &data),
                    store::digest(&kind, &text, &data),
                ))
            }
            Err(error) if code_of(&error) == sync::STORAGE => None,
            Err(error) => return Err(error),
        };
        session.with(|s| {
            if let Some((class, digest)) = verdict {
                let tx = s.db.transaction()?;
                if tx.execute(
                    "UPDATE clips SET digest=coalesce(digest,?1) WHERE id=?2 AND checked<0",
                    params![digest, id],
                )? == 1
                {
                    Store::apply_verdict(&tx, s.archive.as_deref(), &id, class)?;
                }
                tx.commit()?;
            }
            s.scan.masked_after = row;
            Ok(())
        })?;
    }
}

/// Index archive files that search cannot find yet: items archived before
/// the index existed and files without a row, such as those of a database
/// restored from an older copy. Unreadable files are counted and skipped.
fn index_archive<S: Shared>(session: &Session<S>, files: &Files, work: &mut Work) -> Result<()> {
    let Some(root) = files.archive.as_deref().filter(|root| root.is_dir()) else {
        return Ok(());
    };
    if session.with(|store| Ok(store.scan.unknown.is_none()))? {
        let listed = match list_archive(root) {
            Err(_) if !root.is_dir() => return Ok(()),
            listed => listed.map_err(|_| {
                coded(
                    sync::STORAGE,
                    "The archive folder cannot be listed. Check access to it.",
                )
            })?,
        };
        session.with(|store| {
            store
                .db
                .execute("UPDATE archives SET indexed=0 WHERE indexed<0", [])?;
            let mut known = store.db.prepare("SELECT 1 FROM archives WHERE id=?")?;
            let mut unknown = Vec::new();
            for id in listed {
                if !known.exists([&id])? {
                    unknown.push(id);
                }
            }
            drop(known);
            store.scan.unknown = Some(unknown);
            store.scan.unreadable = 0;
            Ok(())
        })?;
    }
    let waiting = session.with(|store| {
        Ok(store
            .db
            .prepare("SELECT id,digest FROM archives WHERE indexed=0 LIMIT ?")?
            .query_map([INDEX_FILES as i64 + 1], |r| {
                Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?)
    })?;
    work.more |= waiting.len() > INDEX_FILES;
    let read: Vec<_> = waiting
        .into_iter()
        .take(INDEX_FILES)
        .map(|(id, hash)| {
            let item = read_archive(root, &files.key, &id, Some(&hash), ReadMode::Header);
            (id, hash, item)
        })
        .collect();
    let budget = INDEX_FILES - read.len();
    // Failures while storage left say nothing about the files.
    let present = root.is_dir();
    let adopt = session.with(|store| {
        for (id, hash, item) in &read {
            match item {
                Ok((item, _)) => index(&store.db, id, hash, item)?,
                Err(_) if present => {
                    store.db.execute(
                        "UPDATE archives SET indexed=-1 WHERE id=? AND digest=?",
                        [id, hash],
                    )?;
                }
                Err(_) => {}
            }
        }
        if !present {
            return Ok(Vec::new());
        }
        let unknown = store.scan.unknown.as_mut().context("archive not listed")?;
        let batch = unknown.split_off(unknown.len().saturating_sub(budget));
        work.more |= !unknown.is_empty();
        store.adoptable(root, batch)
    })?;
    if adopt.is_empty() {
        return Ok(());
    }
    let read: Vec<_> = adopt
        .into_iter()
        .map(|id| {
            let item = read_archive(root, &files.key, &id, None, ReadMode::Header);
            (id, item)
        })
        .collect();
    let present = root.is_dir();
    session.with(|store| {
        for (id, item) in &read {
            match item {
                Ok((item, hash)) => index(&store.db, id, hash, item)?,
                Err(_) if present => store.scan.unreadable += 1,
                Err(_) => {}
            }
        }
        if !present {
            // List the folder again once storage returns.
            store.scan.unknown = None;
        }
        Ok(())
    })
}

/// IDs of the archive files in `root`.
fn list_archive(root: &Path) -> Result<Vec<String>> {
    let mut ids = Vec::new();
    for entry in fs::read_dir(root)? {
        let name = entry?.file_name();
        let Some(id) = name.to_str().and_then(|name| name.strip_suffix(".clip")) else {
            continue;
        };
        if uuid::Uuid::parse_str(id).is_ok_and(|uuid| uuid.to_string() == id) {
            ids.push(id.to_owned());
        }
    }
    Ok(ids)
}

/// Copy unprotected clips into the archive ahead of expiry. Clips whose
/// preservation failed wait for their retry, and attachments wait for their
/// folder, so neither holds up the others.
fn mirror<S: Shared>(session: &Session<S>, files: &Files, work: &mut Work) -> Result<()> {
    let unarchived = "FROM clips WHERE hoardable AND NOT pinned AND label=''
         AND NOT EXISTS(SELECT 1 FROM archives a WHERE a.id=clips.id)";
    let ids = session.with(|store| {
        let (archive, blobs) = (store.archive_ready(), store.blobs_ready());
        work.waiting += store.db.query_row(
            &format!("SELECT count(*) {unarchived} AND NOT (?1 AND (?2 OR spooled>0 OR NOT blob))"),
            params![archive, blobs],
            |r| r.get::<_, i64>(0),
        )?;
        Ok(store
            .db
            .prepare(&format!(
                "SELECT id {unarchived} AND ?1 AND (?2 OR spooled>0 OR NOT blob) AND archive_after<=?3
                 ORDER BY created LIMIT ?4"
            ))?
            // One more than fits, so a full batch reports `more`.
            .query_map(
                params![archive, blobs, now(), ARCHIVE_FILES as i64 + 1],
                |r| r.get::<_, String>(0),
            )?
            .collect::<rusqlite::Result<Vec<_>>>()?)
    })?;
    for id in ids {
        work.preserve(session, files, &id)?;
    }
    Ok(())
}

fn expire<S: Shared>(
    session: &Session<S>,
    files: &Files,
    due: &Due,
    work: &mut Work,
) -> Result<()> {
    // Clips that need no archive copy go in one hold; the others one by one
    // once their copy is verified.
    let preserve = session.with(|store| {
        let archiving = store.archive.is_some();
        let tx = store.db.transaction()?;
        // One more than fits, so a full batch reports `more`.
        let limit = EXPIRE_BATCH as i64 + 1;
        let mut params = due.params();
        params.push((":limit", &limit));
        params.push((":archiving",&archiving));
        let candidates = tx
            .prepare(&format!(
                "SELECT id,hoardable,EXISTS(SELECT 1 FROM archives a WHERE a.id=clips.id),
                   archive_after>:now AS backing_off
                 FROM clips WHERE {DUE}
                 AND NOT (:archiving AND syncable AND EXISTS(SELECT 1 FROM withdrawals w WHERE w.id=clips.id))
                 ORDER BY backing_off,created LIMIT :limit"
            ))?
            .query_map(&*params, |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, bool>(1)?,
                    r.get::<_, bool>(2)?,
                    r.get::<_, bool>(3)?,
                ))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        work.more |= candidates.len() > EXPIRE_BATCH;
        let mut preserve = Vec::new();
        let mut expired = Vec::new();
        for (id, hoardable, archived, backing_off) in candidates.into_iter().take(EXPIRE_BATCH) {
            if hoardable && archiving {
                // A clip whose preservation failed waits for its retry.
                if !backing_off {
                    preserve.push((id, archived));
                }
            } else {
                remove_clip(
                    &tx,
                    &store.blobs,
                    store.archive.as_deref(),
                    &id,
                    false,
                    false,
                )?;
                expired.push(id);
            }
        }
        tx.commit()?;
        for id in expired {
            store.grants.remove(&id);
        }
        Ok(preserve)
    })?;
    let ready = files.archive.as_deref().is_some_and(Path::is_dir);
    for (id, archived) in preserve {
        if !ready {
            // Unarchived ones were counted by `mirror`.
            if archived {
                work.waiting += 1;
            }
            continue;
        }
        if work.preserve(session, files, &id)? {
            session.with(|store| store.expire_one(&id, due))?;
        }
    }
    Ok(())
}

/// Switch storage folders. Files are copied, flushed and verified by digest
/// without the history lock, round by round until nothing new is left; the
/// switch then commits in the same hold. Old files are cleaned up after.
fn move_storage<S: Shared>(shared: &S, q: &Value) -> Result<Value> {
    let session = Session::new(shared)?;
    let _running = session
        .file_work
        .lock()
        .unwrap_or_else(PoisonError::into_inner);
    let spool = session.with(|store| store::spool(&store.db))?;
    let (blobs, archive) = directory_paths(q, &spool)?;
    session.with(|store| {
        // Claims of an interrupted run; this one holds the file work lock.
        store
            .db
            .execute("UPDATE garbage SET claimed=0 WHERE claimed", [])?;
        Ok(())
    })?;
    clean(&session)?;
    for root in std::iter::once(&blobs).chain(archive.as_ref()) {
        let probe = root.join(uuid::Uuid::new_v4().to_string());
        let file = reserve(&session, &probe)?;
        let written = fill(file, &probe, &[]);
        session.with(|store| release(&store.db, &probe))?;
        written.map_err(write_error)?;
    }
    clean(&session)?;
    let mut copied = HashSet::new();
    for _ in 0..MOVE_ROUNDS {
        let remaining = session.with(|store| {
            let moves = store.moves(&blobs, archive.as_deref())?;
            let remaining: Vec<_> = moves
                .iter()
                .filter(|path| !copied.contains(*path))
                .cloned()
                .collect();
            if remaining.is_empty() {
                store.switch(&blobs, &archive, &moves, &copied)?;
                return Ok(None);
            }
            Ok(Some(remaining))
        })?;
        let Some(remaining) = remaining else {
            while drain(&session)? {}
            let pending = session.with(|store| pending_removals(&store.db))?;
            let problems: Vec<_> = (pending > 0)
                .then(|| storage_problem(pending))
                .into_iter()
                .collect();
            return Ok(json!({"problems":problems}));
        };
        for (src, dest) in remaining {
            let file = reserve(&session, &dest)?;
            copy_verified(&src, file, &dest).context(Coded {
                code: sync::STORAGE,
                message: "Could not copy and verify all files. Check both drives. The previous storage locations are still in use.".into(),
            })?;
            copied.insert((src, dest));
        }
    }
    Err(coded(
        "busy",
        "History kept changing during the storage move. Try again.",
    ))
}

/// Remove every journalled file, or fail while any must wait.
fn clean<S: Shared>(session: &Session<S>) -> Result<()> {
    while drain(session)? {}
    let pending = session.with(|store| {
        Ok(store
            .db
            .query_row("SELECT count(*) FROM garbage", [], |r| r.get::<_, i64>(0))?)
    })?;
    check(
        pending == 0,
        sync::STORAGE,
        &format!(
            "{pending} encrypted files await removal. Reconnect storage and check write access."
        ),
    )
}

/// Copy a file to its new name, flushed and verified on readback.
fn copy_verified(src: &Path, file: File, dest: &Path) -> Result<()> {
    let bytes = read_limited(File::open(src)?, MAX_FILE)?;
    write_verified(&bytes, file, dest)
}
fn write_verified(bytes: &[u8], file: File, dest: &Path) -> Result<()> {
    fill(file, dest, &[bytes])?;
    let expected = digest(bytes);
    ensure!(
        digest(&read_limited(File::open(dest)?, MAX_FILE)?) == expected,
        "copy verification failed"
    );
    Ok(())
}

/// Restore an archived item into history, reading its file without the
/// lock. It keeps the agent visibility it was archived with. Replies like
/// `capture`. An agent's restore of an item that is not ordinary is refused
/// before anything changes.
fn restore<S: Shared>(shared: &S, id: &str, reader: Reader) -> Result<Value> {
    let (root, key, hash) = shared.with(|store| {
        let hash = store.archive_digest(id)?;
        let root = store.archive.clone().ok_or_else(|| {
            coded(
                sync::STORAGE,
                "Archive storage is not connected. Reconnect it.",
            )
        })?;
        Ok((root, store.key.clone(), hash))
    })?;
    let read = read_archive(&root, &key, id, Some(&hash), ReadMode::Restore);
    shared.with(|store| {
        let mut item = match read {
            Ok((item, _)) => item,
            Err(error) => {
                failed_read(&root, &error)?;
                store.damaged(id, &hash, true)?;
                return Err(coded(
                    "error",
                    "The archived copy is damaged and cannot be restored.",
                ));
            }
        };
        let restored = if store.archive_digest(id)? != hash {
            // Deleted meanwhile.
            Err(coded("not_found", "archived item not found"))
        } else if reader == Reader::Agent
            && store.capture_class(&item, Origin::Restore)? != "ordinary"
        {
            Err(coded("refused", "the archived item is not ordinary text"))
        } else {
            store.capture(&item, Origin::Restore)
        };
        wipe(&mut item);
        restored
    })
}

impl Store {
    pub fn storage_paths(db: &Connection, q: &Value) -> Result<(PathBuf, Option<PathBuf>)> {
        // A committed move takes precedence over stale desktop preferences.
        // On iOS the app group container may move between launches.
        let desktop = !cfg!(target_os = "ios");
        let saved = if desktop {
            db.query_row("SELECT v FROM settings WHERE k='paths'", [], |r| {
                r.get::<_, String>(0)
            })
            .optional()?
        } else {
            None
        };
        let spool = store::spool(db)?;
        if let Some(value) = saved {
            let paths: (PathBuf, Option<PathBuf>) = serde_json::from_str(&value)?;
            check_storage_roots(&spool, &paths.0, paths.1.as_deref())?;
            return Ok(paths);
        }
        let paths = directory_paths(q, &spool)?;
        if desktop {
            db.execute(
                "INSERT INTO settings VALUES('paths',?)",
                [serde_json::to_string(&paths)?],
            )?;
        }
        Ok(paths)
    }

    fn snapshot(&self) -> Files {
        Files {
            archive: self.archive.clone(),
            key: self.key.clone(),
        }
    }

    /// Moves of a storage switch from the current folders: (from, to).
    fn moves(&self, blobs: &Path, archive: Option<&Path>) -> Result<Vec<(PathBuf, PathBuf)>> {
        let mut moves = Vec::new();
        if self.blobs != blobs {
            for id in self
                .db
                .prepare("SELECT id FROM clips WHERE blob AND spooled=0")?
                .query_map([], |r| r.get::<_, String>(0))?
            {
                let id = id?;
                moves.push((self.blobs.join(&id), blobs.join(&id)));
            }
        }
        if archive != self.archive.as_deref()
            && let Some(old) = &self.archive
        {
            for id in self
                .db
                .prepare("SELECT id FROM archives")?
                .query_map([], |r| r.get::<_, String>(0))?
            {
                let id = id?;
                let dest = archive.context("select a destination for existing archived items")?;
                moves.push((archive_path(old, &id), archive_path(dest, &id)));
            }
        }
        Ok(moves)
    }

    /// Commit a storage switch. Copies of items that left history meanwhile
    /// go to cleanup.
    fn switch(
        &mut self,
        blobs: &Path,
        archive: &Option<PathBuf>,
        moves: &[(PathBuf, PathBuf)],
        copied: &HashSet<(PathBuf, PathBuf)>,
    ) -> Result<()> {
        let current: HashSet<_> = moves.iter().collect();
        let tx = self.db.transaction()?;
        tx.execute(
            "INSERT OR REPLACE INTO settings VALUES('paths',?)",
            [serde_json::to_string(&(blobs, archive))?],
        )?;
        for file in copied {
            let (src, dest) = file;
            if current.contains(file) {
                retain(&tx, dest)?;
                defer(&tx, src)?;
            } else {
                release(&tx, dest)?;
            }
        }
        tx.commit()?;
        self.blobs = blobs.to_owned();
        if self.archive != *archive {
            self.scan = Scan::default();
        }
        self.archive = archive.clone();
        Ok(())
    }

    /// A history action needs a live row. In particular a retry after
    /// discarding an unchecked local copy must never become archiveDelete.
    pub fn delete(&mut self, id: &str, manual: bool) -> Result<Value> {
        let masked = store::found(
            self.db
                .query_row("SELECT checked<0 FROM clips WHERE id=?", [id], |r| {
                    r.get::<_, bool>(0)
                }),
            "history clip",
        )?;
        if !masked {
            return Ok(deletion_reply(self.delete_now(id, manual, manual)?));
        }
        // Storage loss is local. Discard only this row and its
        // unsent edits, leaving the archive and peers untouched.
        let tx = self.db.transaction()?;
        tx.execute("DELETE FROM pending WHERE id=? AND op='put'", [id])?;
        tx.execute("DELETE FROM parked WHERE id=? AND op='put'", [id])?;
        // A deferred expiry can now run without the attachment.
        tx.execute(
            "UPDATE unapplied SET retry_at=0 WHERE id=? AND reason=?",
            params![id, sync::STORAGE],
        )?;
        let paths = remove_clip(&tx, &self.blobs, self.archive.as_deref(), id, false, false)?;
        tx.commit()?;
        self.grants.remove(id);
        Ok(deletion_reply(remove_now(&self.db, &paths)?))
    }

    pub(super) fn blobs_ready(&self) -> bool {
        self.blobs.is_dir()
    }

    pub(super) fn archive_ready(&self) -> bool {
        self.archive.as_deref().is_some_and(Path::is_dir)
    }

    pub fn delete_remote(&mut self, id: &str, manual: bool) -> Result<()> {
        // An unplugged volume must not block processing further tombstones.
        // Pending removals remain journalled and reported by maintenance.
        self.delete_now(id, manual, false)?;
        Ok(())
    }

    /// Remove a clip and its files now. Returns how many files wait. A
    /// manual deletion covers the whole lineage of the capture; a published
    /// one is sent for every member, so archives that hold only one purge it.
    fn delete_now(&mut self, id: &str, purge: bool, publish: bool) -> Result<i64> {
        let tx = self.db.transaction()?;
        let members = if purge { lineage(&tx, id)? } else { Vec::new() };
        let mut paths = Vec::new();
        for member in std::iter::once(id).chain(members.iter().map(String::as_str)) {
            // Neither a peer's withdrawal nor a relay expiry may delete
            // this device's private copy. Check every member, including
            // withdrawn IDs waiting to be republished. A local owner can
            // still delete the selected private clip.
            if (!publish || member!=id) && tx.prepare(
                "SELECT 1 FROM clips c WHERE id=? AND (NOT syncable OR EXISTS(SELECT 1 FROM withdrawals w WHERE w.id=c.id))"
            )?.exists([member])? {
                continue;
            }
            paths.extend(remove_clip(
                &tx,
                &self.blobs,
                self.archive.as_deref(),
                member,
                purge,
                publish,
            )?);
            if publish && member != id {
                store::ensure_deletion(&tx, member)?;
            }
        }
        tx.commit()?;
        for member in std::iter::once(id).chain(members.iter().map(String::as_str)) {
            self.grants.remove(member);
        }
        remove_now(&self.db, &paths)
    }

    fn housekeep(&mut self, time: i64) -> Result<()> {
        self.slots.prune(time);
        self.grants.retain(|_, expires| *expires > time);
        let trusted = !self.clock_skewed()?;
        if trusted {
            self.prune_audit(time)?;
        }
        let tx = self.db.transaction()?;
        if trusted {
            tx.execute(
                "DELETE FROM vault WHERE created<=?",
                [time - store::VAULT_DAYS * DAY],
            )?;
        }
        tx.execute(
            "DELETE FROM epochs WHERE NOT EXISTS(
                SELECT 1 FROM vault WHERE vault.epoch=epochs.epoch
            )",
            [],
        )?;
        // Claims of an interrupted run; this one holds the file work lock.
        tx.execute("UPDATE garbage SET claimed=0 WHERE claimed", [])?;
        tx.commit()?;
        Ok(())
    }

    fn plan(&self, id: &str) -> Result<Plan> {
        ensure!(
            self.db
                .prepare("SELECT 1 FROM clips WHERE id=? AND hoardable")?
                .exists([id])?,
            "ineligible for preservation"
        );
        let hash = self
            .db
            .query_row("SELECT digest FROM archives WHERE id=?", [id], |r| {
                r.get::<_, String>(0)
            })
            .optional()?;
        let (item, blob) = self.metadata(id)?;
        Ok(Plan {
            hash,
            item,
            blob: blob
                .then(|| store::attachment(&self.db, &self.blobs, id))
                .transpose()?,
        })
    }

    /// Record whether verification found an archived copy damaged or missing.
    /// Kept until the copy verifies or is replaced, so it stays reported.
    fn damaged(&self, id: &str, hash: &str, damaged: bool) -> Result<()> {
        self.db.execute(
            "UPDATE archives SET damaged=? WHERE id=? AND digest=?",
            params![damaged, id, hash],
        )?;
        Ok(())
    }

    /// Back off retries of a clip that could not be preserved, or reset them.
    fn retry(&self, id: &str, failed: bool) -> Result<()> {
        if failed {
            self.db.execute(
                "UPDATE clips SET archive_failures=archive_failures+1,
                   archive_after=?2+min(60<<min(archive_failures,10),?3) WHERE id=?1",
                params![id, now(), DAY],
            )?;
        } else {
            self.db.execute(
                "UPDATE clips SET archive_failures=0,archive_after=0
                 WHERE id=? AND archive_failures>0",
                [id],
            )?;
        }
        Ok(())
    }

    /// Commit a copy written at `written` as the archived copy at `path`, if
    /// history still holds the clip and the manifest still names `old`;
    /// otherwise leave it to cleanup. A replacement is renamed over the old
    /// copy before the manifest changes: after a crash in between, the
    /// manifest's digest rejects the new file, and it is written again.
    /// Returns whether the copy was committed.
    fn commit_copy(
        &mut self,
        id: &str,
        old: Option<&str>,
        hash: &str,
        item: &Value,
        written: &Path,
        path: &Path,
    ) -> Result<bool> {
        let tx = self.db.transaction()?;
        let current = tx
            .prepare("SELECT 1 FROM clips WHERE id=? AND hoardable")?
            .exists([id])?
            && tx
                .query_row("SELECT digest FROM archives WHERE id=?", [id], |r| {
                    r.get::<_, String>(0)
                })
                .optional()?
                .as_deref()
                == old;
        if !current {
            release(&tx, written)?;
            tx.commit()?;
            return Ok(false);
        }
        if written != path {
            if let Err(error) = fs::rename(written, path) {
                release(&tx, written)?;
                tx.commit()?;
                return Err(error.into());
            }
            sync_dir(path)?;
            tx.execute("DELETE FROM archives WHERE id=?", [id])?;
        }
        index(&tx, id, hash, item)?;
        retain(&tx, written)?;
        tx.commit()?;
        Ok(true)
    }

    /// Remove a clip whose copy was verified, if it is still due.
    fn expire_one(&mut self, id: &str, due: &Due) -> Result<()> {
        let tx = self.db.transaction()?;
        let mut named = due.params();
        named.push((":id", &id));
        let still = tx
            .prepare(&format!(
                "SELECT 1 FROM clips WHERE id=:id AND {DUE}
                 AND EXISTS(SELECT 1 FROM archives a WHERE a.id=clips.id)"
            ))?
            .exists(&*named)?;
        if still {
            remove_clip(&tx, &self.blobs, self.archive.as_deref(), id, false, false)?;
        }
        tx.commit()?;
        if still {
            self.grants.remove(id);
        }
        Ok(())
    }

    /// Preserve or verify one clip while the caller holds the store, as
    /// sync's receipts do.
    pub fn archive_one(&mut self, id: &str) -> Result<Archived> {
        let files = self.snapshot();
        let shared = Mutex::new(self);
        let session = Session::new(&shared)?;
        preserve(&session, &files, id, &mut |_| true)?
            .ok_or_else(|| coded("busy", "The clip changed while it was archived."))
    }

    /// Check the preserved copy behind a receipt. A copy that cannot be read
    /// right now is unavailable, never lost.
    pub(super) fn preserved(&mut self, id: &str) -> Result<Preserved> {
        let Some(root) = self.archive.clone().filter(|root| root.is_dir()) else {
            return Ok(Preserved::Unavailable);
        };
        let active = self
            .db
            .prepare("SELECT 1 FROM clips WHERE id=? AND hoardable")?
            .exists([id])?;
        if active {
            return match self.archive_one(id) {
                Ok(Archived::Repaired) => Ok(Preserved::Repaired),
                Ok(_) => Ok(Preserved::Verified),
                Err(error) if !root.is_dir() || code_of(&error) == sync::STORAGE => {
                    Ok(Preserved::Unavailable)
                }
                Err(error) => Err(error),
            };
        }
        let hash = self.archive_digest(id)?;
        Ok(match verify(&root, &self.key, id, &hash) {
            Ok(Copy::Intact(_)) => {
                self.damaged(id, &hash, false)?;
                Preserved::Verified
            }
            Ok(Copy::Damaged | Copy::Missing) => {
                self.damaged(id, &hash, true)?;
                Preserved::Lost
            }
            Err(_) => Preserved::Unavailable,
        })
    }

    fn archive_digest(&self, id: &str) -> Result<String> {
        store::found(
            self.db.query_row(
                "SELECT digest FROM archives WHERE id=?1 AND NOT EXISTS(
                  SELECT 1 FROM clips WHERE id=?1 AND private)",
                [id],
                |r| r.get(0),
            ),
            "archived item",
        )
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
             AND NOT EXISTS(SELECT 1 FROM clips WHERE clips.id=archives.id AND private)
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
            "SELECT count(*) FILTER (WHERE indexed=0),count(*) FILTER (WHERE indexed<0 OR damaged)
             FROM archives",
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
                format!("{unreadable} archive files are damaged, missing or unreadable. Check the archive drive."),
            ));
        }
        Ok(problems)
    }

    /// Of archive files listed without a row, those to read: not archived
    /// meanwhile and not awaiting removal. Files of items deleted by hand on
    /// another device are removed instead.
    fn adoptable(&self, root: &Path, ids: Vec<String>) -> Result<Vec<String>> {
        let mut known = self.db.prepare("SELECT 1 FROM archives WHERE id=?")?;
        let mut journalled = self.db.prepare("SELECT 1 FROM garbage WHERE path=?")?;
        let mut deleted = self
            .db
            .prepare("SELECT 1 FROM tombstones WHERE id=? AND manual")?;
        let mut adopt = Vec::new();
        for id in ids {
            let path = archive_path(root, &id);
            if known.exists([&id])? || journalled.exists([path_str(&path)?])? {
                continue;
            }
            if deleted.exists([&id])? {
                defer(&self.db, &path)?;
            } else {
                adopt.push(id);
            }
        }
        Ok(adopt)
    }

    /// Restore an archived item while the caller holds the store, as an
    /// agent request does.
    pub fn archive_restore(&mut self, id: &str, reader: Reader) -> Result<Value> {
        restore(&Mutex::new(self), id, reader)
    }

    /// Delete an archived item here and, by signed deletion, on every device.
    pub fn archive_delete(&mut self, id: &str) -> Result<Value> {
        self.archive_digest(id)?;
        Ok(deletion_reply(self.delete_now(id, true, true)?))
    }
}

#[cfg(test)]
impl Store {
    pub fn maintain(&mut self, q: &Value) -> Result<Value> {
        maintain(&Mutex::new(self), q)
    }

    pub fn paths(&mut self, q: &Value) -> Result<Value> {
        move_storage(&Mutex::new(self), q)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn deferred_markup_checks_are_bounded_and_get_past_unreadable_files() -> Result<()> {
        let (root, mut store) = test_store();
        let mut ids = Vec::new();
        for n in 0..=ARCHIVE_FILES {
            let item=store.native("capture",&json!({"kind":"html","text":format!("entry {n}"),"source":"app","data":b64(format!("<b>{n}</b>"))}))?;
            ids.push(req(&item, "id")?.to_owned());
        }
        let away = root.path().join("unplugged");
        fs::rename(&store.blobs, &away)?;
        store
            .db
            .execute("UPDATE clips SET checked=0,digest=NULL", [])?;
        store.reclassify()?;
        assert_eq!(store.maintain(&unsynced())?["more"], false);
        fs::rename(&away, &store.blobs)?;
        let first = store.blobs.join(&ids[0]);
        let missing = root.path().join("missing");
        fs::rename(&first, &missing)?;
        let waiting = |s: &Store| {
            s.db.query_row(
                "SELECT count(*) FROM clips WHERE checked<0 AND private",
                [],
                |r| r.get::<_, i64>(0),
            )
        };
        assert_eq!(store.maintain(&unsynced())?["more"], true);
        assert_eq!(waiting(&store)?, 2);
        assert_eq!(store.maintain(&unsynced())?["more"], false);
        assert_eq!(waiting(&store)?, 1);
        fs::rename(missing, first)?;
        assert_eq!(store.maintain(&unsynced())?["more"], false);
        assert_eq!(waiting(&store)?, 0);
        assert!(
            !store
                .db
                .prepare("SELECT 1 FROM clips WHERE digest IS NULL")?
                .exists([])?
        );
        Ok(())
    }

    #[test]
    fn spool_is_reserved_at_open_and_on_path_changes() -> Result<()> {
        let home = tempfile::tempdir()?;
        let root = home.path();
        let db = root.join("history");
        let spool = root.join("history.spool");
        let mut options = json!({"db":db,"blobs":spool,"device":"test","key":b64([42;32])});
        assert_eq!(
            code_of(&Store::open(&options).err().context("unexpected open")?),
            "invalid"
        );
        assert!(!spool.exists());
        options["blobs"] = json!(root.join("blobs"));
        let (mut store, _) = Store::open(&options)?;
        assert_eq!(
            code_of(
                &store
                    .paths(&json!({"blobs":store.blobs,"archive":spool}))
                    .unwrap_err()
            ),
            "invalid"
        );
        assert_eq!(
            code_of(
                &store
                    .paths(&json!({"blobs":spool.join("subdir")}))
                    .unwrap_err()
            ),
            "invalid"
        );
        assert_ne!(store.blobs, spool);
        assert!(!spool.exists());
        #[cfg(unix)]
        {
            let alias = root.join("alias");
            std::os::unix::fs::symlink(root, &alias)?;
            let other = root.join("unused");
            let err = store
                .paths(&json!({"blobs":other, "archive":alias.join("history.spool/rogue")}))
                .unwrap_err();
            assert_eq!(code_of(&err), "invalid");
            assert!(!spool.exists() && !other.exists());
            let moved = alias.join("valid");
            store.paths(&json!({"blobs":moved}))?;
            assert_eq!(store.storage()?["blobs"], json!(moved.canonicalize()?));
        }
        Ok(())
    }

    #[test]
    fn staging_on_an_unplugged_drive_preserves_a_pending_removal() -> Result<()> {
        let (root, mut store) = test_store();
        let target = store.blobs.join("retired");
        fs::write(&target, b"previous attachment")?;
        defer(&store.db, &target)?;
        let away = root.path().join("unplugged");
        fs::rename(&store.blobs, &away)?;
        let error = stage(&store.db, &target, b"replacement").unwrap_err();
        assert_eq!(count(&store, "garbage")?, 1);
        assert_eq!(code_of(&error), sync::STORAGE);
        fs::rename(&away, &store.blobs)?;
        store.maintain(&unsynced())?;
        assert!(!target.exists());
        assert_eq!(count(&store, "garbage")?, 0);
        Ok(())
    }

    #[test]
    fn storage_cleanup_and_creation_errors_report_unavailable() -> Result<()> {
        let (root, mut store) = test_store();
        let absent = root.path().join("unplugged");
        let target = absent.join("image");
        let shared = Mutex::new(&mut store);
        let session = Session::new(&shared)?;
        assert_eq!(
            code_of(&reserve(&session, &target).unwrap_err()),
            sync::STORAGE
        );
        session.with(|db| defer(&db.db, &target))?;
        assert_eq!(code_of(&clean(&session).unwrap_err()), sync::STORAGE);
        Ok(())
    }

    #[test]
    fn failed_move_never_cleans_unvisited_destinations() -> Result<()> {
        let (root, mut store, _) = archived_store()?;
        store.capture(
            &json!({"kind":"png","source":"test","data":b64(b"second")}),
            Origin::Local,
        )?;
        let dest = root.path().join("moved");
        fs::create_dir(&dest)?;
        let moves = store.moves(&dest, store.archive.as_deref())?;
        fs::rename(&moves[0].0, root.path().join("unreadable"))?;
        fs::write(&moves[1].1, b"already here")?;
        let original = store.blobs.clone();
        let failed = store
            .paths(&json!({"blobs":dest,"archive":store.archive}))
            .unwrap_err();
        assert_eq!(code_of(&failed), sync::STORAGE);
        assert_eq!(store.blobs, original);
        store.maintain(&json!({"syncEnabled":true}))?;
        assert_eq!(fs::read(&moves[1].1)?, b"already here");
        Ok(())
    }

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
    fn history_delete_requires_an_active_clip_even_when_archived() -> Result<()> {
        let (_root, mut store, id) = archived_store()?;
        store.maintain(&unsynced())?;
        let path = archive_path(store.archive.as_ref().unwrap(), &id);
        for missing in [&id, &uuid::Uuid::new_v4().to_string()] {
            let error = store.native("delete", &json!({"id":missing})).unwrap_err();
            assert_eq!(code_of(&error), "not_found");
        }
        assert!(path.is_file());
        assert_eq!(count(&store, "pending")?, 0);
        store.native("archiveDelete", &json!({"id":id}))?;
        assert!(!path.exists());
        assert_eq!(count(&store, "pending")?, 1);
        Ok(())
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
        let restore = agent::request(
            json!({"op":"archive.restore","agent":"test","purpose":"Review","id":id}),
        );
        let capture = store.agent(&restore)?;
        let restored = req(&capture, "id")?;
        assert_ne!(id, restored);
        // A retry restores nothing twice.
        let clips = count(&store, "clips")?;
        assert_eq!(store.agent(&restore)?, capture);
        assert_eq!(count(&store, "clips")?, clips);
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
        let missing = store
            .native("archiveDelete", &json!({"id":id}))
            .unwrap_err();
        assert_eq!(code_of(&missing), "not_found");
        assert_eq!(
            code_of(&store.archive_restore(&id, Reader::Owner).unwrap_err()),
            "not_found"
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
        store.archive_restore(&id, Reader::Owner)?;
        // Once history no longer holds it, damage blocks restore, but neither
        // search nor other items.
        let mut bytes = fs::read(&file)?;
        bytes[4] ^= 1;
        fs::write(&file, bytes)?;
        assert_eq!(
            code_of(&store.archive_restore(&id, Reader::Owner).unwrap_err()),
            "error"
        );
        let found = store.archive_search(&json!({"query":"pic"}), Reader::Owner)?;
        assert_eq!(found["items"][0]["id"], id);
        let healthy = store.archive_search(&json!({"query":"healthy"}), Reader::Owner)?;
        store.archive_restore(req(&healthy["items"][0], "id")?, Reader::Owner)?;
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
        store.archive_restore(&id, Reader::Owner)?;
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
        let error = store.archive_restore(&first, Reader::Owner).unwrap_err();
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
            code_of(&store.archive_restore(&image, Reader::Owner).unwrap_err()),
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
        store.archive_restore(&note, Reader::Owner)?;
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
        let restored = store.archive_restore(&image, Reader::Owner)?;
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
        let restored = store.archive_restore(&image, Reader::Owner)?;
        assert_eq!(
            store.full(req(&restored, "id")?)?["data"],
            b64(b"image contents")
        );
        Ok(())
    }

    /// Replace a file with a FIFO, so reading it waits until the test writes
    /// the returned bytes.
    #[cfg(unix)]
    fn block(path: &Path) -> Result<Vec<u8>> {
        let bytes = fs::read(path)?;
        fs::remove_file(path)?;
        let made = std::process::Command::new("mkfifo").arg(path).status()?;
        ensure!(made.success(), "mkfifo failed");
        Ok(bytes)
    }

    /// Run `work` on another thread and, once it reads the blocked file,
    /// use the history through the same store lock. Then release the file.
    #[cfg(unix)]
    fn act_during(
        store: &mut Store,
        fifo: &Path,
        bytes: &[u8],
        act: impl FnOnce(&mut Store) -> Result<Value>,
        work: impl FnOnce(&Mutex<&mut Store>) -> Result<Value> + Send,
    ) -> Result<(Result<Value>, Value)> {
        use std::time::{Duration, Instant};
        let shared = Mutex::new(store);
        let (opened, writer) = std::sync::mpsc::channel();
        let path = fifo.to_owned();
        // Opening for writing waits until the worker opens the file to read.
        std::thread::spawn(move || opened.send(File::options().write(true).open(path)));
        std::thread::scope(|scope| {
            let worker = scope.spawn(|| work(&shared));
            let mut file = writer
                .recv_timeout(Duration::from_secs(10))
                .context("the worker never read the file")??;
            let deadline = Instant::now() + Duration::from_secs(5);
            let acted = loop {
                if let Ok(mut store) = shared.try_lock() {
                    break act(&mut store);
                }
                if Instant::now() > deadline {
                    break Err(anyhow::anyhow!("history stayed locked during file work"));
                }
                std::thread::sleep(Duration::from_millis(5));
            };
            file.write_all(bytes)?;
            drop(file);
            let worked = worker
                .join()
                .map_err(|_| anyhow::anyhow!("worker panicked"))??;
            Ok((acted, worked))
        })
    }

    #[cfg(unix)]
    #[test]
    fn history_stays_usable_while_maintenance_reads_a_slow_file() -> Result<()> {
        let (_root, mut store, id) = archived_store()?;
        let fifo = store.blobs.join(&id);
        let bytes = block(&fifo)?;
        let capture = json!({"kind":"text","text":"during maintenance","source":"test"});
        let (captured, result) = act_during(
            &mut store,
            &fifo,
            &bytes,
            |store| store.capture(&capture, Origin::Native),
            |shared| maintain(shared, &unsynced()),
        )?;
        let captured = captured?;
        assert_eq!(result, json!({"problems":[],"more":false}));
        // Archived from the slow file and expired; the capture stays.
        assert!(store.full(&id).is_err());
        assert_eq!(
            store.full(req(&captured, "id")?)?["text"],
            "during maintenance"
        );
        let restored = store.archive_restore(&id, Reader::Owner)?;
        assert_eq!(
            store.full(req(&restored, "id")?)?["data"],
            b64(b"image contents")
        );
        Ok(())
    }

    #[cfg(unix)]
    #[test]
    fn history_stays_usable_while_storage_moves() -> Result<()> {
        let (root, mut store, id) = archived_store()?;
        let fifo = store.blobs.join(&id);
        let bytes = block(&fifo)?;
        let moved = root.path().join("moved");
        let paths = json!({"blobs":moved,"archive":store.archive});
        let capture =
            json!({"kind":"png","text":"during move","source":"test","data":b64(b"new image")});
        let (captured, result) = act_during(
            &mut store,
            &fifo,
            &bytes,
            |store| store.capture(&capture, Origin::Native),
            |shared| move_storage(shared, &paths),
        )?;
        let captured = captured?;
        assert_eq!(result, json!({"problems":[]}));
        assert_eq!(store.blobs, fs::canonicalize(&moved)?);
        // The attachment captured mid-move moved too.
        assert_eq!(store.full(&id)?["data"], b64(b"image contents"));
        assert_eq!(
            store.full(req(&captured, "id")?)?["data"],
            b64(b"new image")
        );
        assert_eq!(fs::read_dir(&moved)?.count(), 2);
        assert_eq!(count(&store, "garbage")?, 0);
        Ok(())
    }

    #[cfg(unix)]
    #[test]
    fn an_image_deleted_while_storage_moves_leaves_no_copy() -> Result<()> {
        let (root, mut store, id) = archived_store()?;
        let kept = store.capture(
            &json!({"kind":"png","source":"test","data":b64(b"kept image")}),
            Origin::Local,
        )?;
        let kept = req(&kept, "id")?;
        let old = store.blobs.clone();
        let fifo = old.join(&id);
        let bytes = block(&fifo)?;
        let moved = root.path().join("moved");
        let paths = json!({"blobs":moved,"archive":store.archive});
        let (deleted, result) = act_during(
            &mut store,
            &fifo,
            &bytes,
            |store| store.delete(&id, true),
            |shared| move_storage(shared, &paths),
        )?;
        assert_eq!(deleted?, json!({"problems":[]}));
        assert_eq!(result, json!({"problems":[]}));
        assert_eq!(store.full(kept)?["data"], b64(b"kept image"));
        assert!(!old.join(&id).exists() && !moved.join(&id).exists());
        assert_eq!(fs::read_dir(&moved)?.count(), 1);
        assert_eq!(count(&store, "garbage")?, 0);
        Ok(())
    }

    #[test]
    fn expiry_and_cleanup_are_bounded_per_call() -> Result<()> {
        let (root, mut store) = test_store();
        for n in 0..=EXPIRE_BATCH {
            note(&mut store, &format!("expiring {n}"), "", 0)?;
        }
        for n in 0..=2 * DRAIN_BATCH {
            let gone = root.path().join(format!("gone {n}"));
            store
                .db
                .execute("INSERT INTO garbage(path) VALUES(?)", [path_str(&gone)?])?;
        }
        assert_eq!(store.maintain(&unsynced())?["more"], true);
        assert_eq!(count(&store, "clips")?, 1);
        assert_eq!(count(&store, "garbage")?, 1);
        assert_eq!(
            store.maintain(&unsynced())?,
            json!({"problems":[],"more":false})
        );
        assert_eq!(count(&store, "clips")? + count(&store, "garbage")?, 0);
        Ok(())
    }

    fn archived_digest(store: &Store, id: &str) -> Result<String> {
        store.archive_digest(id)
    }

    #[test]
    fn a_failed_repair_keeps_the_previous_copy() -> Result<()> {
        let (root, mut store) = test_store();
        store.paths(&json!({"blobs":store.blobs,"archive":root.path().join("archive")}))?;
        let capture = store.capture(
            &json!({"kind":"png","text":"kept","source":"test","data":b64(b"image")}),
            Origin::Local,
        )?;
        let id = req(&capture, "id")?.to_owned();
        assert_eq!(store.archive_one(&id)?, Archived::Written);
        let file = archive_path(store.archive.as_ref().unwrap(), &id);
        let hash = archived_digest(&store, &id)?;
        // The attachment in history is gone too, so no replacement can be made.
        let blob = store.blobs.join(&id);
        let away = root.path().join("away");
        fs::rename(&blob, &away)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&file, fs::Permissions::from_mode(0o000))?;
            // Only meaningful where permissions bind the test user.
            if File::open(&file).is_err() {
                let error = store.archive_one(&id).unwrap_err();
                assert_eq!(code_of(&error), sync::STORAGE);
                assert!(matches!(store.preserved(&id)?, Preserved::Unavailable));
            }
            fs::set_permissions(&file, fs::Permissions::from_mode(0o600))?;
            assert_eq!(archived_digest(&store, &id)?, hash);
        }
        // Damage starts a repair, which fails without its source and keeps
        // the damaged copy and its manifest entry, reported as damaged.
        let mut bytes = fs::read(&file)?;
        *bytes.last_mut().unwrap() ^= 1;
        fs::write(&file, &bytes)?;
        assert!(store.archive_one(&id).is_err());
        assert_eq!(fs::read(&file)?, bytes);
        assert_eq!(archived_digest(&store, &id)?, hash);
        let problems = store.native_search(&json!({}))?;
        assert_eq!(codes(&problems), ["archive_unreadable"]);
        // With its source back, the replacement verifies and takes its place.
        fs::rename(&away, &blob)?;
        assert_eq!(store.archive_one(&id)?, Archived::Repaired);
        assert_ne!(archived_digest(&store, &id)?, hash);
        assert_eq!(store.archive_one(&id)?, Archived::Verified);
        assert_eq!(codes(&store.native_search(&json!({}))?), Vec::<&str>::new());
        assert_eq!(fs::read_dir(store.archive.as_ref().unwrap())?.count(), 1);
        assert_eq!(count(&store, "garbage")?, 0);
        Ok(())
    }

    #[test]
    fn a_repeated_capture_updates_the_archived_date() -> Result<()> {
        let (root, mut store) = test_store();
        store.paths(&json!({"blobs":store.blobs,"archive":root.path().join("archive")}))?;
        let alpha = json!({"kind":"text","text":"alpha","source":"test","created":now() - 7 * DAY});
        let id = req(&store.capture(&alpha, Origin::Native)?, "id")?.to_owned();
        assert_eq!(store.archive_one(&id)?, Archived::Written);
        let again = store.capture(
            &json!({"kind":"text","text":"alpha","source":"test"}),
            Origin::Native,
        )?;
        assert_eq!(again["duplicate"], true);
        // The receipt now covers the new date, so the copy follows it.
        assert_eq!(store.archive_one(&id)?, Archived::Written);
        let created = store.full(&id)?["created"].clone();
        assert_eq!(
            store.native_search(&json!({}))?["items"][0]["created"],
            created
        );
        assert_eq!(store.archive_one(&id)?, Archived::Verified);
        Ok(())
    }

    #[test]
    fn damage_stays_reported_after_history_lets_go() -> Result<()> {
        let (root, mut store, id) = archived_store()?;
        store.maintain(&unsynced())?;
        let file = archive_path(store.archive.as_ref().unwrap(), &id);
        let intact = fs::read(&file)?;
        fs::remove_file(&file)?;
        assert!(matches!(store.preserved(&id)?, Preserved::Lost));
        let mut store = reopen(&root, store)?;
        assert_eq!(codes(&store.maintain(&unsynced())?), ["archive_unreadable"]);
        fs::write(&file, intact)?;
        assert!(matches!(store.preserved(&id)?, Preserved::Verified));
        assert_eq!(codes(&store.maintain(&unsynced())?), Vec::<&str>::new());
        Ok(())
    }

    #[test]
    fn failing_clips_back_off_without_holding_up_others() -> Result<()> {
        let (root, mut store) = test_store();
        store.paths(&json!({"blobs":store.blobs,"archive":root.path().join("archive")}))?;
        let mut images = Vec::new();
        for n in 0..=ARCHIVE_FILES {
            let capture = store.capture(
                &json!({"kind":"png","text":format!("pic {n}"),"source":"test",
                    "created":now() - DAY,"data":b64(b"image")}),
                Origin::Local,
            )?;
            images.push(req(&capture, "id")?.to_owned());
        }
        let text = note(&mut store, "archive me", "", now())?;
        let archived = |store: &Store, id: &str| -> Result<bool> {
            Ok(store
                .db
                .prepare("SELECT 1 FROM archives WHERE id=?")?
                .exists([id])?)
        };
        // A disconnected attachment folder only defers the images.
        let blobs = store.blobs.clone();
        fs::rename(&blobs, root.path().join("unplugged"))?;
        let result = store.maintain(&unsynced())?;
        assert_eq!(codes(&result), [sync::STORAGE]);
        assert!(archived(&store, &text)?);
        fs::rename(root.path().join("unplugged"), &blobs)?;
        // Attachments missing from a present folder fail and back off.
        for id in &images {
            fs::remove_file(blobs.join(id))?;
        }
        let later = note(&mut store, "archive me too", "", now())?;
        let mut calls = 0;
        while !archived(&store, &later)? {
            calls += 1;
            assert!(calls <= 2, "a later clip waited behind failing ones");
            let result = store.maintain(&unsynced())?;
            assert_eq!(codes(&result), ["archive_failed"]);
        }
        let result = store.maintain(&unsynced())?;
        assert_eq!(result["more"], false);
        assert!(
            result["problems"][0]["message"]
                .as_str()
                .unwrap()
                .starts_with(&format!("Could not preserve {} items.", images.len()))
        );
        Ok(())
    }

    #[test]
    fn a_refused_agent_restore_changes_nothing() -> Result<()> {
        let (_root, mut store) = test_store();
        let id = note(&mut store, "plain", "", 0)?;
        let root = _root.path().join("archive");
        store.paths(&json!({"blobs":store.blobs,"archive":root}))?;
        // Archived before the detector flagged its text.
        store.db.execute(
            "UPDATE clips SET text=? WHERE id=?",
            params![TEST_SECRET, id],
        )?;
        store.archive_one(&id)?;
        store.delete(&id, false)?;
        store.native("grantArchive", &json!({}))?;
        let before = (count(&store, "clips")?, count(&store, "pending")?);
        let restore = agent::request(
            json!({"op":"archive.restore","agent":"test","purpose":"Review","id":id}),
        );
        for _ in 0..2 {
            let refused = store.agent(&restore).unwrap_err();
            assert_eq!(code_of(&refused), "refused");
        }
        assert_eq!((count(&store, "clips")?, count(&store, "pending")?), before);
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
