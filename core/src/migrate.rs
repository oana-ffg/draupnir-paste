//! Schema versions. `schema.sql` is version 1 and stays frozen. Every later
//! change is a numbered migration that runs once, in its own transaction.
use super::*;
use rusqlite::Connection;
use std::{fs, path::Path, time::Duration};

const MIGRATIONS: &[(i64, &str)] = &[
    (2, include_str!("migrations/0002_local.sql")),
    (3, include_str!("migrations/0003_sync.sql")),
    (4, include_str!("migrations/0004_archive.sql")),
];
const BACKUP_DAYS: u64 = 7;

fn backup(path: &Path, version: i64) -> std::path::PathBuf {
    let mut name = path.as_os_str().to_owned();
    name.push(format!(".before-v{version}-upgrade"));
    name.into()
}

/// Bring a new or existing database to the current schema. An existing
/// database is copied aside first so a failed upgrade never costs history.
pub fn apply(db: &mut Connection, path: &Path) -> Result<()> {
    let existing = db
        .prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='clips'")?
        .exists([])?;
    db.execute_batch(include_str!("schema.sql"))?;
    let version: i64 = db.query_row("PRAGMA user_version", [], |r| r.get(0))?;
    let current = MIGRATIONS.last().map_or(1, |(target, _)| *target);
    ensure!(
        version <= current,
        "this history was written by a newer Draupnir. Update the app."
    );
    let pending = MIGRATIONS.iter().filter(|(target, _)| *target > version);
    if existing && version < current {
        fs::copy(path, backup(path, version.max(1))).context("could not back up history")?;
    }
    for (target, sql) in pending {
        let tx = db.transaction()?;
        tx.execute_batch(sql)?;
        tx.pragma_update(None, "user_version", target)?;
        tx.commit()?;
    }
    prune(path);
    Ok(())
}

/// Upgrade backups hold deleted clips too, so they must not outlive their use.
fn prune(path: &Path) {
    let (Some(dir), Some(name)) = (path.parent(), path.file_name()) else {
        return;
    };
    let prefix = format!("{}.before-v", name.to_string_lossy());
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let old = entry
            .metadata()
            .and_then(|m| m.modified())
            .ok()
            .and_then(|at| at.elapsed().ok())
            .is_some_and(|age| age > Duration::from_secs(BACKUP_DAYS * 86400));
        if old && entry.file_name().to_string_lossy().starts_with(&prefix) {
            // A leftover backup is retried at the next start.
            let _ = fs::remove_file(entry.path());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn upgrades_once_and_keeps_a_backup_of_existing_history() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        let mut db = Connection::open(&path)?;
        db.execute_batch(include_str!("schema.sql"))?;
        db.execute("INSERT INTO settings VALUES('marker','kept')", [])?;
        apply(&mut db, &path)?;
        let current = MIGRATIONS.last().unwrap().0;
        let version: i64 = db.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        assert_eq!(version, current);
        assert!(backup(&path, 1).exists());
        let kept: String =
            db.query_row("SELECT v FROM settings WHERE k='marker'", [], |r| r.get(0))?;
        assert_eq!(kept, "kept");
        fs::remove_file(backup(&path, 1))?;
        apply(&mut db, &path)?;
        assert!(!backup(&path, 1).exists() && !backup(&path, current).exists());
        db.pragma_update(None, "user_version", current + 1)?;
        assert!(apply(&mut db, &path).is_err());
        Ok(())
    }

    #[test]
    fn new_history_needs_no_backup() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join("db");
        apply(&mut Connection::open(&path)?, &path)?;
        assert_eq!(fs::read_dir(dir.path())?.count(), 1);
        Ok(())
    }
}
