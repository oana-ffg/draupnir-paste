//! Schema versions. `schema.sql` is version 1 and stays frozen. Every later
//! change is a numbered migration that runs once, in its own transaction.
use super::*;
use rusqlite::Connection;
use std::{
    fs,
    path::{Path, PathBuf},
    time::Duration,
};

const MIGRATIONS: &[(i64, &str)] = &[
    (2, include_str!("migrations/0002_local.sql")),
    (3, include_str!("migrations/0003_sync.sql")),
    (4, include_str!("migrations/0004_archive.sql")),
    (5, include_str!("migrations/0005_sync.sql")),
    (6, include_str!("migrations/0006_core.sql")),
    (7, include_str!("migrations/0007_spool.sql")),
];
const BACKUP_DAYS: i64 = 7;
/// Pages copied per backup step. Only this process writes history while it
/// holds the single-instance lock, so the steps run back to back.
const BACKUP_PAGES: std::ffi::c_int = 4096;

/// `<db>.before-v<N>-upgrade-<unix seconds>`: the version a backup holds and
/// when it was made.
fn backup(path: &Path, version: i64, created: i64) -> PathBuf {
    let mut name = path.as_os_str().to_owned();
    name.push(format!(".before-v{version}-upgrade-{created}"));
    name.into()
}

/// A backup name this module writes, by what it says about the file.
#[derive(Debug, PartialEq)]
enum Backup {
    /// Published, with its creation time.
    Made(i64),
    /// Published by an older version, which named it without a time.
    Undated,
    /// Left unfinished by an interrupted upgrade.
    Partial,
}

/// Read a file name in the database's folder as one of its backups.
fn owned(database: &str, file: &str) -> Option<Backup> {
    let number = |s: &str| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit());
    let rest = file.strip_prefix(database)?.strip_prefix(".before-v")?;
    let (version, rest) = rest.split_once("-upgrade")?;
    if !number(version) {
        return None;
    }
    if rest.is_empty() {
        return Some(Backup::Undated);
    }
    let rest = rest.strip_prefix('-')?;
    match rest.strip_suffix(".partial") {
        Some(time) if number(time) => Some(Backup::Partial),
        Some(_) => None,
        None if number(rest) => rest.parse().ok().map(Backup::Made),
        None => None,
    }
}

/// Bring a new or existing database to the current schema. An existing
/// database is backed up first so a failed upgrade never costs history.
/// Returns problems that need attention but do not block history.
pub fn apply(db: &mut Connection, path: &Path, key: &[u8; 32]) -> Result<Vec<Value>> {
    let existing = db
        .prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='clips'")?
        .exists([])?;
    let version: i64 = db.query_row("PRAGMA user_version", [], |r| r.get(0))?;
    let current = MIGRATIONS.last().map_or(1, |(target, _)| *target);
    check(
        version <= current,
        "newer_schema",
        "This history was written by a newer Draupnir. Update the app.",
    )?;
    let made = if existing && version < current {
        Some(back_up(db, path, key, version, now())?)
    } else {
        None
    };
    // Only a database from before versioning needs the version 1 schema. Running
    // it later would recreate what a migration deliberately dropped.
    if version <= 1 {
        db.execute_batch(include_str!("schema.sql"))?;
    }
    for (target, sql) in MIGRATIONS.iter().filter(|(target, _)| *target > version) {
        let tx = db.transaction()?;
        tx.execute_batch(sql)?;
        tx.pragma_update(None, "user_version", target)?;
        tx.commit()?;
    }
    Ok(prune(path, made.as_deref()))
}

// Do not forward SQLite diagnostics, paths or filenames to shell logs.
// Reconstruct the OS diagnosis from its code without the original context.
fn io_cause(error: &std::io::Error) -> String {
    let kind = error.kind();
    match error.raw_os_error() {
        Some(code) => format!("{kind:?} ({})", std::io::Error::from_raw_os_error(code)),
        None => format!("{kind:?}"),
    }
}

fn backup_failure(
    stage: &'static str,
    error: anyhow::Error,
    cleanup: Option<std::io::Error>,
) -> anyhow::Error {
    let mut cause = if let Some(io) = error.downcast_ref::<std::io::Error>() {
        io_cause(io)
    } else if let Some(sql) = error.downcast_ref::<rusqlite::Error>() {
        match sql.sqlite_error() {
            Some(code) => format!("SQLite {:?} ({})", code.code, code.extended_code),
            None => "SQLite could not open or verify the backup".to_owned(),
        }
    } else {
        // Only static checks inside verify_backup may be shown verbatim.
        error
            .downcast_ref::<&'static str>()
            .copied()
            .unwrap_or("backup verification failed")
            .to_owned()
    };
    if let Some(io) = cleanup
        && io.kind() != std::io::ErrorKind::NotFound
    {
        cause.push_str(&format!(
            ". Partial backup cleanup also failed with {}",
            io_cause(&io)
        ));
    }
    coded(
        "storage_unavailable",
        format!(
            "Could not back up history before upgrading it ({stage}). {cause}. Check storage access and free space, then restart."
        ),
    )
}

/// Copy history aside through SQLite's backup on the keyed connection, so the
/// copy holds every committed row, whatever the journal mode. It is published
/// under its final name only once it opens with the key at the version it
/// was taken from.
fn back_up(
    db: &Connection,
    path: &Path,
    key: &[u8; 32],
    version: i64,
    created: i64,
) -> Result<PathBuf> {
    let made = backup(path, version.max(1), created);
    let mut partial = made.clone().into_os_string();
    partial.push(".partial");
    let partial = PathBuf::from(partial);
    // Only clean up a file this attempt actually created. Drop the handle
    // before SQLite opens it so Windows sharing modes cannot conflict.
    fs::File::create_new(&partial).map_err(|io| backup_failure("create", io.into(), None))?;
    let mut stage = "copy";
    let published = (|| -> Result<()> {
        copy_aside(db, &partial, key)?;
        stage = "verify";
        verify_backup(&partial, key, version)?;
        stage = "flush";
        // Windows refuses to flush a handle opened only for reading.
        fs::File::options().write(true).open(&partial)?.sync_all()?;
        stage = "publish";
        // Exclusive creation of the partial serializes publishers of this
        // name. Never rely on OS-specific rename-over-existing behaviour
        // when an earlier upgrade already published in the same second.
        match fs::symlink_metadata(&made) {
            Ok(_) => return Err(std::io::Error::from(std::io::ErrorKind::AlreadyExists).into()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => (),
            Err(e) => return Err(e.into()),
        }
        fs::rename(&partial, &made)?;
        stage = "directory flush";
        archive::sync_dir(&made)
    })();
    if let Err(error) = published {
        return Err(backup_failure(
            stage,
            error,
            fs::remove_file(&partial).err(),
        ));
    }
    Ok(made)
}

fn copy_aside(db: &Connection, partial: &Path, key: &[u8; 32]) -> Result<()> {
    let mut copy =
        Connection::open_with_flags(partial, rusqlite::OpenFlags::SQLITE_OPEN_READ_WRITE)?;
    store::apply_key(&copy, key)?;
    rusqlite::backup::Backup::new(db, &mut copy)?.run_to_completion(
        BACKUP_PAGES,
        Duration::ZERO,
        None,
    )?;
    // A WAL source can leave the copy in WAL mode. Publish a standalone
    // database, so verification cannot leave .partial-wal or .partial-shm.
    copy.pragma_update(None, "journal_mode", "DELETE")?;
    copy.close().map_err(|(_, error)| error)?;
    Ok(())
}

fn verify_backup(partial: &Path, key: &[u8; 32], version: i64) -> Result<()> {
    let copy = Connection::open_with_flags(partial, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    store::apply_key(&copy, key)?;
    let held: i64 = copy.query_row("PRAGMA user_version", [], |r| r.get(0))?;
    ensure!(held == version, "the backup holds another version");
    let check: String = copy.query_row("PRAGMA quick_check", [], |r| r.get(0))?;
    ensure!(check == "ok", "the backup is damaged");
    // Make close failures visible here. A live SQLite handle can prevent
    // both the Windows rename and cleanup of a failed upgrade.
    copy.close().map_err(|(_, error)| error)?;
    Ok(())
}

/// Upgrade backups hold deleted clips too, so they must not outlive their use.
/// Only names this module writes are touched, never the backup just made.
/// Backups named by older versions carry no time; their modification time
/// stands in. Unfinished copies are useless and go at once.
fn prune(path: &Path, made: Option<&Path>) -> Vec<Value> {
    let (Some(dir), Some(database)) = (path.parent(), path.file_name()) else {
        return Vec::new();
    };
    let database = database.to_string_lossy();
    let failed = || {
        vec![problem(
            "storage_unavailable",
            "An expired history backup could not be removed. Check access to the Draupnir data folder.",
        )]
    };
    let Ok(entries) = fs::read_dir(dir) else {
        return failed();
    };
    let mut failures = 0;
    for entry in entries {
        let removed = entry.and_then(|entry| {
            let Some(kind) = owned(&database, &entry.file_name().to_string_lossy()) else {
                return Ok(());
            };
            if made == Some(entry.path().as_path()) {
                return Ok(());
            }
            let expired = match kind {
                Backup::Partial => true,
                // A time in the future reads as new, so the backup is kept.
                Backup::Made(created) => now() - created > BACKUP_DAYS * DAY,
                Backup::Undated => {
                    entry.metadata()?.modified()?.elapsed().unwrap_or_default()
                        > Duration::from_secs((BACKUP_DAYS * DAY) as u64)
                }
            };
            if expired {
                fs::remove_file(entry.path())?;
            }
            Ok(())
        });
        failures += usize::from(removed.is_err());
    }
    if failures == 0 { Vec::new() } else { failed() }
}

impl Store {
    /// Version 2 added `clips.digest` for duplicate suppression. SQL cannot
    /// hash decrypted attachments, so rows written before it are filled in
    /// here, at each open until none is missing. A row whose attachment cannot
    /// be read yet (an unplugged drive) is left out of duplicate matching and
    /// reported until it can be read.
    pub(crate) fn fill_digests(&mut self) -> Result<()> {
        let rows = self
            .db
            .prepare("SELECT id,kind,text,blob FROM clips WHERE digest IS NULL")?
            .query_map([], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, String>(2)?,
                    r.get::<_, bool>(3)?,
                ))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        if rows.is_empty() {
            return Ok(());
        }
        let tx = self.db.transaction()?;
        for (id, kind, text, blob) in rows {
            let data = if blob {
                match store::read_attachment(&tx, &self.blobs, &self.key, &id) {
                    Ok(data) => data,
                    Err(error) if code_of(&error) == sync::STORAGE => continue,
                    Err(error) => return Err(error),
                }
            } else {
                Vec::new()
            };
            tx.execute(
                "UPDATE clips SET digest=? WHERE id=?",
                params![store::digest(&kind, &text, &data), id],
            )?;
        }
        tx.commit()?;
        Ok(())
    }
}

/// Clips classified again per transaction, so an interrupted pass keeps
/// its progress.
const RECLASSIFY_BATCH: usize = 256;

impl Store {
    /// Only a still-masked clip can return to ordinary history. A concurrent
    /// demotion, including one through its lineage, must never be undone.
    pub(super) fn apply_verdict(
        db: &Connection,
        archive: Option<&Path>,
        id: &str,
        class: policy::Class,
    ) -> Result<()> {
        // A peer may have sent an owner clearance while this source
        // was offline. Authenticate the bytes before lifting its mask.
        if class != policy::Class::Ordinary
            && !db
                .prepare("SELECT 1 FROM clips WHERE id=? AND declassified")?
                .exists([id])?
        {
            Self::withdraw(db, archive, id)?;
        }
        db.execute(
            "UPDATE clips SET checked=?, agent_blocked=CASE WHEN declassified THEN agent_blocked ELSE 0 END,
             private=CASE WHEN checked<0 AND NOT EXISTS(SELECT 1 FROM withdrawals w WHERE w.id=clips.id)
                          THEN 0 ELSE private END,
             hoardable=CASE WHEN checked<0 THEN syncable ELSE hoardable END WHERE id=?",
            params![store::DETECTOR, id],
        )?;
        Ok(())
    }

    /// A negative checked generation masks formerly ordinary markup until
    /// its source authenticates. Preserve sync intent, including edits made
    /// meanwhile. Only positive evidence can withdraw another device's copy.
    pub(crate) fn reclassify(&mut self) -> Result<()> {
        let mut after = 0;
        loop {
            let rows = self
                .db
                .prepare(
                    "SELECT rowid,id,kind,text,ocr,blob,declassified,checked<0 FROM clips
                 WHERE checked<?1 AND (checked<0 OR (NOT private AND declassified!=?4))
                 AND rowid>?2 ORDER BY rowid LIMIT ?3",
                )?
                .query_map(
                    params![
                        store::DETECTOR,
                        after,
                        RECLASSIFY_BATCH as i64,
                        store::CLEARED_HERE
                    ],
                    |r| {
                        Ok((
                            r.get::<_, i64>(0)?,
                            r.get::<_, String>(1)?,
                            r.get::<_, String>(2)?,
                            r.get::<_, String>(3)?,
                            r.get::<_, String>(4)?,
                            r.get::<_, bool>(5)?,
                            r.get::<_, i64>(6)?,
                            r.get::<_, bool>(7)?,
                        ))
                    },
                )?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            let tx = self.db.transaction()?;
            for (row, id, kind, text, ocr, blob, clearance, masked) in &rows {
                after = *row;
                if *clearance == store::CLEARED_ON_PEER {
                    // The owner's choice holds, but sharing text with
                    // agents still needs this device's current verdict.
                    tx.execute(
                        "UPDATE clips SET checked=CASE WHEN checked<0 THEN checked ELSE ?1 END,
                            agent_blocked=?2 WHERE id=?3",
                        params![store::DETECTOR, store::block_peer_text(kind, text), id],
                    )?;
                    if !masked {
                        continue;
                    }
                }
                // A reissued ID may have gained a local clearance while
                // masked. Both clearances still require an authenticated
                // source, even if the fallback text alone would be flagged.
                let mut class = if *clearance == 0 {
                    store::verdict(kind, text, ocr, &[])
                } else {
                    policy::Class::Ordinary
                };
                if class == policy::Class::Ordinary
                    && *blob
                    && matches!(kind.as_str(), "html" | "rtf")
                {
                    match store::read_attachment(&tx, &self.blobs, &self.key, id) {
                        Ok(data) => {
                            let data = Zeroizing::new(data);
                            if *clearance == 0 {
                                class = store::verdict(kind, text, ocr, &data);
                            }
                        }
                        Err(error) if code_of(&error) == sync::STORAGE => {
                            // Earlier rows in this batch may already have
                            // withdrawn this entire lineage.
                            if tx.execute(
                                "UPDATE clips SET checked=-1,private=1,hoardable=0,visible=0,seen=0
                                 WHERE id=? AND NOT private AND checked>=0 AND checked<? AND NOT declassified",
                                params![id,store::DETECTOR],
                            )? == 1 {
                                store::hold_private_edits(&tx, id)?;
                            }
                            continue;
                        }
                        Err(error) => return Err(error),
                    }
                }
                Self::apply_verdict(&tx, self.archive.as_deref(), id, class)?;
            }
            if rows.len() < RECLASSIFY_BATCH {
                tx.execute("UPDATE clips SET checked=?1 WHERE checked>=0 AND checked<?1 AND (private OR declassified)",[store::DETECTOR])?;
            }
            tx.commit()?;
            if rows.len() < RECLASSIFY_BATCH {
                return Ok(());
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const KEY: [u8; 32] = [9; 32];

    fn keyed(path: &Path) -> Result<Connection> {
        let db = Connection::open(path)?;
        store::apply_key(&db, &KEY)?;
        Ok(db)
    }

    /// A version 1 database, as version 1 created it.
    fn version_one(path: &Path) -> Result<Connection> {
        let db = keyed(path)?;
        db.execute_batch(include_str!("schema.sql"))?;
        db.execute("INSERT INTO settings VALUES('marker','kept')", [])?;
        Ok(db)
    }

    /// The published backups beside `path`.
    fn backups(path: &Path) -> Result<Vec<PathBuf>> {
        let database = path.file_name().unwrap().to_string_lossy();
        let mut found = Vec::new();
        for entry in fs::read_dir(path.parent().unwrap())? {
            let entry = entry?;
            if let Some(Backup::Made(_)) = owned(&database, &entry.file_name().to_string_lossy()) {
                found.push(entry.path());
            }
        }
        Ok(found)
    }

    fn age(path: &Path, days: i64) -> Result<()> {
        File::options().write(true).open(path)?.set_modified(
            std::time::SystemTime::now() - Duration::from_secs((days * DAY) as u64),
        )?;
        Ok(())
    }

    #[test]
    fn upgrades_once_and_keeps_a_backup_of_existing_history() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        let mut db = version_one(&path)?;
        // Last written long ago: the backup made now must survive the prune.
        age(&path, 8)?;
        assert_eq!(apply(&mut db, &path, &KEY)?, Vec::<Value>::new());
        let current = MIGRATIONS.last().unwrap().0;
        let version: i64 = db.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        assert_eq!(version, current);
        let made = backups(&path)?;
        assert_eq!(made.len(), 1);
        assert!(made[0].to_string_lossy().contains(".before-v1-upgrade-"));
        // The backup is encrypted, opens with the key and holds version 1
        // history.
        assert!(!fs::read(&made[0])?.starts_with(b"SQLite format 3"));
        let copy = keyed(&made[0])?;
        let kept: String =
            copy.query_row("SELECT v FROM settings WHERE k='marker'", [], |r| r.get(0))?;
        assert_eq!(kept, "kept");
        let held: i64 = copy.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        assert!(held <= 1);
        drop(copy);
        let kept: String =
            db.query_row("SELECT v FROM settings WHERE k='marker'", [], |r| r.get(0))?;
        assert_eq!(kept, "kept");
        // A current database needs no new backup.
        apply(&mut db, &path, &KEY)?;
        assert_eq!(backups(&path)?, made);
        // A dropped index must stay dropped on later opens.
        assert!(
            !db.prepare("SELECT 1 FROM sqlite_master WHERE name='by_time'")?
                .exists([])?
        );
        db.pragma_update(None, "user_version", current + 1)?;
        let newer = apply(&mut db, &path, &KEY).unwrap_err();
        assert_eq!(code_of(&newer), "newer_schema");
        Ok(())
    }

    #[test]
    fn the_backup_holds_every_committed_row_in_wal_mode() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        let mut db = keyed(&path)?;
        db.execute_batch("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;")?;
        db.execute_batch(include_str!("schema.sql"))?;
        // Committed, but only in the write-ahead log.
        db.execute("INSERT INTO settings VALUES('marker','kept')", [])?;
        apply(&mut db, &path, &KEY)?;
        for entry in fs::read_dir(dir.path())? {
            let name = entry?.file_name();
            assert!(!name.to_string_lossy().contains(".partial"), "{name:?}");
        }
        let copy = keyed(&backups(&path)?[0])?;
        let kept: String =
            copy.query_row("SELECT v FROM settings WHERE k='marker'", [], |r| r.get(0))?;
        assert_eq!(kept, "kept");
        Ok(())
    }

    #[test]
    fn only_expired_backups_by_their_own_names_are_removed() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        let mut db = version_one(&path)?;
        let named = |name: &str| dir.path().join(name);
        let expired = backup(&path, 2, now() - 8 * DAY);
        let recent = backup(&path, 2, now() - DAY);
        let unfinished = named(&format!("db.before-v3-upgrade-{}.partial", now() - 60));
        let undated = named("db.before-v1-upgrade");
        let foreign = [
            named("db.before-vacation"),
            named("db.before-v2-upgrade-notes"),
            named(&format!("db.before-v2-upgrade-{}.bak", now() - 8 * DAY)),
            named(&format!("other.before-v2-upgrade-{}", now() - 8 * DAY)),
        ];
        for file in [&expired, &recent, &unfinished, &undated]
            .into_iter()
            .chain(&foreign)
        {
            fs::write(file, b"old")?;
            age(file, 8)?;
        }
        assert_eq!(apply(&mut db, &path, &KEY)?, Vec::<Value>::new());
        for gone in [&expired, &unfinished, &undated] {
            assert!(!gone.exists(), "{}", gone.display());
        }
        for kept in [&recent].into_iter().chain(&foreign) {
            assert!(kept.exists(), "{}", kept.display());
        }
        assert_eq!(backups(&path)?.len(), 2);
        Ok(())
    }

    #[test]
    fn a_failed_backup_upgrades_nothing_and_leaves_nothing_behind() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        let mut db = version_one(&path)?;
        // Folders where the finished backup would go, so publishing it fails.
        let start = now();
        for time in start..start + 5 {
            fs::create_dir(backup(&path, 1, time))?;
        }
        let failed = apply(&mut db, &path, &KEY).unwrap_err();
        assert_eq!(code_of(&failed), "storage_unavailable");
        assert!(failed.to_string().contains("(publish)"), "{failed}");
        let version: i64 = db.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        assert!(version <= 1);
        for entry in fs::read_dir(dir.path())? {
            let name = entry?.file_name();
            assert!(!name.to_string_lossy().ends_with(".partial"), "{name:?}");
        }
        Ok(())
    }

    #[test]
    fn a_backup_collision_preserves_the_previous_copy() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        let db = version_one(&path)?;
        let time = now();
        let made = backup(&path, 1, time);
        fs::write(&made, b"previous")?;
        let error = back_up(&db, &path, &KEY, 0, time).unwrap_err();
        assert_eq!(code_of(&error), "storage_unavailable");
        assert!(error.to_string().contains("(publish)"));
        assert_eq!(fs::read(made)?, b"previous");
        Ok(())
    }

    #[test]
    fn backup_failure_reports_the_cause_without_a_personal_path() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        let mut db = version_one(&path)?;
        let dest = dir.path().join("private-owner").join("history");
        let cause = apply(&mut db, &dest, &KEY).unwrap_err();
        assert_eq!(code_of(&cause), "storage_unavailable");
        let diagnostic = cause.to_string();
        assert!(!diagnostic.contains("private-owner"));
        assert!(diagnostic.contains("NotFound"), "{diagnostic}");
        assert!(diagnostic.contains("(create)"), "{diagnostic}");
        let wrong_version = back_up(&db, &path, &KEY, 99, now()).unwrap_err();
        assert!(
            wrong_version.to_string().contains("(verify)"),
            "{wrong_version}"
        );
        let denied = std::io::Error::new(std::io::ErrorKind::PermissionDenied, "private-owner");
        let flush = backup_failure("flush", denied.into(), None).to_string();
        assert!(flush.contains("(flush)") && flush.contains("PermissionDenied"));
        assert!(!flush.contains("private-owner"));
        let sql = rusqlite::Error::SqliteFailure(
            rusqlite::ffi::Error::new(rusqlite::ffi::SQLITE_FULL),
            Some("private-owner/history".into()),
        );
        let cleanup = std::io::Error::new(std::io::ErrorKind::PermissionDenied, "private-owner");
        let failed = backup_failure("copy", sql.into(), Some(cleanup));
        let diagnostic = format!("{failed:#}");
        assert!(
            diagnostic.contains("DiskFull") && diagnostic.contains("PermissionDenied"),
            "{diagnostic}"
        );
        assert!(!diagnostic.contains("private-owner"));
        assert!(db.query_row("PRAGMA user_version", [], |row| row.get::<_, i64>(0))? <= 1);
        Ok(())
    }

    #[test]
    fn a_read_only_history_allows_inspection_but_stops_before_backup() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        drop(version_one(&path)?);
        let opts =
            json!({"db":path,"blobs":dir.path().join("blobs"),"device":"test","key":b64(KEY)});
        let permissions = fs::metadata(&path)?.permissions();
        let mut protected = permissions.clone();
        protected.set_readonly(true);
        fs::set_permissions(&path, protected)?;
        let writable = File::options().write(true).open(&path).is_ok();
        let inspected = vault::binding(&opts);
        let opened = Store::open(&opts);
        fs::set_permissions(&path, permissions)?;
        assert_eq!(inspected?["binding"], "none");
        // Some privileged Unix test users can still write a 0444 file.
        if !writable {
            let error = opened.err().context("unexpected writable history")?;
            assert!(backups(&path)?.is_empty());
            assert_eq!(code_of(&error), "storage_unavailable");
        }
        Ok(())
    }

    #[test]
    fn new_history_needs_no_backup() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        apply(&mut keyed(&path)?, &path, &KEY)?;
        assert_eq!(fs::read_dir(dir.path())?.count(), 1);
        Ok(())
    }

    #[cfg(unix)]
    #[test]
    fn an_expired_backup_that_cannot_be_removed_is_reported() -> Result<()> {
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir()?;
        let data = dir.path().join("data");
        fs::create_dir(&data)?;
        let path = data.join("db");
        let old = backup(&path, 1, now() - 8 * DAY);
        fs::write(&old, b"old")?;
        fs::set_permissions(&data, fs::Permissions::from_mode(0o500))?;
        let problems = prune(&path, None);
        fs::set_permissions(&data, fs::Permissions::from_mode(0o700))?;
        assert_eq!(problems[0]["code"], "storage_unavailable");
        assert!(old.exists());
        assert_eq!(prune(&path, None), Vec::<Value>::new());
        assert!(!old.exists());
        Ok(())
    }
    use std::fs::File;

    /// Everything a version 1 install holds, written the way version 1 wrote it.
    struct Legacy {
        dir: tempfile::TempDir,
        options: Value,
        keys: Value,
        text: String,
        image: String,
        pinned: String,
        html: String,
        vault: String,
    }

    fn legacy() -> Result<Legacy> {
        let dir = tempfile::tempdir()?;
        let blobs = dir.path().join("blobs");
        let keys = pair();
        let options = json!({"db":dir.path().join("db"),"blobs":blobs,"device":"mac","key":b64([7;32]),
            "publicKey":keys["publicKey"]});
        let (db, history) = Store::connect(&options, rusqlite::OpenFlags::default())?;
        db.execute_batch(include_str!("schema.sql"))?;
        let attachments = store::attachment_key(&history);
        let blobs = store::dir(blobs.to_str().unwrap())?;
        db.execute(
            "INSERT INTO settings VALUES('paths',?)",
            [serde_json::to_string(&(&blobs, None::<PathBuf>))?],
        )?;
        db.execute(
            "INSERT INTO settings VALUES('public',?)",
            [s(&keys, "publicKey")],
        )?;
        db.execute("INSERT INTO settings VALUES('account','fingerprint')", [])?;
        let time = now();
        let clip = |kind: &str, text: &str, ocr: &str, data: &[u8], extra: (bool, &str, bool)| {
            let id = uuid::Uuid::new_v4().to_string();
            let (pinned, label, remote) = extra;
            if !data.is_empty() {
                fs::write(blobs.join(&id), encrypt(&attachments, data, &id)?)?;
            }
            db.execute(
                "INSERT INTO clips(id,kind,text,ocr,created,source,device,remote,pinned,label,agent,purpose,visible,syncable,hoardable,blob)
                 VALUES(?,?,?,?,?,'Editor',?,?,?,?,'','',?,?,?,?)",
                params![id, kind, text, ocr, time - 100, if remote { "pc" } else { "mac" }, remote,
                    pinned, label, kind == "text" && !remote, kind != "file", kind != "file", !data.is_empty()],
            )?;
            Ok::<_, anyhow::Error>(id)
        };
        let text = clip("text", "alpha release note", "", b"", (false, "", false))?;
        let image = clip(
            "png",
            "Screenshot",
            "Blue landscape",
            b"\x89PNG synthetic",
            (false, "", false),
        )?;
        let pinned = clip(
            "text",
            "Company number 1234",
            "",
            b"",
            (true, "Company", false),
        )?;
        let html = clip(
            "html",
            "bold words",
            "",
            b"<b>bold</b> words",
            (false, "", false),
        )?;
        clip(
            "text",
            "from the other computer",
            "",
            b"",
            (false, "", true),
        )?;
        clip("file", "/tmp/report.pdf", "", b"", (false, "", false))?;
        // Deleted before the upgrade, while the search index kept deleted terms.
        let gone = clip("text", "zqxjkvbw deleted", "", b"", (false, "", false))?;
        db.execute("DELETE FROM clips WHERE id=?", [&gone])?;
        // A vault entry exactly as version 1 deposited it.
        let vault = uuid::Uuid::new_v4().to_string();
        let epoch_key = [3u8; 32];
        let public = key(s(&keys, "publicKey"))?;
        let item = json!({"kind":"text","text":"legacy vault secret","ocr":"","source":"Editor"});
        let boxed = encrypt(
            &epoch_key,
            &seal(public, &serde_json::to_vec(&item)?)?,
            &vault,
        )?;
        db.execute(
            "INSERT INTO epochs VALUES(?,?)",
            params![time / DAY, epoch_key.as_slice()],
        )?;
        db.execute(
            "INSERT INTO vault VALUES(?,?,'Editor','text',?,?)",
            params![vault, time, boxed, time / DAY],
        )?;
        db.execute(
            "INSERT INTO imports VALUES('pesty-1',?),('pesty-2',?)",
            params![pinned, vault],
        )?;
        db.execute(
            "INSERT INTO pending VALUES(?,'put','nonce-1'),('gone','delete','nonce-2')",
            [&text],
        )?;
        db.execute("INSERT INTO versions VALUES(?,'nonce-0',1,0)", [&text])?;
        db.execute(
            "INSERT INTO archives VALUES('archived','digest',?)",
            [time - 40 * DAY],
        )?;
        db.execute("INSERT INTO garbage VALUES('/tmp/leftover')", [])?;
        db.execute(
            "INSERT INTO audit VALUES(?,'stage','dev','Notes')",
            [time - 10],
        )?;
        Ok(Legacy {
            dir,
            options,
            keys,
            text,
            image,
            pinned,
            html,
            vault,
        })
    }

    /// Every version 1 column of every table, in a stable order.
    fn snapshot(db: &Connection) -> Result<Vec<String>> {
        let mut rows = Vec::new();
        for sql in [
            "SELECT id,kind,text,ocr,created,source,device,remote,pinned,label,agent,purpose,visible,syncable,hoardable,grace,blob FROM clips ORDER BY id",
            "SELECT origin FROM imports ORDER BY origin",
            "SELECT id,created,source,kind,hex(boxed),epoch FROM vault",
            "SELECT epoch,hex(key) FROM epochs",
            "SELECT created,op,agent,purpose FROM audit",
            "SELECT id,op,nonce FROM pending ORDER BY id",
            "SELECT id,digest,created FROM archives",
            "SELECT path FROM garbage",
            "SELECT id,nonce,received,stale FROM versions",
            "SELECT k,v FROM settings ORDER BY k",
        ] {
            let mut statement = db.prepare(sql)?;
            let width = statement.column_count();
            let mut cursor = statement.query([])?;
            while let Some(row) = cursor.next()? {
                let fields = (0..width)
                    .map(|i| Ok(format!("{:?}", row.get_ref(i)?)))
                    .collect::<rusqlite::Result<Vec<_>>>()?;
                rows.push(format!("{sql}: {}", fields.join("|")));
            }
        }
        Ok(rows)
    }

    #[test]
    fn version_one_history_upgrades_without_losing_a_row() -> Result<()> {
        let legacy = legacy()?;
        // The trigram index stores three-character terms.
        let trace = "SELECT count(*) FROM search_data WHERE instr(block, CAST('zqx' AS BLOB))>0";
        let before = {
            let (db, _) = Store::connect(&legacy.options, rusqlite::OpenFlags::default())?;
            assert!(db.query_row(trace, [], |r| r.get::<_, i64>(0))? > 0);
            snapshot(&db)?
        };
        let (mut store, opened) = Store::open(&legacy.options)?;
        assert_eq!(opened, json!({"vault":"ready"}));
        assert_eq!(snapshot(&store.db)?, before);
        let version: i64 = store
            .db
            .query_row("PRAGMA user_version", [], |r| r.get(0))?;
        assert_eq!(version, MIGRATIONS.last().unwrap().0);
        let path = PathBuf::from(s(&legacy.options, "db"));
        let made = backups(&path)?;
        assert_eq!(made.len(), 1);
        // New columns start out ordinary, and every digest matches its content.
        let mut digests = store
            .db
            .prepare("SELECT id,kind,text,private,digest FROM clips")?;
        let rows = digests
            .query_map([], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, String>(2)?,
                    r.get::<_, bool>(3)?,
                    r.get::<_, Option<[u8; 32]>>(4)?,
                ))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        drop(digests);
        assert_eq!(rows.len(), 6);
        for (id, kind, text, private, digest) in rows {
            assert!(!private);
            let data = match id.as_str() {
                id if id == legacy.image => b"\x89PNG synthetic".to_vec(),
                id if id == legacy.html => b"<b>bold</b> words".to_vec(),
                _ => Vec::new(),
            };
            assert_eq!(digest, Some(store::digest(&kind, &text, &data)), "{kind}");
        }
        // Search, attachments, the vault and imports still work.
        let found = store.list(&json!({"query":"landscape"}))?;
        assert_eq!(found["items"][0]["id"], legacy.image);
        assert_eq!(
            store.full(&legacy.image)?["data"],
            b64(b"\x89PNG synthetic")
        );
        let pinned = store.list(&json!({"label":"Company"}))?;
        assert_eq!(pinned["items"][0]["id"], legacy.pinned);
        assert_eq!(pinned["items"][0]["pinned"], true);
        let private = key(s(&legacy.keys, "privateKey"))?;
        let revealed = store.unlock_vault("reveal", &legacy.vault, &private, None)?;
        assert_eq!(revealed["item"]["text"], "legacy vault secret");
        let again = store.capture(
            &json!({"kind":"text","text":"x","source":"Editor","importId":"pesty-1"}),
            Origin::Native,
        )?;
        assert_eq!(again["duplicate"], true);
        let secure: i64 = store.db.query_row(
            "SELECT v FROM search_config WHERE k='secure-delete'",
            [],
            |r| r.get(0),
        )?;
        assert_eq!(secure, 1);
        assert_eq!(store.db.query_row(trace, [], |r| r.get::<_, i64>(0))?, 0);
        // Copying the old text again finds the migrated clip.
        let copy = store.capture(
            &json!({"kind":"text","text":"alpha release note","source":"Editor"}),
            Origin::Native,
        )?;
        assert_eq!(copy["id"], legacy.text);
        assert_eq!(copy["duplicate"], true);
        drop(store);
        // A second open changes nothing and makes no new backup.
        fs::remove_file(&made[0])?;
        let before = {
            let (db, _) = Store::connect(&legacy.options, rusqlite::OpenFlags::default())?;
            snapshot(&db)?
        };
        let (store, opened) = Store::open(&legacy.options)?;
        assert_eq!(opened, json!({"vault":"ready"}));
        assert_eq!(snapshot(&store.db)?, before);
        assert_eq!(fs::read_dir(path.parent().unwrap())?.count(), 2);
        // Windows cannot remove a temporary database while SQLite holds it.
        drop(store);
        legacy.dir.close()?;
        Ok(())
    }

    #[test]
    fn version_one_history_is_classified_again_before_it_uploads() -> Result<()> {
        let legacy = legacy()?;
        let blobs = PathBuf::from(s(&legacy.options, "blobs"));
        let (own, peer, markup, key_text, unread) = {
            let (db, history) = Store::connect(&legacy.options, rusqlite::OpenFlags::default())?;
            let attachments = store::attachment_key(&history);
            let clip = |kind: &str, text: &str, data: &[u8], remote: bool| {
                let id = uuid::Uuid::new_v4().to_string();
                if !data.is_empty() {
                    fs::write(blobs.join(&id), encrypt(&attachments, data, &id)?)?;
                }
                db.execute(
                    "INSERT INTO clips(id,kind,text,ocr,created,source,device,remote,pinned,label,agent,purpose,visible,syncable,hoardable,blob)
                     VALUES(?,?,?,'',?,'Editor','mac',?,0,'','','',?,1,1,?)",
                    params![id, kind, text, now() - 100, remote, !remote, !data.is_empty()],
                )?;
                Ok::<_, anyhow::Error>(id)
            };
            // Uploaded once, edited since: a put waits.
            let own = clip("text", "password: Huginn2026!", b"", false)?;
            db.execute("INSERT INTO pending VALUES(?,'put','nonce-3')", [&own])?;
            db.execute("INSERT INTO versions VALUES(?,'nonce-4',1,0)", [&own])?;
            let peer = clip("text", "Huginn2026!", b"", true)?;
            db.execute("INSERT INTO versions VALUES(?,'nonce-5',1,0)", [&peer])?;
            let markup = clip(
                "html",
                "sign in",
                b"<a href=\"https://admin:Huginn2026!@example.com\">sign in</a>",
                false,
            )?;
            let key_text = clip("text", TEST_SECRET, b"", false)?;
            let unread = clip("rtf", "plain words", b"{\\rtf1 plain words}", false)?;
            fs::remove_file(blobs.join(&unread))?;
            // More than one batch of flagged clips.
            for n in 0..RECLASSIFY_BATCH + 10 {
                clip("text", &format!("password: Batch{n}Huginn!"), b"", false)?;
            }
            (own, peer, markup, key_text, unread)
        };
        let (mut store, _) = Store::open(&legacy.options)?;
        let flags = |store: &Store, id: &str| -> Result<(bool, bool, bool, bool)> {
            Ok(store.db.query_row(
                "SELECT private,visible,syncable,hoardable FROM clips WHERE id=?",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )?)
        };
        let ops = |store: &Store, id: &str| -> Result<Vec<String>> {
            Ok(store
                .db
                .prepare("SELECT op FROM pending WHERE id=? ORDER BY op")?
                .query_map([id], |r| r.get(0))?
                .collect::<rusqlite::Result<Vec<_>>>()?)
        };
        // This device's clip: private, its waiting upload replaced by a
        // signed deletion of the relay copy.
        assert_eq!(flags(&store, &own)?, (true, false, false, false));
        assert_eq!(ops(&store, &own)?, ["delete"]);
        // A peer copy is withdrawn too. Its private copy survives.
        assert_eq!(flags(&store, &peer)?, (true, false, false, false));
        assert_eq!(ops(&store, &peer)?, ["delete"]);
        // Markup is read, a secret never enters the vault here, and a source
        // that cannot be read stays private for review.
        for id in [&markup, &key_text, &unread] {
            assert!(flags(&store, id)?.0, "{id}");
        }
        assert_eq!(
            store
                .db
                .query_row("SELECT count(*) FROM vault", [], |r| r.get::<_, i64>(0))?,
            1
        );
        let flagged: i64 = store.db.query_row(
            "SELECT count(*) FROM clips WHERE text LIKE 'password: Batch%' AND private AND NOT syncable",
            [],
            |r| r.get(0),
        )?;
        assert_eq!(flagged, RECLASSIFY_BATCH as i64 + 10);
        // Ordinary history and every other waiting operation are untouched.
        assert!(!flags(&store, &legacy.text)?.0);
        assert_eq!(ops(&store, &legacy.text)?, ["put"]);
        assert_eq!(ops(&store, "gone")?, ["delete"]);
        // Only the missing source waits for another check. No withdrawal was issued.
        let unchecked: i64 = store.db.query_row(
            "SELECT count(*) FROM clips WHERE checked<?",
            [store::DETECTOR],
            |r| r.get(0),
        )?;
        assert_eq!(unchecked, 1);
        assert!(ops(&store, &unread)?.is_empty());
        assert_eq!(
            store.native("list", &json!({"query":"Huginn"}))?["items"],
            json!([])
        );
        // The user clears one. A later detector, or an interrupted pass that
        // starts again, never flags it again or withdraws twice.
        store.native("declassify", &json!({"id":peer}))?;
        store
            .db
            .execute("DELETE FROM pending WHERE id=?", [&peer])?;
        store.db.execute("UPDATE clips SET checked=0", [])?;
        drop(store);
        let (store, _) = Store::open(&legacy.options)?;
        assert!(!flags(&store, &peer)?.0);
        assert!(ops(&store, &peer)?.is_empty());
        assert_eq!(ops(&store, &own)?, ["delete"]);
        Ok(())
    }

    #[test]
    fn unreadable_attachments_are_reported_and_retried() -> Result<()> {
        let legacy = legacy()?;
        let blobs = PathBuf::from(s(&legacy.options, "blobs"));
        let parked = legacy.dir.path().join("parked");
        fs::rename(&blobs, &parked)?;
        let (store, opened) = Store::open(&legacy.options)?;
        assert_eq!(opened["problems"][0]["code"], "storage_unavailable");
        assert_eq!(opened["problems"].as_array().unwrap().len(), 1);
        let missing: i64 =
            store
                .db
                .query_row("SELECT count(*) FROM clips WHERE digest IS NULL", [], |r| {
                    r.get(0)
                })?;
        assert_eq!(missing, 2);
        drop(store);
        fs::rename(&parked, &blobs)?;
        let (store, opened) = Store::open(&legacy.options)?;
        assert!(opened.get("problems").is_none());
        let missing: i64 =
            store
                .db
                .query_row("SELECT count(*) FROM clips WHERE digest IS NULL", [], |r| {
                    r.get(0)
                })?;
        assert_eq!(missing, 0);
        Ok(())
    }
}
