//! Local history: capture, listing, thumbnails and the Sensitive Vault.
use super::*;
use policy::Class;
use rand::{Rng, rngs::OsRng};
use rusqlite::{Connection, OptionalExtension, Row, params};
use std::fmt::Write as _;
use std::fs;
use std::path::{Path, PathBuf};
use zeroize::Zeroizing;

/// Every clip kind. Only `file` stays on its device by nature.
pub(crate) const KINDS: &[&str] = &[
    "text", "url", "color", "file", "png", "webp", "jpeg", "html", "rtf",
];
/// Kinds whose plain text agents may receive. Rich text arrives as its plain fallback.
pub(crate) const READABLE: &[&str] = &["text", "url", "color", "html", "rtf"];
pub(super) const MAX_DATA: usize = 25 * 1024 * 1024;
const MAX_TEXT: usize = 1024 * 1024;
const MAX_LABEL: usize = 128;
/// 9999-12-31T23:59:59Z, the latest date a peer accepts.
pub(crate) const LAST_DATE: i64 = 253_402_300_799;
const MAX_THUMB: usize = 96 * 1024;
const THUMB_SIDE: u32 = 512;
/// Vault entries expire after this many days, whatever the history retention.
pub(crate) const VAULT_DAYS: i64 = 30;
/// The detector generation. Clips are classified again at open until they
/// were checked by this one: raise it when the detector changes.
pub(crate) const DETECTOR: i64 = 1;
/// Both decisions clear the clip for the owner. Only a local one
/// overrides this device's text check for agent grants.
pub(crate) const CLEARED_HERE: i64 = 1;
pub(crate) const CLEARED_ON_PEER: i64 = 2;

pub(super) fn block_peer_text(kind: &str, text: &str) -> bool {
    READABLE.contains(&kind) && policy::classify(text) != Class::Ordinary
}

pub(crate) struct Store {
    pub db: Connection,
    pub blobs: PathBuf,
    pub archive: Option<PathBuf>,
    pub key: Zeroizing<[u8; 32]>,
    /// The vault public key, present only while the vault is ready.
    pub public: Option<[u8; 32]>,
    pub kem: Option<aws_lc_rs::kem::EncapsulationKey>,
    pub device: String,
    pub slots: agent::Slots,
    pub grants: std::collections::HashMap<String, i64>,
    /// The receipt of the agent request being run, recorded by the
    /// transaction that stores its clip.
    pub(crate) receipt: Option<agent::Receipt>,
    pub stages: agent::Stages,
    pub reset: Option<vault::Reset>,
    pub scan: archive::Scan,
    /// Held by maintenance and storage moves, whose file work runs without
    /// the history lock; identifies this opened history across their steps.
    pub file_work: std::sync::Arc<std::sync::Mutex<()>>,
    /// Which sync phase goes first in the next sync step.
    pub(crate) sync_turn: usize,
}
pub fn dir(path: &str) -> Result<PathBuf> {
    let p = Path::new(path);
    check(p.is_absolute(), "invalid", "absolute directory required")?;
    if path.starts_with("/Volumes/") {
        check(
            p.ancestors()
                .find(|p| p.parent() == Some(Path::new("/Volumes")))
                .is_some_and(Path::is_dir),
            "storage_unavailable",
            "External drive offline. Reconnect it.",
        )?;
    }
    let unavailable = |_: std::io::Error| {
        coded(
            "storage_unavailable",
            "A storage folder cannot be created or opened. Check access to it.",
        )
    };
    fs::create_dir_all(p).map_err(unavailable)?;
    fs::canonicalize(p).map_err(unavailable)
}
fn is_image(kind: &str) -> bool {
    matches!(kind, "png" | "webp" | "jpeg")
}
/// The key for attachments and archive files, derived from the history key.
pub(crate) fn attachment_key(history: &[u8; 32]) -> Zeroizing<[u8; 32]> {
    Zeroizing::new(blake3::derive_key(
        "Draupnir local attachment and archive v1",
        history,
    ))
}
pub(super) const SPOOL_LIMIT: i64 = 512 * 1024 * 1024;

/// The spool follows the encrypted database, including when an app group
/// moves. It is independent of changes to the configured attachment drive.
pub(super) fn spool(db: &Connection) -> Result<PathBuf> {
    let mut name = std::ffi::OsString::from(db.path().context("missing database path")?);
    name.push(".spool");
    Ok(PathBuf::from(name))
}

pub(super) fn attachment(db: &Connection, blobs: &Path, id: &str) -> Result<PathBuf> {
    let local: bool = db.query_row("SELECT spooled>0 FROM clips WHERE id=?", [id], |r| r.get(0))?;
    Ok(if local {
        spool(db)?.join(id)
    } else {
        blobs.join(id)
    })
}

/// Keep an encrypted file charged against the cap until it is removed.
pub(super) fn retire_attachment(db: &Connection, blobs: &Path, id: &str) -> Result<PathBuf> {
    let path = attachment(db, blobs, id)?;
    archive::defer(db, &path)?;
    db.execute(
        "UPDATE garbage SET spooled=(SELECT spooled FROM clips WHERE id=?1) WHERE path=?2",
        params![id, archive::path_str(&path)?],
    )?;
    Ok(path)
}

pub(super) fn spool_used(db: &Connection) -> Result<i64> {
    Ok(db.query_row(
        "SELECT coalesce((SELECT sum(spooled) FROM clips WHERE spooled>0),0)
                    +coalesce((SELECT sum(spooled) FROM garbage WHERE spooled>0),0)",
        [],
        |r| r.get(0),
    )?)
}

impl Store {
    fn stage_attachment(&self, id: &str, data: &[u8]) -> Result<(PathBuf, i64)> {
        let sealed = encrypt(&self.key, data, id)?;
        let path = if self.blobs_ready() {
            self.blobs.join(id)
        } else {
            let root = spool(&self.db)?;
            if !root.exists() {
                fs::create_dir(&root)?;
                archive::sync_dir(&root)?;
            }
            check(
                fs::symlink_metadata(&root)?.is_dir(),
                sync::STORAGE,
                "Invalid attachment spool.",
            )?;
            root.join(id)
        };
        let size = archive::stage(&self.db, &path, &sealed)?;
        Ok((path, size))
    }
}

/// Read and authenticate one attachment.
pub(crate) fn read_attachment(
    db: &Connection,
    blobs: &Path,
    key: &[u8; 32],
    id: &str,
) -> Result<Vec<u8>> {
    read_attachment_at(&attachment(db, blobs, id)?, key, id)
}

pub(super) fn read_attachment_at(path: &Path, key: &[u8; 32], id: &str) -> Result<Vec<u8>> {
    let sealed = fs::read(path).map_err(|_| {
        coded(
            "storage_unavailable",
            "Attachment unavailable. Reconnect the drive that holds it.",
        )
    })?;
    decrypt(key, &sealed, id).map_err(|error| {
        error.context(Coded {
            code: sync::STORAGE,
            message: "The attachment could not be verified.".into(),
        })
    })
}
/// Key a SQLCipher connection with the raw history key.
pub(crate) fn apply_key(db: &Connection, k: &[u8; 32]) -> Result<()> {
    // Sized once so no reallocation leaves a copy of the key behind.
    let mut pragma = Zeroizing::new(String::with_capacity(96));
    pragma.push_str("PRAGMA key = \"x'");
    for byte in k {
        write!(pragma, "{byte:02x}")?;
    }
    pragma.push_str("'\";");
    db.execute_batch(&pragma)?;
    Ok(())
}
/// The detector's verdict on a clip's text, OCR and, for markup, its source.
pub(crate) fn verdict(kind: &str, text: &str, ocr: &str, data: &[u8]) -> Class {
    let markup = if kind == "html" || kind == "rtf" {
        policy::classify_markup(&String::from_utf8_lossy(data))
    } else {
        Class::Ordinary
    };
    policy::classify(text)
        .max(policy::classify(ocr))
        .max(markup)
}
/// Identity of a clip's content for duplicate suppression.
pub(crate) fn digest(kind: &str, text: &str, data: &[u8]) -> [u8; 32] {
    let mut hasher = blake3::Hasher::new_derive_key("Draupnir clip content v1");
    for part in [kind.as_bytes(), text.as_bytes(), data] {
        hasher.update(&(part.len() as u64).to_le_bytes());
        hasher.update(part);
    }
    *hasher.finalize().as_bytes()
}
/// Limits every stored clip obeys, wherever it was captured. Remote clips are
/// stored through [`Store::capture`] too, so a device never keeps, and so never
/// uploads, a clip its peers refuse. The sync validator adds only checks that
/// are specific to the wire format.
pub(crate) fn validate(
    kind: &str,
    text: &str,
    ocr: &str,
    data: &[u8],
    label: &str,
    source: &str,
    created: i64,
) -> Result<()> {
    check(KINDS.contains(&kind), "invalid", "unknown clip kind")?;
    check(
        !text.is_empty() || !data.is_empty(),
        "invalid",
        "empty clip",
    )?;
    check(
        data.len() <= MAX_DATA,
        "too_large",
        "attachments are limited to 25 MiB",
    )?;
    check(
        text.len() + ocr.len() <= MAX_TEXT,
        "too_large",
        "text and OCR are limited to 1 MiB",
    )?;
    check(
        !is_image(kind) || !data.is_empty(),
        "invalid",
        "missing image data",
    )?;
    check(
        data.is_empty() || is_image(kind) || matches!(kind, "html" | "rtf"),
        "invalid",
        "unexpected binary content",
    )?;
    check(!source.is_empty(), "invalid", "missing source")?;
    check(
        (0..=LAST_DATE).contains(&created),
        "invalid",
        "invalid capture date",
    )?;
    validate_label(label)
}
/// A label chosen on this device. Labels are shown in every UI and synced,
/// so the full detector must find them ordinary. Labels from peers and labels
/// already stored keep the shared rule, so a detector update cannot reject or
/// quarantine them.
fn check_chosen_label(label: &str) -> Result<()> {
    check(
        policy::classify(label) == Class::Ordinary,
        "refused",
        "the label looks like a secret; choose another",
    )
}
pub(crate) fn validate_label(label: &str) -> Result<()> {
    check(
        label.len() <= MAX_LABEL,
        "invalid",
        "labels are limited to 128 bytes",
    )?;
    check(
        !policy::signature(label),
        "refused",
        "the label looks like a credential",
    )
}
/// Accept a PNG or JPEG preview of at most 96 KiB and 512 px on its longest side.
fn validate_thumbnail(data: &[u8]) -> Result<()> {
    check(
        data.len() <= MAX_THUMB,
        "too_large",
        "thumbnails are limited to 96 KiB",
    )?;
    let (width, height) = png_size(data)
        .or_else(|| jpeg_size(data))
        .ok_or_else(|| coded("invalid", "thumbnails must be PNG or JPEG"))?;
    check(
        (1..=THUMB_SIDE).contains(&width) && (1..=THUMB_SIDE).contains(&height),
        "invalid",
        "thumbnails are limited to 512 px per side",
    )
}
/// Width and height from a PNG's leading IHDR chunk.
fn png_size(data: &[u8]) -> Option<(u32, u32)> {
    let header = data.strip_prefix(b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR")?;
    let number = |at: usize| Some(u32::from_be_bytes(header.get(at..at + 4)?.try_into().ok()?));
    Some((number(0)?, number(4)?))
}

/// Width and height from a JPEG's frame header, found by walking its segments.
fn jpeg_size(data: &[u8]) -> Option<(u32, u32)> {
    let mut rest = data.strip_prefix(b"\xff\xd8")?;
    loop {
        // A marker is one or more 0xFF fill bytes followed by its code.
        let start = rest.iter().position(|b| *b != 0xff)?;
        if start == 0 {
            return None;
        }
        let marker = rest[start];
        rest = &rest[start + 1..];
        match marker {
            // Markers without a payload.
            0x01 | 0xd0..=0xd7 => continue,
            // Image start, image end or scan data before any frame header.
            0xd8..=0xda => return None,
            _ => {}
        }
        let length = usize::from(u16::from_be_bytes(rest.get(..2)?.try_into().ok()?));
        let segment = rest.get(2..length)?;
        // Start-of-frame markers; C4, C8 and CC are tables and an extension.
        if matches!(marker, 0xc0..=0xcf) && !matches!(marker, 0xc4 | 0xc8 | 0xcc) {
            let side = |at: usize| {
                let bytes = segment.get(at..at + 2)?.try_into().ok()?;
                Some(u32::from(u16::from_be_bytes(bytes)))
            };
            return Some((side(3)?, side(1)?));
        }
        rest = &rest[length..];
    }
}

/// A capture request after validation, before classification.
struct Clip<'a> {
    kind: &'a str,
    text: &'a str,
    ocr: &'a str,
    /// Borrowed from a wiped JSON decode or directly from a native caller.
    data: &'a [u8],
    source: &'a str,
    label: &'a str,
    pinned: bool,
    created: i64,
    import: &'a str,
    agent: &'a str,
    purpose: &'a str,
    /// Copied through the operating system from another device, so never agent-visible.
    universal: bool,
    /// For a restore: whether agents could read the clip before it was
    /// archived. Archives written before this was recorded count as not visible.
    visible_before: bool,
    thumb: Option<Vec<u8>>,
    /// The shell could not check the content (an image whose text
    /// recognition failed), so it is at least private.
    unchecked: bool,
    /// Only accepted from authenticated sync, never native capture.
    peer_detector: i64,
    peer_cleared: bool,
    /// The ID and device a remote clip already has.
    remote: Option<(String, &'a str)>,
}

impl<'a> Clip<'a> {
    fn parse(q: &'a Value, origin: Origin, data: &'a [u8]) -> Result<Self> {
        let created = match origin {
            Origin::Native | Origin::Remote => match q.get("created") {
                None | Some(Value::Null) => now(),
                Some(date) => date
                    .as_i64()
                    .ok_or_else(|| coded("invalid", "invalid capture date"))?
                    .min(now()),
            },
            Origin::Local | Origin::Restore | Origin::Rescue => now(),
        };
        let pinned = match q.get("pinned") {
            None | Some(Value::Null) => false,
            Some(pinned) => pinned
                .as_bool()
                .ok_or_else(|| coded("invalid", "invalid pin state"))?,
        };
        let unchecked = match (origin, q.get("private")) {
            (_, None | Some(Value::Null)) => false,
            (Origin::Native, Some(private)) => private
                .as_bool()
                .ok_or_else(|| coded("invalid", "invalid private flag"))?,
            _ => false,
        };
        let thumb = match (origin, q["thumb"].as_str()) {
            (Origin::Native, Some(encoded)) => {
                let thumb = decode(encoded)?;
                validate_thumbnail(&thumb)?;
                Some(thumb)
            }
            _ => None,
        };
        let remote = match origin {
            Origin::Remote => Some((
                uuid::Uuid::parse_str(req(q, "id")?)
                    .map_err(|_| coded("invalid", "invalid clip ID"))?
                    .to_string(),
                req(q, "device")?,
            )),
            _ => None,
        };
        let clip = Clip {
            kind: req(q, "kind")?,
            text: s(q, "text"),
            ocr: s(q, "ocr"),
            data,
            source: s(q, "source"),
            label: s(q, "label"),
            pinned,
            created,
            import: s(q, "importId"),
            agent: s(q, "agent"),
            purpose: s(q, "purpose"),
            universal: q["remote"].as_bool().unwrap_or(false),
            visible_before: origin == Origin::Restore && q["visible"] == true,
            thumb,
            unchecked,
            peer_detector: q["detector"].as_i64().unwrap_or(0),
            peer_cleared: origin == Origin::Remote && q["declassified"] == true,
            remote,
        };
        validate(
            clip.kind,
            clip.text,
            clip.ocr,
            clip.data,
            clip.label,
            clip.source,
            clip.created,
        )?;
        if origin == Origin::Native {
            check_chosen_label(clip.label)?;
        }
        Ok(clip)
    }

    /// An older sender may have missed a signature known here. A rescue
    /// and an authenticated owner clearance survive detector changes.
    fn class(&self, origin: Origin) -> Class {
        match origin {
            Origin::Rescue => Class::Ordinary,
            Origin::Remote if self.peer_cleared || self.peer_detector >= DETECTOR => {
                Class::Ordinary
            }
            Origin::Native | Origin::Local | Origin::Restore | Origin::Remote => {
                let floor = if self.unchecked {
                    Class::Private
                } else {
                    Class::Ordinary
                };
                verdict(self.kind, self.text, self.ocr, self.data).max(floor)
            }
        }
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Placement {
    Ordinary,
    Private,
    Vault,
}
impl Placement {
    fn class(self) -> &'static str {
        match self {
            Placement::Ordinary => "ordinary",
            Placement::Private => "private",
            Placement::Vault => "secret",
        }
    }
}

const FIELDS: &str =
    "id,kind,substr(text,1,512),device,source,created,pinned,label,agent,purpose,remote,private,
    EXISTS(SELECT 1 FROM thumbs WHERE thumbs.id=clips.id)";
fn item(r: &Row) -> rusqlite::Result<Value> {
    Ok(json!({
        "id": r.get::<_, String>(0)?,
        "kind": r.get::<_, String>(1)?,
        "text": r.get::<_, String>(2)?,
        "device": r.get::<_, String>(3)?,
        "source": r.get::<_, String>(4)?,
        "created": r.get::<_, i64>(5)?,
        "pinned": r.get::<_, bool>(6)?,
        "label": r.get::<_, String>(7)?,
        "agent": r.get::<_, String>(8)?,
        "purpose": r.get::<_, String>(9)?,
        "remote": r.get::<_, bool>(10)?,
        "private": r.get::<_, bool>(11)?,
        "thumb": r.get::<_, bool>(12)?,
    }))
}
/// A query as a trigram index phrase, or None when it is too short for the
/// index and a substring scan applies.
pub(crate) fn phrase(query: &str) -> Option<String> {
    (query.chars().count() >= 3).then(|| format!("\"{}\"", query.replace('"', "\"\"")))
}
/// Keyset paging anchor: `created` and `id` of the last item shown. An
/// anchor deleted meanwhile pages from its second instead; the shell drops
/// any item it already shows.
pub(crate) fn before(q: &Value) -> Result<(i64, &str)> {
    Ok(match q.get("before") {
        None | Some(Value::Null) => (i64::MAX, ""),
        Some(before) => (
            before["created"]
                .as_i64()
                .ok_or_else(|| coded("invalid", "before needs created and id"))?,
            req(before, "id")?,
        ),
    })
}
/// Map a missing row to `not_found`.
pub(crate) fn found<T>(row: rusqlite::Result<T>, what: &str) -> Result<T> {
    row.optional()?
        .ok_or_else(|| coded("not_found", format!("{what} not found")))
}

impl Store {
    pub(super) fn connect(
        q: &Value,
        flags: rusqlite::OpenFlags,
    ) -> Result<(Connection, Zeroizing<[u8; 32]>)> {
        let k = Zeroizing::new(key(req(q, "key")?)?);
        let path = Path::new(req(q, "db")?);
        check(
            path.is_absolute() && path.parent().is_some(),
            "invalid",
            "absolute database path required",
        )?;
        let unavailable = || {
            coded(
                "storage_unavailable",
                "The history database cannot be opened. Check access to the Draupnir data folder.",
            )
        };
        if flags.contains(rusqlite::OpenFlags::SQLITE_OPEN_CREATE)
            && let Some(parent) = path.parent()
        {
            fs::create_dir_all(parent).map_err(|_| unavailable())?;
        }
        let db = Connection::open_with_flags(path, flags).map_err(|_| unavailable())?;
        apply_key(&db, &k)?;
        let version: String = db.query_row("PRAGMA cipher_version", [], |r| r.get(0))?;
        ensure!(!version.is_empty(), "SQLCipher missing");
        // The first read decrypts the first page, so a wrong key stops here.
        db.query_row("SELECT count(*) FROM sqlite_master", [], |r| {
            r.get::<_, i64>(0)
        })
        .map_err(|e| match e.sqlite_error_code() {
            Some(rusqlite::ErrorCode::NotADatabase) => coded(
                "unauthorized",
                "The history key does not open this database, or the database is damaged.",
            ),
            _ => e.into(),
        })?;
        // SQLite can silently fall back to read-only when the Windows
        // read-only attribute or Unix permissions block writes. Stop
        // before backing up a history we cannot upgrade. Vault inspection
        // explicitly opens read-only and needs no write access.
        if flags.contains(rusqlite::OpenFlags::SQLITE_OPEN_READ_WRITE) && db.is_readonly("main")? {
            return Err(coded(
                sync::STORAGE,
                "History is read-only. Check write access to the database and its folder.",
            ));
        }
        db.execute_batch("PRAGMA temp_store=MEMORY; PRAGMA secure_delete=ON;")?;
        Ok((db, k))
    }

    /// Open history. The vault never blocks it: when its keys cannot be bound,
    /// history opens with the vault unavailable and the reason in the reply.
    pub fn open(q: &Value) -> Result<(Self, Value)> {
        let (mut db, k) = Self::connect(q, rusqlite::OpenFlags::default())?;
        let mut problems = migrate::apply(&mut db, Path::new(req(q, "db")?), &k)?;
        let binding = q["publicKey"]
            .as_str()
            .map(key)
            .transpose()
            .and_then(|public| {
                let kem = vault::kem_bytes(q.get("vaultMLKEM768"))?;
                Ok((public, vault::bind(&db, public, kem.as_deref())?))
            });
        let (public, kem, reason) = match binding {
            Ok((Some(public), kem)) => (Some(public), kem, None),
            Ok((None, _)) => (
                None,
                None,
                Some("This device has no Sensitive Vault.".into()),
            ),
            Err(e) => (None, None, Some(e.to_string())),
        };
        let (blobs, archive) = Self::storage_paths(&db, q)?;
        let mut store = Self {
            db,
            blobs,
            archive,
            key: attachment_key(&k),
            public,
            kem,
            device: req(q, "device")?.into(),
            slots: Default::default(),
            grants: Default::default(),
            receipt: None,
            stages: Default::default(),
            reset: None,
            scan: Default::default(),
            file_work: Default::default(),
            sync_turn: 0,
        };
        // Slots live in memory only, so their receipts must not outlive them.
        store
            .db
            .execute("DELETE FROM receipts WHERE op LIKE 'slot.%'", [])?;
        store.fill_digests()?;
        store.reclassify()?;
        // A detector upgrade can mask a clip that already has a digest.
        // Count each unavailable attachment once, after both passes.
        let unavailable = store.db.query_row(
            "SELECT count(*) FROM clips WHERE digest IS NULL OR checked<0",
            [],
            |r| r.get::<_, i64>(0),
        )?;
        if unavailable > 0 {
            problems.push(archive::attachment_problem(unavailable));
        }
        let mut opened = json!({"vault": if public.is_some() { "ready" } else { "unavailable" }});
        if let Some(reason) = reason {
            opened["vaultReason"] = json!(reason);
        }
        if !problems.is_empty() {
            opened["problems"] = json!(problems);
        }
        Ok((store, opened))
    }

    pub fn list(&self, q: &Value) -> Result<Value> {
        let query = s(q, "query");
        let label = s(q, "label");
        let limit = q["limit"].as_i64().unwrap_or(50).clamp(1, 200);
        let board = s(q, "board");
        let condition = match board {
            "" | "all" => "1",
            "pinned" => "pinned",
            "staged" => "agent!=''",
            "private" => "private",
            _ => return Err(coded("invalid", "unknown board")),
        };
        // Private clips appear, masked by the shell, only in the unfiltered
        // full history and on their own board. A search never matches them:
        // a masked result would confirm a guessed secret.
        let private_listed =
            query.is_empty() && (board == "private" || (label.is_empty() && condition == "1"));
        let board = if private_listed {
            format!("{condition} AND (?1='' OR label=?1)")
        } else {
            format!("{condition} AND (?1='' OR label=?1) AND NOT private")
        };
        let (filter, term) = match phrase(query) {
            Some(phrase) => (
                "rowid IN (SELECT rowid FROM search WHERE search MATCH ?2)",
                phrase,
            ),
            None => (
                "(?2='' OR instr(lower(text||ocr||label||purpose),lower(?2))>0)",
                query.into(),
            ),
        };
        let (created, anchor) = before(q)?;
        let read_fields = agent::read_fields();
        let sql = format!(
            "SELECT {FIELDS},{read_fields} FROM clips WHERE {board} AND {filter}
             AND (created,ord) < (?4, coalesce((SELECT ord FROM clips WHERE id=?5), 9223372036854775807))
             ORDER BY created DESC,ord DESC LIMIT ?3"
        );
        let items = self
            .db
            .prepare(&sql)?
            .query_map(params![label, term, limit, created, anchor], |row| {
                let mut value = item(row)?;
                value["grantable"] = json!(
                    agent::read_rule(
                        s(&value, "kind"),
                        row.get(13)?,
                        value["private"] == true,
                        row.get(14)?
                    )
                    .is_ok()
                );
                Ok(value)
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        Ok(json!({"items":items}))
    }
    pub fn boards(&self) -> Result<Value> {
        let labels = self
            .db
            .prepare("SELECT DISTINCT label FROM clips WHERE label!='' AND NOT private ORDER BY label COLLATE NOCASE")?
            .query_map([], |r| r.get::<_, String>(0))?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        Ok(json!({"labels":labels}))
    }
    pub fn metadata(&self, id: &str) -> Result<(Value, bool)> {
        found(
            self.db.query_row(
                &format!("SELECT {FIELDS},text,ocr,blob,visible FROM clips WHERE id=?"),
                [id],
                |r| {
                    let mut value = item(r)?;
                    value["text"] = json!(r.get::<_, String>(13)?);
                    value["ocr"] = json!(r.get::<_, String>(14)?);
                    // Kept in archive headers, so a restore never widens it.
                    value["visible"] = json!(r.get::<_, bool>(16)?);
                    Ok((value, r.get::<_, bool>(15)?))
                },
            ),
            "clip",
        )
    }
    pub fn full(&self, id: &str) -> Result<Value> {
        let (mut value, blob) = self.metadata(id)?;
        if blob {
            value["data"] = json!(b64(read_attachment(&self.db, &self.blobs, &self.key, id)?));
        }
        Ok(value)
    }
    pub fn get(&self, id: &str, mode: &str) -> Result<Value> {
        let value = match mode {
            "plain" | "strip" => {
                let (mut value, _) = self.metadata(id)?;
                if mode == "strip" {
                    value["text"] = json!(policy::strip(s(&value, "text"))?);
                }
                value["kind"] = json!("text");
                value
            }
            "original" | "" => self.full(id)?,
            _ => return Err(coded("invalid", "invalid paste mode")),
        };
        Ok(json!({"item":value}))
    }
    pub fn edit(&mut self, q: &Value) -> Result<Value> {
        let id = req(q, "id")?;
        let label = s(q, "label");
        let pinned = q["pinned"]
            .as_bool()
            .ok_or_else(|| coded("invalid", "missing pinned"))?;
        let tx = self.db.transaction()?;
        let (was_pinned, current): (bool, String) = found(
            tx.query_row("SELECT pinned,label FROM clips WHERE id=?", [id], |r| {
                Ok((r.get(0)?, r.get(1)?))
            }),
            "clip",
        )?;
        // Only a new label is checked; one already stored, perhaps from a
        // peer, never blocks a pin change.
        if label != current {
            validate_label(label)?;
            check_chosen_label(label)?;
        }
        tx.execute(
            "UPDATE clips SET pinned=?1,label=?2,grace=CASE WHEN NOT ?1 AND ?2='' AND (pinned OR label!='') THEN max(grace,?3) ELSE grace END WHERE id=?4",
            params![pinned, label, now() + DAY, id],
        )?;
        let edits = if pinned == was_pinned { 0 } else { EDIT_PIN }
            | if label == current { 0 } else { EDIT_LABEL };
        remember_edit(&tx, id, edits)?;
        tx.commit()?;
        Ok(json!({}))
    }

    /// The class `capture` would give, without storing anything.
    pub(crate) fn capture_class(&self, q: &Value, origin: Origin) -> Result<&'static str> {
        let bytes = Zeroizing::new(decode(s(q, "data"))?);
        let clip = Clip::parse(q, origin, &bytes)?;
        let class = clip.class(origin);
        Ok(self.placement(&clip, class, origin).class())
    }

    pub fn capture(&mut self, q: &Value, origin: Origin) -> Result<Value> {
        let bytes = Zeroizing::new(decode(s(q, "data"))?);
        self.capture_bytes(q, origin, &bytes)
    }

    pub(super) fn capture_bytes(
        &mut self,
        q: &Value,
        origin: Origin,
        data: &[u8],
    ) -> Result<Value> {
        let clip = Clip::parse(q, origin, data)?;
        let class = clip.class(origin);
        self.store(clip, class, origin)
    }

    /// Store a classified clip. Nothing is dropped: a secret the vault cannot
    /// keep stays on this device as a private clip.
    fn store(&mut self, clip: Clip, class: Class, origin: Origin) -> Result<Value> {
        let placement = self.placement(&clip, class, origin);
        if !clip.import.is_empty()
            && self
                .db
                .prepare("SELECT 1 FROM imports WHERE origin=?")?
                .exists([clip.import])?
        {
            return Ok(json!({"class":placement.class(),"duplicate":true}));
        }
        let ordinary = placement == Placement::Ordinary;
        // Whether this capture is a copy made on this device that agents may
        // read while it is recent.
        let visible = ordinary
            && match origin {
                Origin::Native | Origin::Local => {
                    !clip.universal && clip.import.is_empty() && READABLE.contains(&clip.kind)
                }
                Origin::Restore => clip.visible_before,
                Origin::Remote | Origin::Rescue => false,
            };
        let digest = digest(clip.kind, clip.text, clip.data);
        // Only the clipboard repeats itself. A labelled or pinned capture is a
        // deliberate prefill, and a stage is attributed to its agent.
        if origin == Origin::Native
            && clip.label.is_empty()
            && !clip.pinned
            && let Some((id, class)) = self.repeat(&digest, placement, visible, &clip)?
        {
            return Ok(json!({"id":id,"class":class,"duplicate":true}));
        }
        if placement == Placement::Vault {
            let id = uuid::Uuid::new_v4().to_string();
            let mut item = json!({"kind":clip.kind,"text":clip.text,"ocr":clip.ocr,
                "source":clip.source});
            item["data"] = Value::String(b64(clip.data));
            let stored = self.deposit_import(
                &id,
                clip.created,
                clip.source,
                clip.kind,
                &item,
                clip.import,
            );
            wipe(&mut item);
            stored?;
            return Ok(json!({"id":id,"class":"secret"}));
        }
        let private = placement == Placement::Private;
        let (id, device) = match &clip.remote {
            Some((id, device)) => (id.clone(), *device),
            None => (uuid::Uuid::new_v4().to_string(), self.device.as_str()),
        };
        let syncable = ordinary && clip.kind != "file";
        let blob = !clip.data.is_empty();
        let staged = if blob {
            Some(
                self.stage_attachment(&id, clip.data)
                    .map_err(archive::write_error)?,
            )
        } else {
            None
        };
        // An import keeps its original date for display and ordering, but its
        // retention counts from now, so an old import never expires at once.
        let grace = match self.days()? {
            days if days > 0 && !clip.import.is_empty() => now() + days * DAY,
            _ => 0,
        };
        let agent_blocked = origin == Origin::Remote && block_peer_text(clip.kind, clip.text);
        let clearance = if origin == Origin::Rescue {
            CLEARED_HERE
        } else if clip.peer_cleared {
            CLEARED_ON_PEER
        } else {
            0
        };
        let tx = self.db.transaction()?;
        tx.execute(
            "INSERT INTO clips(id,kind,text,ocr,created,source,device,remote,pinned,label,agent,purpose,
             visible,syncable,hoardable,blob,private,digest,declassified,grace,seen,checked,agent_blocked,ord)
             VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,(SELECT coalesce(max(ord),0)+1 FROM clips))",
            params![
                id,
                clip.kind,
                clip.text,
                clip.ocr,
                clip.created,
                clip.source,
                device,
                origin == Origin::Remote,
                clip.pinned,
                clip.label,
                clip.agent,
                clip.purpose,
                visible,
                syncable,
                syncable,
                blob,
                private,
                digest,
                clearance,
                grace,
                if visible { now() } else { 0 },
                DETECTOR,agent_blocked
            ],
        )?;
        if let Some((path, size)) = staged {
            if size > 0 {
                tx.execute("UPDATE clips SET spooled=? WHERE id=?", params![size, id])?;
            }
            archive::retain(&tx, &path)?;
        }
        if !clip.import.is_empty() {
            tx.execute("INSERT INTO imports(origin) VALUES(?)", [clip.import])?;
        }
        if let Some(thumb) = &clip.thumb {
            tx.execute("INSERT INTO thumbs VALUES(?,?)", params![id, thumb])?;
        }
        if origin == Origin::Remote && private {
            hold_private_edits(&tx, &id)?;
        }
        if origin != Origin::Remote && syncable {
            queue_put(&tx, &id, EDIT_ALL)?;
        }
        if let Some(receipt) = self.receipt.take() {
            receipt.record(&tx, Some(&json!({"id":id})), &id)?;
        }
        tx.commit()?;
        Ok(json!({"id":id,"class":placement.class()}))
    }

    fn placement(&self, clip: &Clip, class: Class, origin: Origin) -> Placement {
        match class {
            Class::Ordinary => Placement::Ordinary,
            Class::Private => Placement::Private,
            // A restore, which an agent can trigger, never fills the vault.
            // The vault keeps neither labels nor pins and drops entries after
            // 30 days, so it takes only a fresh, unannotated secret.
            Class::Secret
                if !matches!(origin, Origin::Restore | Origin::Remote)
                    && self.public.is_some()
                    && clip.label.is_empty()
                    && !clip.pinned
                    && clip.created > now() - VAULT_DAYS * DAY =>
            {
                Placement::Vault
            }
            Class::Secret => Placement::Private,
        }
    }

    /// Find the clip a capture repeats and reply with its class. Unless the
    /// user pinned or labelled it, move it to the top (and so to the top of
    /// every peer). Identical content takes the stronger verdict: a repeat
    /// found private or secret makes every ordinary copy private and
    /// withdraws it, except copies the user declared not a secret, and it
    /// never goes to the vault a second time. A copy agents may read counts as a fresh local
    /// observation of the clip, whatever its origin, so its recency window
    /// starts again here and nowhere else.
    fn repeat(
        &mut self,
        digest: &[u8; 32],
        placement: Placement,
        visible: bool,
        clip: &Clip,
    ) -> Result<Option<(String, &'static str)>> {
        let Some((id, kept, created, private, blob)) = self
            .db
            .query_row(
                "SELECT id,pinned OR label!='',created,private,blob
                 FROM clips WHERE digest=? ORDER BY created DESC,ord DESC LIMIT 1",
                [digest],
                |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, bool>(1)?,
                        r.get::<_, i64>(2)?,
                        r.get::<_, bool>(3)?,
                        r.get::<_, bool>(4)?,
                    ))
                },
            )
            .optional()?
        else {
            return Ok(None);
        };
        // A stronger privacy verdict must survive even if repairing a
        // damaged attachment then fails or the app stops mid-write. Leave
        // the import receipt and recency update for a successful retry.
        let mut private = private;
        if placement != Placement::Ordinary {
            let tx = self.db.transaction()?;
            let demoted = tx
                .prepare(
                    "SELECT id FROM clips WHERE digest=? AND (NOT private OR checked<0) AND NOT declassified",
                )?
                .query_map([digest], |r| r.get::<_, String>(0))?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            for copy in &demoted {
                Store::withdraw(&tx, self.archive.as_deref(), copy)?;
            }
            tx.commit()?;
            for copy in demoted {
                private |= copy == id;
                self.grants.remove(&copy);
            }
        }
        if blob {
            self.repair_attachment(&id, digest, clip.data)?;
        }
        let tx = self.db.transaction()?;
        // An import keeps its original date, so it never moves a newer copy
        // down. A copy within the same second still moves to the top here.
        if !kept && clip.created >= created {
            tx.execute(
                "UPDATE clips SET created=?1,ord=(SELECT max(ord)+1 FROM clips) WHERE id=?2",
                params![clip.created, id],
            )?;
            if clip.created > created {
                remember_edit(&tx, &id, EDIT_DATE)?;
            }
        }
        if visible && !private {
            tx.execute(
                "UPDATE clips SET visible=1,seen=? WHERE id=?",
                params![now(), id],
            )?;
        }
        if !clip.import.is_empty() {
            tx.execute("INSERT INTO imports(origin) VALUES(?)", [clip.import])?;
        }
        if let Some(thumb) = &clip.thumb {
            tx.execute(
                "INSERT OR IGNORE INTO thumbs VALUES(?,?)",
                params![id, thumb],
            )?;
        }
        tx.commit()?;
        let class = if private { "private" } else { "ordinary" };
        Ok(Some((id, class)))
    }

    /// Before incoming bytes are discarded as a duplicate, check that the
    /// stored attachment they repeat still reads back as the same content,
    /// and rewrite it from them when it is missing or damaged. While the
    /// attachment folder is offline nothing can be checked or written; the
    /// stored copy is assumed intact on the absent drive.
    fn repair_attachment(&self, id: &str, expected: &[u8; 32], data: &[u8]) -> Result<()> {
        let path = attachment(&self.db, &self.blobs, id)?;
        if !path.parent().is_some_and(Path::is_dir) {
            return Ok(());
        }
        match read_attachment(&self.db, &self.blobs, &self.key, id) {
            Err(error) if code_of(&error) == sync::STORAGE => {}
            Err(error) => return Err(error),
            Ok(stored) => {
                let stored = Zeroizing::new(stored);
                let (kind, text): (String, String) =
                    self.db
                        .query_row("SELECT kind,text FROM clips WHERE id=?", [id], |r| {
                            Ok((r.get(0)?, r.get(1)?))
                        })?;
                if digest(&kind, &text, &stored) == *expected {
                    return Ok(());
                }
            }
        }
        archive::replace(&self.db, &path, &encrypt(&self.key, data, id)?)
            .map_err(archive::write_error)
    }

    /// The storage folders in use: those of the last committed `paths`,
    /// which take precedence over the folders `open` was given.
    pub fn storage(&self) -> Result<Value> {
        let mut folders = json!({"blobs": archive::path_str(&self.blobs)?});
        if let Some(archive) = &self.archive {
            folders["archive"] = json!(archive::path_str(archive)?);
        }
        Ok(folders)
    }

    pub fn thumbnail(&self, id: &str) -> Result<Value> {
        let (data, private): (Vec<u8>, bool) = found(
            self.db.query_row(
                "SELECT data,private FROM thumbs JOIN clips USING(id) WHERE id=?",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            ),
            "thumbnail",
        )?;
        Ok(json!({"data":b64(data),"private":private}))
    }

    pub(super) fn attachment_snapshot(&self, id: &str) -> Result<(Value, Vec<u8>)> {
        let (kind, private, blob): (String, bool, bool) = found(
            self.db.query_row(
                "SELECT kind,private,blob FROM clips WHERE id=?",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            ),
            "clip",
        )?;
        check(blob, "invalid", "This clip has no attachment.")?;
        let data = read_attachment(&self.db, &self.blobs, &self.key, id)?;
        Ok((json!({"id":id,"kind":kind,"private":private}), data))
    }

    pub fn privacy(&self, id: &str) -> Result<Value> {
        let private: bool = found(
            self.db
                .query_row("SELECT private FROM clips WHERE id=?", [id], |r| r.get(0)),
            "clip",
        )?;
        Ok(json!({"private":private}))
    }

    pub fn set_thumbnail(&mut self, id: &str, encoded: &str) -> Result<Value> {
        let data = decode(encoded)?;
        validate_thumbnail(&data)?;
        let stored = self.db.execute(
            "INSERT OR REPLACE INTO thumbs SELECT id,?2 FROM clips WHERE id=?1",
            params![id, data],
        )?;
        check(stored == 1, "not_found", "clip not found")?;
        Ok(json!({}))
    }

    /// The user's "Not a secret": a private clip becomes ordinary history.
    pub fn declassify(&mut self, id: &str) -> Result<Value> {
        let tx = self.db.transaction()?;
        // Remote origin survives forgetting an account, even though its
        // versions are dropped until this device joins it again.
        let (syncable, published, masked): (bool, bool, bool) = found(
            tx.query_row(
                "SELECT kind!='file', remote OR EXISTS(SELECT 1 FROM versions WHERE id=?1),
                        checked<0 FROM clips WHERE id=?1",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            ),
            "clip",
        )?;
        check(
            !masked,
            sync::STORAGE,
            "Reconnect storage so the attachment can be checked first.",
        )?;
        // Agent visibility is never widened after capture. The user can still
        // share the clip with an explicit grant.
        if tx.execute(
            "UPDATE clips SET private=0,declassified=?3,syncable=?2,hoardable=?2 AND NOT EXISTS(SELECT 1 FROM withdrawals WHERE id=?1) WHERE id=?1 AND private",
            params![id, syncable, CLEARED_HERE],
        )? == 1
            && syncable
        {
            // Clearing a received copy is not a pin, label or date edit.
            // A withdrawn ID gets its full publication through rebirth.
            queue_put(&tx, id, if published { EDIT_CLEARED } else { EDIT_ALL })?;
        }
        tx.commit()?;
        Ok(json!({}))
    }

    pub(crate) fn vault_ready(&self) -> Result<[u8; 32]> {
        self.public
            .ok_or_else(|| coded("vault_unavailable", "The Sensitive Vault is unavailable."))
    }

    /// The user's "Move to Vault" for a private clip. The vault's 30 days
    /// start now. The entry, the withdrawal of any copy that reached the relay
    /// and the removal from history commit together; files that cannot be
    /// removed yet are reported like `delete` does.
    pub fn vault_move(&mut self, id: &str) -> Result<Value> {
        let public = self.vault_ready()?;
        let mut item = self.vault_item(id)?;
        let vault = uuid::Uuid::new_v4().to_string();
        let moved = self.move_to_vault(public, id, &vault, &item);
        wipe(&mut item);
        let waiting = moved?;
        let problems = if waiting > 0 {
            vec![archive::storage_problem(waiting)]
        } else {
            Vec::new()
        };
        Ok(json!({"id":vault,"problems":problems}))
    }

    /// The vault item for a private clip: its content and source.
    fn vault_item(&self, id: &str) -> Result<Value> {
        let (mut clip, blob) = self.metadata(id)?;
        let private = clip["private"] == true;
        let mut item = json!({});
        for field in ["kind", "text", "ocr", "source"] {
            item[field] = clip[field].take();
        }
        wipe(&mut clip);
        if !private {
            wipe(&mut item);
            return Err(coded("invalid", "only private clips move to the vault"));
        }
        if blob {
            match read_attachment(&self.db, &self.blobs, &self.key, id) {
                Ok(data) => item["data"] = Value::String(b64(Zeroizing::new(data).as_slice())),
                Err(error) => {
                    wipe(&mut item);
                    return Err(error);
                }
            }
        }
        Ok(item)
    }

    /// Deposit `item` as vault entry `vault` and remove clip `id` in one
    /// transaction. Returns how many of its files wait for removal.
    fn move_to_vault(
        &mut self,
        public: [u8; 32],
        id: &str,
        vault: &str,
        item: &Value,
    ) -> Result<i64> {
        let tx = self.db.transaction()?;
        seal_entry(
            &tx,
            public,
            self.kem.as_ref(),
            vault,
            now(),
            s(item, "source"),
            s(item, "kind"),
            item,
        )?;
        let mut paths = Store::withdraw(&tx, self.archive.as_deref(), id)?;
        paths.extend(archive::remove_clip(
            &tx,
            &self.blobs,
            self.archive.as_deref(),
            id,
            false,
            false,
        )?);
        tx.commit()?;
        self.grants.remove(id);
        archive::remove_now(&self.db, &paths)
    }

    /// Count vault entries without any key, so a shell can show the count.
    pub fn vault_summary(&self) -> Result<Value> {
        let (count, newest): (i64, Option<i64>) = self.db.query_row(
            "SELECT count(*),max(created) FROM vault WHERE created>?",
            [now() - VAULT_DAYS * DAY],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        let mut summary = json!({"count":count});
        if let Some(newest) = newest {
            summary["newest"] = json!(newest);
        }
        Ok(summary)
    }

    pub fn generate(&mut self, q: &Value) -> Result<Value> {
        let length = q["length"].as_u64().unwrap_or(24);
        check(
            (12..=128).contains(&length),
            "invalid",
            "length must be 12–128",
        )?;
        let chars = b"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!@#$%&*-_+=?";
        let mut pw = Zeroizing::new(String::with_capacity(length as usize));
        loop {
            pw.clear();
            for _ in 0..length {
                pw.push(chars[OsRng.gen_range(0..chars.len())] as char)
            }
            if pw.contains(|c: char| c.is_ascii_digit())
                && pw.contains(|c: char| c.is_ascii_uppercase())
                && pw.contains(|c: char| c.is_ascii_lowercase())
                && pw.contains(|c: char| !c.is_ascii_alphanumeric())
            {
                break;
            }
        }
        let id = uuid::Uuid::new_v4().to_string();
        let mut item = json!({"kind":"password","text":pw.as_str()});
        let stored = self.deposit(&id, now(), "Generator", "password", &item);
        wipe(&mut item);
        stored?;
        Ok(json!({"id":id}))
    }

    pub fn deposit(
        &mut self,
        id: &str,
        created: i64,
        source: &str,
        kind: &str,
        item: &Value,
    ) -> Result<()> {
        self.deposit_import(id, created, source, kind, item, "")
    }
    fn deposit_import(
        &mut self,
        id: &str,
        created: i64,
        source: &str,
        kind: &str,
        item: &Value,
        import: &str,
    ) -> Result<()> {
        let public = self.vault_ready()?;
        let tx = self.db.transaction()?;
        seal_entry(
            &tx,
            public,
            self.kem.as_ref(),
            id,
            created,
            source,
            kind,
            item,
        )?;
        if !import.is_empty() {
            tx.execute("INSERT INTO imports(origin) VALUES(?)", [import])?;
        }
        tx.commit()?;
        Ok(())
    }
    pub fn vault(&mut self, op: &str, q: &Value) -> Result<Value> {
        let private = Zeroizing::new(key(req(q, "privateKey")?)?);
        self.unlock_vault(op, s(q, "id"), &private, None)
    }
    pub fn unlock_vault(
        &mut self,
        op: &str,
        id: &str,
        private: &[u8; 32],
        entry: Option<&[u8; 32]>,
    ) -> Result<Value> {
        check(
            matches!(op, "vault" | "reveal" | "rescue" | "vaultReset"),
            "invalid",
            "invalid vault operation",
        )?;
        if op == "vaultReset" {
            return self.vault_reset(id, private, entry);
        }
        let public = self.vault_ready()?;
        let secret = crypto_box::SecretKey::from(*private);
        check(
            *secret.public_key().as_bytes() == public,
            "unauthorized",
            "vault key rejected",
        )?;
        let fresh = now() - VAULT_DAYS * DAY;
        if op == "vault" {
            let items = self
                .db
                .prepare("SELECT id,created,source,kind FROM vault WHERE created>? ORDER BY created DESC,rowid DESC")?
                .query_map([fresh], |r| {
                    Ok(json!({"id":r.get::<_,String>(0)?,"created":r.get::<_,i64>(1)?,
                        "source":r.get::<_,String>(2)?,"kind":r.get::<_,String>(3)?}))
                })?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            return Ok(json!({"items":items}));
        }
        let (k, data, kind): ([u8; 32], Vec<u8>, String) = found(
            self.db.query_row(
                "SELECT key,boxed,kind FROM vault JOIN epochs USING(epoch) WHERE id=? AND created>?",
                params![id, fresh],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            ),
            "vault entry",
        )?;
        let k = Zeroizing::new(k);
        let boxed = vault::open(data, entry, id)?;
        let mut value: Value =
            serde_json::from_slice(&unseal(&secret, &decrypt(&k, &boxed, id)?)?)?;
        if op == "reveal" {
            return Ok(wrap("item", value));
        }
        if kind == "password" {
            wipe(&mut value);
            return Err(coded(
                "refused",
                "generated passwords cannot be declassified",
            ));
        }
        let result = self.capture(&value, Origin::Rescue);
        wipe(&mut value);
        let result = result?;
        self.db.execute("DELETE FROM vault WHERE id=?", [id])?;
        Ok(result)
    }
    pub fn forget(&mut self, id: &str) -> Result<Value> {
        self.db.execute("DELETE FROM vault WHERE id=?", [id])?;
        Ok(json!({}))
    }
}
/// Write one vault entry inside the caller's transaction, under the epoch
/// key of its creation day and, when bound, the enclave key.
#[allow(clippy::too_many_arguments)]
fn seal_entry(
    tx: &Connection,
    public: [u8; 32],
    kem: Option<&aws_lc_rs::kem::EncapsulationKey>,
    id: &str,
    created: i64,
    source: &str,
    kind: &str,
    item: &Value,
) -> Result<()> {
    let epoch = created / DAY;
    tx.execute(
        "INSERT OR IGNORE INTO epochs VALUES(?,?)",
        params![epoch, OsRng.r#gen::<[u8; 32]>().as_slice()],
    )?;
    let k: Zeroizing<[u8; 32]> = Zeroizing::new(tx.query_row(
        "SELECT key FROM epochs WHERE epoch=?",
        [epoch],
        |r| r.get(0),
    )?);
    let boxed = encrypt(&k, &seal(public, &encode_exact(item, 0))?, id)?;
    let boxed = match kem {
        Some(pk) => vault::protect(pk, &boxed, id)?,
        None => boxed,
    };
    tx.execute(
        "INSERT INTO vault VALUES(?,?,?,?,?,?)",
        params![id, created, source, kind, boxed, epoch],
    )?;
    Ok(())
}

/// Preserve a deletion's nonce across repeated or overlapping requests.
pub(super) fn ensure_deletion(db: &Connection, id: &str) -> Result<()> {
    if !db
        .prepare(
            "SELECT 1 FROM pending WHERE id=?1 AND op='delete'
         UNION ALL SELECT 1 FROM tombstones WHERE id=?1 AND manual",
        )?
        .exists([id])?
    {
        queue_delete(db, id)?;
    }
    Ok(())
}

pub fn queue_delete(db: &Connection, id: &str) -> Result<()> {
    db.execute(
        "INSERT OR REPLACE INTO pending(id,op,nonce) VALUES(?,'delete',?)",
        params![id, uuid::Uuid::new_v4().to_string()],
    )?;
    Ok(())
}

/// Which fields a queued upload changes. In a merge with a concurrent remote
/// version, the fields it does not change take the remote value.
pub(crate) const EDIT_DATE: i64 = 1;
pub(crate) const EDIT_PIN: i64 = 2;
pub(crate) const EDIT_LABEL: i64 = 4;
pub(crate) const EDIT_ALL: i64 = EDIT_DATE | EDIT_PIN | EDIT_LABEL;
/// A v1 put has NULL intent. When combining it with later edits, keep
/// the conservative fallback only for fields without an explicit bit.
pub(crate) const EDIT_LEGACY: i64 = 8;
/// The owner's clearance, retained even after local history expires.
pub(crate) const EDIT_CLEARED: i64 = 16;

/// A live private row retains its field edits, but has no expired upload
/// or retry in progress. Never interrupt a signed deletion.
pub(super) fn hold_private_edits(db: &Connection, id: &str) -> Result<()> {
    db.execute(
        "UPDATE pending SET expired_created=NULL,expired_grace=NULL,
            conflicts=0,failures=0,retry_at=0 WHERE id=? AND op='put'",
        [id],
    )?;
    Ok(())
}

/// Remember edits on a private remote copy so a pull merges only the
/// fields the owner changed here. The upload gate in next_pending
/// requires a non-private, syncable clip before it can send them.
fn remember_edit(db: &Connection, id: &str, edits: i64) -> Result<()> {
    if edits != 0
        && db
            .prepare("SELECT 1 FROM clips WHERE id=? AND (syncable OR remote)")?
            .exists([id])?
    {
        queue_put(db, id, edits)?;
    }
    Ok(())
}

/// Queue an upload of `id`, adding `edits` to those already waiting.
pub(crate) fn queue_put(db: &Connection, id: &str, edits: i64) -> Result<()> {
    // Edits of a declassified withdrawal travel with the fresh ID in
    // rebirth. Never replace the outstanding deletion of the original.
    if db
        .prepare("SELECT 1 FROM withdrawals WHERE id=?")?
        .exists([id])?
    {
        return Ok(());
    }
    // A forgotten account owns this intent, even if a different account
    // is currently syncing. Preserve any earlier deletion and its nonce.
    let nonce = uuid::Uuid::new_v4().to_string();
    if let Some(account) = db
        .query_row("SELECT account FROM detached WHERE id=?", [id], |r| {
            r.get::<_, String>(0)
        })
        .optional()?
    {
        db.execute(
            "INSERT INTO parked(account,id,op,nonce,edits) VALUES(?,?,'put',?,?)
             ON CONFLICT(account,id) DO UPDATE SET nonce=excluded.nonce,edits=coalesce(edits,?5)|excluded.edits
             WHERE parked.op='put'",
            params![account, id, nonce, edits, EDIT_LEGACY],
        )?;
        return Ok(());
    }
    db.execute(
        "INSERT INTO pending(id,op,nonce,edits) VALUES(?1,'put',?2,?3)
         ON CONFLICT(id) DO UPDATE SET nonce=?2,conflicts=0,failures=0,retry_at=0,
           edits=CASE WHEN op='delete' THEN ?3 ELSE coalesce(edits,?4)|?3 END,op='put'",
        params![id, nonce, edits, EDIT_LEGACY],
    )?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    impl Store {
        /// Capture with a forced verdict, whatever the detector decides.
        fn capture_as(&mut self, q: &Value, class: Class) -> Result<Value> {
            let bytes = Zeroizing::new(decode(s(q, "data"))?);
            self.store(
                Clip::parse(q, Origin::Native, &bytes)?,
                class,
                Origin::Native,
            )
        }
        fn count(&self, sql: &str) -> Result<i64> {
            Ok(self.db.query_row(sql, [], |r| r.get(0))?)
        }
    }

    #[test]
    fn text_modes_use_the_fallback_even_when_markup_storage_is_offline() -> Result<()> {
        for (kind, bytes) in [("html", "<b>hello</b>"), ("rtf", r"{\rtf1 hello}")] {
            let (root, mut db) = test_store();
            let clip = db.native(
                "capture",
                &json!({"kind":kind,"text":"**hello**","source":"editor","data":b64(bytes)}),
            )?;
            let id = req(&clip, "id")?;
            assert_eq!(db.get(id, "original")?["item"]["data"], b64(bytes));
            std::fs::rename(&db.blobs, root.path().join("offline"))?;
            assert_eq!(failure(db.get(id, "original")), "storage_unavailable");
            for (mode, expected) in [("plain", "**hello**"), ("strip", "hello")] {
                let item = &db.get(id, mode)?["item"];
                assert_eq!(item["id"], id);
                assert_eq!(item["kind"], "text");
                assert_eq!(item["text"], expected);
                assert!(item.get("data").is_none());
            }
        }
        Ok(())
    }

    fn failure(result: Result<Value>) -> &'static str {
        code_of(&result.expect_err("expected a failure"))
    }

    /// A PNG header of the given size, enough for validation.
    fn png(width: u32, height: u32) -> Vec<u8> {
        let mut data = b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR".to_vec();
        data.extend(width.to_be_bytes());
        data.extend(height.to_be_bytes());
        data.extend([8, 6, 0, 0, 0]);
        data
    }

    /// A baseline JPEG header: start of image, JFIF segment, frame header.
    fn jpeg(width: u16, height: u16) -> Vec<u8> {
        let mut data = b"\xff\xd8\xff\xe0\x00\x10JFIF\0\x01\x01\0\0\x01\0\x01\0\0".to_vec();
        data.extend(b"\xff\xc0\x00\x11\x08");
        data.extend(height.to_be_bytes());
        data.extend(width.to_be_bytes());
        data.extend(b"\x03\x01\x22\x00\x02\x11\x01\x03\x11\x01");
        data
    }

    #[test]
    fn secrets_go_to_the_vault_and_generated_passwords_stay_there() -> Result<()> {
        let (_t, mut db) = test_store();
        let keys = pair();
        db.public = Some(key(req(&keys, "publicKey")?)?);
        let q = json!({"kind":"text","source":"editor","text":TEST_SECRET,"importId":"source1"});
        let flagged = db.capture(&q, Origin::Native)?;
        assert_eq!(flagged["class"], "secret");
        assert_eq!(
            db.capture(&q, Origin::Native)?,
            json!({"class":"secret","duplicate":true})
        );
        assert_eq!(db.list(&json!({}))?["items"], json!([]));
        assert!(!db.db.prepare("SELECT 1 FROM pending")?.exists([])?);
        assert_eq!(db.vault_summary()?["count"], 1);
        let generated = db.native("generate", &json!({"length":32}))?;
        assert!(generated.get("text").is_none());
        let access = json!({"privateKey":keys["privateKey"],"id":generated["id"]});
        assert_eq!(
            db.vault("reveal", &access)?["item"]["text"]
                .as_str()
                .unwrap()
                .len(),
            32
        );
        assert_eq!(failure(db.vault("rescue", &access)), "refused");
        assert_eq!(failure(db.vault("vault", &pair())), "unauthorized");
        let missing = json!({"privateKey":keys["privateKey"],"id":"missing"});
        assert_eq!(failure(db.vault("reveal", &missing)), "not_found");
        let rescued = db.vault(
            "rescue",
            &json!({"privateKey":keys["privateKey"],"id":flagged["id"]}),
        )?;
        assert_eq!(rescued["class"], "ordinary");
        let item = db.full(req(&rescued, "id")?)?;
        assert_eq!(item["text"], TEST_SECRET);
        assert_eq!(item["private"], false);
        Ok(())
    }

    #[test]
    fn secrets_the_vault_cannot_keep_stay_private_with_their_metadata() -> Result<()> {
        let (_t, mut db) = test_store();
        let old = now() - 40 * DAY;
        let imported = db.capture(
            &json!({"kind":"text","source":"Pesty","text":TEST_SECRET,"importId":"old","created":old}),
            Origin::Native,
        )?;
        assert_eq!(imported["class"], "private");
        let item = db.full(req(&imported, "id")?)?;
        assert_eq!(
            (item["created"].as_i64(), item["private"].as_bool()),
            (Some(old), Some(true))
        );
        let labelled = db.capture(
            &json!({"kind":"text","source":"Pesty","text":TEST_SECRET,"importId":"kept","label":"Keys","pinned":true}),
            Origin::Native,
        )?;
        assert_eq!(labelled["class"], "private");
        let item = db.full(req(&labelled, "id")?)?;
        assert_eq!(
            (item["label"].as_str(), item["pinned"].as_bool()),
            (Some("Keys"), Some(true))
        );
        db.public = None;
        let fresh = db.capture(
            &json!({"kind":"text","source":"editor","text":format!("{TEST_SECRET}\nfresh")}),
            Origin::Native,
        )?;
        assert_eq!(fresh["class"], "private");
        assert_eq!(db.count("SELECT count(*) FROM vault")?, 0);
        assert_eq!(
            db.count("SELECT count(*) FROM clips WHERE private AND NOT visible AND NOT syncable AND NOT hoardable")?,
            3
        );
        assert!(!db.db.prepare("SELECT 1 FROM pending")?.exists([])?);
        Ok(())
    }

    #[test]
    fn old_imports_are_kept_for_a_full_retention_period() -> Result<()> {
        let (_t, mut db) = test_store();
        let old = now() - 40 * DAY;
        let import = |id: &str, text: &str| json!({"kind":"text","source":"Pesty","text":text,"importId":id,"created":old});
        let private = db.native("capture", &import("p1", TEST_SECRET))?;
        assert_eq!(private["class"], "private");
        let ordinary = db.native("capture", &import("o1", "imported note"))?;
        for sync in [false, true] {
            db.maintain(&json!({"syncEnabled":sync}))?;
        }
        for clip in [&private, &ordinary] {
            let item = db.native("get", &json!({"id":clip["id"]}))?;
            assert_eq!(item["item"]["created"], old);
        }
        assert_eq!(
            db.native("capture", &import("p1", TEST_SECRET))?,
            json!({"class":"private","duplicate":true})
        );
        // Retention runs from the import.
        db.db.execute("UPDATE clips SET grace=?", [now() - 1])?;
        db.maintain(&json!({"syncEnabled":false}))?;
        assert_eq!(db.count("SELECT count(*) FROM clips")?, 0);
        Ok(())
    }

    #[test]
    fn unpin_preserves_the_longer_import_grace() -> Result<()> {
        let (_dir, mut db) = test_store();
        let clip = db.native(
            "capture",
            &json!({"kind":"text","source":"editor","text":"old note",
            "created":now()-40*DAY,"importId":"note","pinned":true}),
        )?;
        let grace: i64 = db
            .db
            .query_row("SELECT grace FROM clips WHERE pinned", [], |row| row.get(0))?;
        assert!(grace > now() + DAY);
        db.native("edit", &json!({"id":clip["id"],"pinned":false,"label":""}))?;
        let after: i64 =
            db.db
                .query_row("SELECT grace FROM clips WHERE NOT pinned", [], |row| {
                    row.get(0)
                })?;
        assert_eq!(after, grace);
        Ok(())
    }

    #[test]
    fn encrypted_file_and_idempotent_import() -> Result<()> {
        let (t, mut db) = test_store();
        let q = json!({"kind":"text","text":"synthetic private history","source":"editor","importId":"source2"});
        let result = db.capture(&q, Origin::Native)?;
        db.delete(req(&result, "id")?, true)?;
        assert_eq!(
            db.capture(&q, Origin::Native)?,
            json!({"class":"ordinary","duplicate":true})
        );
        assert_eq!(db.count("SELECT count(*) FROM clips")?, 0);
        drop(db);
        let bytes = fs::read(t.path().join("db"))?;
        assert!(!bytes.starts_with(b"SQLite format"));
        let wrong = json!({"db":t.path().join("db"),"blobs":t.path().join("blobs"),"device":"test","key":b64([43;32])});
        assert_eq!(code_of(&Store::open(&wrong).err().unwrap()), "unauthorized");
        Ok(())
    }

    #[test]
    fn a_newer_history_is_refused_with_a_stable_code() -> Result<()> {
        let (t, db) = test_store();
        db.db.pragma_update(None, "user_version", 999)?;
        drop(db);
        let options = json!({"db":t.path().join("db"),"blobs":t.path().join("blobs"),"device":"test","key":b64([42;32])});
        assert_eq!(
            code_of(&Store::open(&options).err().unwrap()),
            "newer_schema"
        );
        Ok(())
    }

    #[test]
    fn captures_are_validated_like_remote_ones() -> Result<()> {
        let (_t, mut db) = test_store();
        let mut capture = |q: Value| db.capture(&q, Origin::Native);
        let text = |extra: Value| {
            let mut q = json!({"kind":"text","text":"note","source":"editor"});
            q.as_object_mut()
                .unwrap()
                .extend(extra.as_object().unwrap().clone());
            q
        };
        assert_eq!(failure(capture(text(json!({"kind":"bitmap"})))), "invalid");
        assert_eq!(failure(capture(text(json!({"text":""})))), "invalid");
        assert_eq!(failure(capture(text(json!({"source":""})))), "invalid");
        assert_eq!(
            failure(capture(text(json!({"label":"x".repeat(129)})))),
            "invalid"
        );
        assert_eq!(
            failure(capture(text(json!({"label":TEST_SECRET})))),
            "refused"
        );
        assert_eq!(failure(capture(text(json!({"created":-1})))), "invalid");
        assert_eq!(
            failure(capture(text(json!({"created":"yesterday"})))),
            "invalid"
        );
        assert_eq!(failure(capture(text(json!({"pinned":"yes"})))), "invalid");
        assert_eq!(
            failure(capture(text(json!({"text":"x".repeat(MAX_TEXT + 1)})))),
            "too_large"
        );
        assert_eq!(
            failure(capture(text(json!({"data":"not base64!"})))),
            "invalid"
        );
        assert_eq!(
            failure(capture(text(json!({"data":b64(b"bytes")})))),
            "invalid"
        );
        assert_eq!(
            failure(capture(
                json!({"kind":"jpeg","source":"camera","text":"photo"})
            )),
            "invalid"
        );
        let photo = capture(json!({"kind":"jpeg","source":"camera","data":b64(jpeg(800, 600))}))?;
        assert_eq!(photo["class"], "ordinary");
        // A future date is clamped, a native date is kept, a local one is not.
        let future = capture(text(json!({"text":"later","created":LAST_DATE})))?;
        let past = capture(text(json!({"text":"earlier","created":1000})))?;
        let local = db.capture(
            &text(json!({"text":"staged","created":1000})),
            Origin::Local,
        )?;
        assert!(db.full(req(&future, "id")?)?["created"].as_i64() <= Some(now()));
        assert_eq!(db.full(req(&past, "id")?)?["created"], 1000);
        assert!(db.full(req(&local, "id")?)?["created"].as_i64() > Some(1000));
        Ok(())
    }

    #[test]
    fn edits_and_reads_report_stable_codes() -> Result<()> {
        let (_t, mut db) = test_store();
        let id = db.capture(
            &json!({"kind":"text","text":"edit me","source":"editor"}),
            Origin::Native,
        )?["id"]
            .clone();
        let edit = |label: &str, pinned: Value| json!({"id":id,"label":label,"pinned":pinned});
        assert_eq!(failure(db.edit(&edit("x", json!(null)))), "invalid");
        assert_eq!(
            failure(db.edit(&edit(&"x".repeat(129), json!(true)))),
            "invalid"
        );
        assert_eq!(failure(db.edit(&edit(TEST_SECRET, json!(true)))), "refused");
        db.edit(&edit("Board", json!(true)))?;
        let missing = json!({"id":"missing","label":"","pinned":false});
        assert_eq!(failure(db.edit(&missing)), "not_found");
        assert_eq!(failure(db.get("missing", "")), "not_found");
        assert_eq!(failure(db.get(id.as_str().unwrap(), "bold")), "invalid");
        assert_eq!(
            db.get(id.as_str().unwrap(), "plain")?["item"]["label"],
            "Board"
        );
        assert_eq!(failure(db.native("teleport", &json!({}))), "invalid");
        Ok(())
    }

    #[test]
    fn repeated_copies_move_to_the_top_unless_kept() -> Result<()> {
        let (_t, mut db) = test_store();
        let hello = json!({"kind":"text","text":"hello","source":"editor"});
        let first = req(&db.capture(&hello, Origin::Native)?, "id")?.to_owned();
        db.capture(
            &json!({"kind":"text","text":"world","source":"editor"}),
            Origin::Native,
        )?;
        db.db.execute("UPDATE clips SET created=created-100", [])?;
        db.db.execute("DELETE FROM pending", [])?;
        let again = db.capture(&hello, Origin::Native)?;
        assert_eq!(
            again,
            json!({"id":first,"class":"ordinary","duplicate":true})
        );
        assert_eq!(db.list(&json!({}))?["items"][0]["id"], first);
        assert!(
            db.db
                .prepare("SELECT 1 FROM pending WHERE id=? AND op='put'")?
                .exists([&first])?
        );
        // An import keeps its own date and never moves a newer copy down.
        let older =
            json!({"kind":"text","text":"hello","source":"Pesty","importId":"p1","created":1000});
        assert_eq!(db.capture(&older, Origin::Native)?["id"], first);
        assert!(db.full(&first)?["created"].as_i64() > Some(1000));
        assert_eq!(
            db.capture(&older, Origin::Native)?,
            json!({"class":"ordinary","duplicate":true})
        );
        // A pinned or labelled clip stays where the user put it.
        db.edit(&json!({"id":first,"label":"","pinned":true}))?;
        db.db
            .execute("UPDATE clips SET created=1000 WHERE id=?", [&first])?;
        assert_eq!(db.capture(&hello, Origin::Native)?["id"], first);
        assert_eq!(db.full(&first)?["created"], 1000);
        // A labelled capture is a deliberate prefill, and a stage belongs to its agent.
        let prefill = json!({"kind":"text","text":"hello","source":"Pesty","label":"Greetings"});
        assert_ne!(db.capture(&prefill, Origin::Native)?["id"], first);
        assert_ne!(db.capture(&hello, Origin::Local)?["id"], first);
        assert_eq!(
            db.count("SELECT count(*) FROM clips WHERE text='hello'")?,
            3
        );
        Ok(())
    }

    #[test]
    fn storage_reports_the_committed_folders() -> Result<()> {
        let (t, mut db) = test_store();
        let blobs = fs::canonicalize(t.path().join("blobs"))?;
        assert_eq!(
            db.native("storage", &json!({}))?,
            json!({"blobs":blobs.to_str().unwrap()})
        );
        let archive = t.path().join("archive");
        db.paths(&json!({"blobs":blobs,"archive":archive}))?;
        let archive = fs::canonicalize(archive)?;
        assert_eq!(
            db.native("storage", &json!({}))?,
            json!({"blobs":blobs.to_str().unwrap(),"archive":archive.to_str().unwrap()})
        );
        // A later open with other folders keeps the committed ones.
        let reopened = json!({"db":t.path().join("db"),"blobs":t.path().join("elsewhere"),
            "device":"test","key":b64([42;32])});
        drop(db);
        let (mut db, _) = Store::open(&reopened)?;
        assert_eq!(
            db.native("storage", &json!({}))?["archive"],
            archive.to_str().unwrap()
        );
        Ok(())
    }

    #[test]
    fn storage_failed_duplicate_repair_reports_unavailable() -> Result<()> {
        let (dir, mut db) = test_store();
        let q = json!({"kind":"png","source":"app","data":b64(b"image")});
        let captured = db.native("capture", &q)?;
        let path = db.blobs.join(req(&captured, "id")?);
        fs::rename(&path, dir.path().join("away"))?;
        fs::create_dir(&path)?;
        assert_eq!(failure(db.native("capture", &q)), sync::STORAGE);
        Ok(())
    }

    #[test]
    fn a_repeat_repairs_a_missing_or_damaged_attachment() -> Result<()> {
        let (_t, mut db) = test_store();
        let bytes = b64(png(8, 8));
        let image = |extra: Value| {
            let mut q = json!({"kind":"png","source":"screen","data":bytes});
            q.as_object_mut()
                .unwrap()
                .extend(extra.as_object().unwrap().clone());
            q
        };
        let id = db.native("capture", &image(json!({})))?["id"].clone();
        let id = id.as_str().unwrap();
        let blob = db.blobs.join(id);
        let shown = |db: &mut Store| -> Result<Value> {
            Ok(db.native("get", &json!({"id":id}))?["item"]["data"].clone())
        };
        // Lost: an import of the same image restores it and is marked done.
        fs::remove_file(&blob)?;
        assert_eq!(
            failure(db.native("get", &json!({"id":id}))),
            "storage_unavailable"
        );
        let again = db.native(
            "capture",
            &image(json!({"importId":"p1","created":now() - 50})),
        )?;
        assert_eq!(again, json!({"id":id,"class":"ordinary","duplicate":true}));
        assert_eq!(shown(&mut db)?, bytes);
        assert_eq!(
            db.native("capture", &image(json!({"importId":"p1"})))?,
            json!({"class":"ordinary","duplicate":true})
        );
        // Damaged: rewritten whole, with nothing left behind.
        fs::write(&blob, b"damaged")?;
        assert_eq!(db.native("capture", &image(json!({})))?["id"], id);
        assert_eq!(shown(&mut db)?, bytes);
        assert_eq!(fs::read_dir(&db.blobs)?.count(), 1);
        assert_eq!(db.count("SELECT count(*) FROM garbage")?, 0);
        // An intact attachment is left alone.
        let sealed = fs::read(&blob)?;
        assert_eq!(db.native("capture", &image(json!({})))?["id"], id);
        assert_eq!(fs::read(&blob)?, sealed);
        // With the attachment folder unplugged nothing can be checked, and the
        // stored copy is trusted.
        let unplugged = db.blobs.with_file_name("unplugged");
        fs::rename(&db.blobs, &unplugged)?;
        assert_eq!(db.native("capture", &image(json!({})))?["id"], id);
        fs::rename(&unplugged, &db.blobs)?;
        assert_eq!(fs::read(&blob)?, sealed);
        Ok(())
    }

    #[test]
    fn identical_content_takes_the_stronger_verdict() -> Result<()> {
        let (_t, mut db) = test_store();
        let bytes = b64(png(8, 8));
        let image = |ocr: &str| json!({"kind":"png","source":"screen","data":bytes,"ocr":ocr});
        let id = db.native("capture", &image("harbour at dusk"))?["id"].clone();
        let id = id.as_str().unwrap();
        db.native("edit", &json!({"id":id,"label":"Trips","pinned":true}))?;
        // OCR now finds a secret in the same image: the ordinary clip becomes
        // private. No account was ever bound so cancelling the put suffices.
        // It never goes to the vault a second time.
        let again = db.native("capture", &image("password: Huginn2026!"))?;
        assert_eq!(again, json!({"id":id,"class":"private","duplicate":true}));
        assert_eq!(
            db.count("SELECT count(*) FROM clips WHERE private AND NOT visible AND NOT syncable AND NOT hoardable")?,
            1
        );
        assert_eq!(
            db.count("SELECT count(*) FROM pending WHERE op!='delete'")?,
            0
        );
        assert_eq!(
            db.count("SELECT count(*) FROM pending WHERE op='delete'")?,
            0
        );
        assert_eq!(db.count("SELECT count(*) FROM vault")?, 0);
        // An ordinary repeat never weakens it.
        assert_eq!(
            db.native("capture", &image("harbour at dusk"))?["class"],
            "private"
        );
        // Content the user declared not a secret keeps that verdict.
        let scan = |ocr: &str, unchecked: bool| {
            json!({"kind":"png","source":"screen",
            "data":b64(png(9, 9)),"ocr":ocr,"private":unchecked})
        };
        let scanned = db.native("capture", &scan("", true))?;
        assert_eq!(scanned["class"], "private");
        let scanned = scanned["id"].as_str().unwrap();
        db.native("declassify", &json!({"id":scanned}))?;
        assert_eq!(
            db.native("capture", &scan("password: Huginn2026!", false))?,
            json!({"id":scanned,"class":"ordinary","duplicate":true})
        );
        assert_eq!(
            db.count("SELECT count(*) FROM clips WHERE NOT private AND syncable")?,
            1
        );
        Ok(())
    }

    #[test]
    fn a_repeat_within_the_same_second_moves_to_the_top() -> Result<()> {
        let (_t, mut db) = test_store();
        let created = now() - 200;
        let note =
            |text: &str| json!({"kind":"text","source":"editor","text":text,"created":created});
        let a = db.native("capture", &note("A"))?["id"].clone();
        let b = db.native("capture", &note("B"))?["id"].clone();
        assert_eq!(db.native("capture", &note("A"))?["id"], a);
        let order: Vec<_> = db.native("list", &json!({}))?["items"]
            .as_array()
            .unwrap()
            .iter()
            .map(|item| item["id"].clone())
            .collect();
        assert_eq!(order, [a, b]);
        Ok(())
    }

    #[test]
    fn private_clips_stay_local_and_appear_only_where_masked() -> Result<()> {
        let (_t, mut db) = test_store();
        db.capture(
            &json!({"kind":"text","text":"ordinary words","source":"editor","label":"Board"}),
            Origin::Native,
        )?;
        let private = db.capture_as(
            &json!({"kind":"text","text":"hunter2 words","source":"editor","label":"Board","pinned":true}),
            Class::Private,
        )?;
        assert_eq!(private["class"], "private");
        let id = req(&private, "id")?.to_owned();
        let item = db.full(&id)?;
        assert_eq!(item["private"], true);
        assert!(
            !db.db
                .prepare("SELECT 1 FROM pending WHERE id=?")?
                .exists([&id])?
        );
        assert_eq!(
            db.count(
                "SELECT count(*) FROM clips WHERE private AND (visible OR syncable OR hoardable)"
            )?,
            0
        );
        let ids = |db: &Store, q: Value| -> Result<Vec<Value>> {
            Ok(db.list(&q)?["items"]
                .as_array()
                .unwrap()
                .iter()
                .map(|i| i["id"].clone())
                .collect())
        };
        assert!(ids(&db, json!({}))?.contains(&json!(id)));
        assert!(ids(&db, json!({"board":"all"}))?.contains(&json!(id)));
        assert_eq!(ids(&db, json!({"board":"private"}))?, vec![json!(id)]);
        for hidden in [
            json!({"query":"words"}),
            json!({"query":"hu"}),
            json!({"board":"pinned"}),
            json!({"label":"Board"}),
        ] {
            assert!(!ids(&db, hidden.clone())?.contains(&json!(id)), "{hidden}");
        }
        // Not a secret: the clip becomes ordinary history and syncs.
        db.declassify(&id)?;
        db.declassify(&id)?;
        assert_eq!(db.full(&id)?["private"], false);
        assert!(
            db.db
                .prepare("SELECT 1 FROM pending WHERE id=? AND op='put'")?
                .exists([&id])?
        );
        assert!(ids(&db, json!({"label":"Board"}))?.contains(&json!(id)));
        assert_eq!(failure(db.declassify("missing")), "not_found");
        Ok(())
    }

    #[test]
    fn unchecked_images_are_at_least_private() -> Result<()> {
        let (_t, mut db) = test_store();
        let image = |private: Value| json!({"kind":"png","source":"screen","data":b64(png(8, 8)),"private":private});
        assert_eq!(
            db.capture(&image(json!(true)), Origin::Native)?["class"],
            "private"
        );
        let checked = json!({"kind":"png","source":"screen","data":b64(png(8, 9)),"private":false});
        assert_eq!(db.capture(&checked, Origin::Native)?["class"], "ordinary");
        // A later checked copy of the same image never weakens the verdict.
        assert_eq!(
            db.capture(&image(json!(false)), Origin::Native)?["class"],
            "private"
        );
        assert_eq!(
            failure(db.capture(&image(json!("yes")), Origin::Native)),
            "invalid"
        );
        // Only the capturing shell can ask: the flag is ignored for other origins.
        let staged = json!({"kind":"text","text":"staged words","source":"agent","private":true});
        assert_eq!(db.capture(&staged, Origin::Local)?["class"], "ordinary");
        // Text that is a secret still goes further.
        let secret =
            json!({"kind":"text","text":"AKIAIOSFODNN7EXAMPLE","source":"editor","private":true});
        assert_eq!(db.capture(&secret, Origin::Native)?["class"], "secret");
        Ok(())
    }

    #[test]
    fn private_clips_move_to_the_vault_on_request() -> Result<()> {
        let (_t, mut db) = test_store();
        let keys = pair();
        db.public = Some(key(req(&keys, "publicKey")?)?);
        let ordinary = db.capture(
            &json!({"kind":"text","text":"plain","source":"editor"}),
            Origin::Native,
        )?;
        assert_eq!(failure(db.vault_move(req(&ordinary, "id")?)), "invalid");
        let private = db.capture_as(
            &json!({"kind":"png","text":"card photo","source":"camera","data":b64(b"card bytes"),"thumb":b64(png(8, 8))}),
            Class::Private,
        )?;
        let id = req(&private, "id")?;
        let blob = db.blobs.join(id);
        assert!(blob.exists());
        let moved = db.vault_move(id)?;
        assert_eq!(failure(db.full(id)), "not_found");
        assert!(!blob.exists());
        assert_eq!(db.count("SELECT count(*) FROM thumbs")?, 0);
        let summary = db.vault_summary()?;
        assert_eq!(summary["count"], 1);
        assert!(summary["newest"].as_i64() >= Some(now() - 5));
        let entry = db.vault(
            "reveal",
            &json!({"privateKey":keys["privateKey"],"id":moved["id"]}),
        )?;
        assert_eq!(entry["item"]["data"], b64(b"card bytes"));
        assert_eq!(entry["item"]["text"], "card photo");
        assert_eq!(failure(db.vault_move("missing")), "not_found");
        db.public = None;
        assert_eq!(failure(db.vault_move("missing")), "vault_unavailable");
        assert_eq!(
            failure(db.native("generate", &json!({}))),
            "vault_unavailable"
        );
        Ok(())
    }

    #[test]
    fn a_synced_clip_moved_to_the_vault_is_withdrawn_everywhere() -> Result<()> {
        let (root, mut db) = test_store();
        db.paths(&json!({"blobs":db.blobs,"archive":root.path().join("archive")}))?;
        let keys = pair();
        db.public = Some(key(req(&keys, "publicKey")?)?);
        let note = json!({"kind":"text","text":"bank note","source":"editor"});
        let id = req(&db.native("capture", &note)?, "id")?.to_owned();
        // It reached the relay and this device's archive before it was
        // found to be private.
        db.archive_one(&id)?;
        db.db.execute("DELETE FROM pending", [])?;
        db.db
            .execute("INSERT INTO versions(id,nonce) VALUES(?,'relay')", [&id])?;
        db.db.execute(
            "UPDATE clips SET private=1,visible=0,syncable=0,hoardable=0 WHERE id=?",
            [&id],
        )?;
        let moved = db.native("vaultMove", &json!({"id":id}))?;
        assert_eq!(moved["problems"], json!([]));
        assert_eq!(failure(db.native("get", &json!({"id":id}))), "not_found");
        assert_eq!(db.count("SELECT count(*) FROM archives")?, 0);
        // A signed deletion removes it from the relay and every peer.
        let (op, withdrawn): (String, bool) = db.db.query_row(
            "SELECT op,EXISTS(SELECT 1 FROM withdrawals w WHERE w.id=p.id) FROM pending p WHERE id=?",
            [&id],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        assert_eq!((op.as_str(), withdrawn), ("delete", true));
        let access = json!({"privateKey":keys["privateKey"],"id":moved["id"]});
        assert_eq!(db.native("reveal", &access)?["item"]["text"], "bank note");
        Ok(())
    }

    #[test]
    fn a_failed_vault_move_changes_nothing_and_cleanup_is_reported() -> Result<()> {
        let (_t, mut db) = test_store();
        let keys = pair();
        db.public = Some(key(req(&keys, "publicKey")?)?);
        let private = db.capture_as(
            &json!({"kind":"png","text":"card","source":"camera","data":b64(png(8, 8))}),
            Class::Private,
        )?;
        let id = req(&private, "id")?.to_owned();
        db.db.execute_batch(
            "CREATE TEMP TRIGGER broken BEFORE DELETE ON clips BEGIN SELECT RAISE(FAIL,'test failure'); END;",
        )?;
        for _ in 0..2 {
            assert!(db.native("vaultMove", &json!({"id":id})).is_err());
        }
        assert_eq!(db.count("SELECT count(*) FROM vault")?, 0);
        assert_eq!(db.count("SELECT count(*) FROM clips WHERE private")?, 1);
        db.db.execute_batch("DROP TRIGGER broken")?;
        // An attachment that cannot be removed yet is reported.
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&db.blobs, fs::Permissions::from_mode(0o500))?;
            let moved = db.native("vaultMove", &json!({"id":id}));
            fs::set_permissions(&db.blobs, fs::Permissions::from_mode(0o700))?;
            assert_eq!(moved?["problems"][0]["code"], "storage_unavailable");
            assert_eq!(db.count("SELECT count(*) FROM vault")?, 1);
            assert_eq!(db.count("SELECT count(*) FROM clips")?, 0);
        }
        Ok(())
    }

    #[test]
    fn a_vault_reset_needs_the_new_private_key_and_binds_it() -> Result<()> {
        let t = tempfile::tempdir()?;
        let old = pair();
        let mut options = json!({"db":t.path().join("db"),"blobs":t.path().join("blobs"),"device":"test",
            "key":b64([42;32]),"publicKey":old["publicKey"]});
        let (mut db, _) = Store::open(&options)?;
        db.native("generate", &json!({}))?;
        drop(db);
        let new = pair();
        options["publicKey"] = new["publicKey"].clone();
        let (mut db, opened) = Store::open(&options)?;
        assert_eq!(opened["vault"], "unavailable");
        // The former request named a public key only; any key, even an
        // unusable one, destroyed the entries.
        let unusable = json!({"publicKey":b64([0u8; 32])});
        assert_eq!(failure(db.native("vaultReset", &unusable)), "invalid");
        // Without a current challenge nothing happens.
        let reset = |db: &mut Store, id: &Value, private: &Value| {
            db.native("vaultReset", &json!({"id":id,"privateKey":private}))
        };
        assert_eq!(
            failure(reset(&mut db, &json!("none"), &new["privateKey"])),
            "invalid"
        );
        let challenge = db.native("vaultResetChallenge", &json!({}))?;
        assert!(challenge.get("encapsulation").is_none());
        assert_eq!(
            failure(reset(&mut db, &json!("other"), &new["privateKey"])),
            "invalid"
        );
        // A challenge is used up by any attempt.
        assert_eq!(
            failure(reset(&mut db, &challenge["id"], &new["privateKey"])),
            "invalid"
        );
        assert_eq!(db.vault_summary()?["count"], 1);
        let invalid_kem = json!({"vaultMLKEM768":b64([0u8; 32])});
        assert_eq!(
            failure(db.native("vaultResetChallenge", &invalid_kem)),
            "invalid"
        );
        let challenge = db.native("vaultResetChallenge", &json!({}))?;
        db.reset.as_mut().unwrap().expire();
        assert_eq!(
            failure(reset(&mut db, &challenge["id"], &new["privateKey"])),
            "invalid"
        );
        assert_eq!(db.vault_summary()?["count"], 1);
        let challenge = db.native("vaultResetChallenge", &json!({}))?;
        reset(&mut db, &challenge["id"], &new["privateKey"])?;
        assert_eq!(db.vault_summary()?, json!({"count":0}));
        assert_eq!(db.count("SELECT count(*) FROM epochs")?, 0);
        let generated = db.native("generate", &json!({}))?;
        let access = json!({"privateKey":new["privateKey"],"id":generated["id"]});
        db.native("reveal", &access)?;
        drop(db);
        let (_, opened) = Store::open(&options)?;
        assert_eq!(opened, json!({"vault":"ready"}));
        options["publicKey"] = old["publicKey"].clone();
        let (_, opened) = Store::open(&options)?;
        assert_eq!(opened["vault"], "unavailable");
        Ok(())
    }

    #[test]
    fn contract_vault_disable_preserves_binding_and_stops_deposits_until_reset() -> Result<()> {
        let (_dir, mut db) = test_store();
        let entry = db.native("generate", &json!({}))?;
        let challenge = db.native("vaultResetChallenge", &json!({}))?;
        db.native("vaultDisable", &json!({}))?;
        db.native("vaultDisable", &json!({}))?;
        assert_eq!(
            failure(db.native("vaultChallenge", &entry)),
            "vault_unavailable"
        );
        assert_eq!(
            failure(db.native("generate", &json!({}))),
            "vault_unavailable"
        );
        let keys = pair();
        assert_eq!(failure(db.native("vault", &keys)), "vault_unavailable");
        let captured = db.native(
            "capture",
            &json!({"kind":"text","text":TEST_SECRET,"source":"app"}),
        )?;
        assert_eq!(captured["class"], "private");
        assert_eq!(db.vault_summary()?["count"], 1);
        assert_eq!(db.count("SELECT count(*) FROM pending")?, 0);
        let reset = |id: &Value| json!({"id":id,"privateKey":keys["privateKey"]});
        assert_eq!(
            failure(db.native("vaultReset", &reset(&challenge["id"]))),
            "invalid"
        );
        let new = db.native("vaultResetChallenge", &json!({}))?;
        db.native("vaultReset", &reset(&new["id"]))?;
        db.native("generate", &json!({}))?;
        Ok(())
    }

    #[test]
    fn contract_retention_precondition_rejects_stale_values_without_dirtying_policy() -> Result<()>
    {
        let (_dir, mut db) = test_store();
        let stale = json!({"days":10,"expectedDays":30});
        db.set_days(7, false)?;
        let error = db.native("retention", &stale).unwrap_err();
        assert_eq!(code_of(&error), "stale");
        assert_eq!(db.days()?, 7);
        assert_eq!(
            db.count("SELECT count(*) FROM settings WHERE k='policyDirty'")?,
            0
        );
        for bad in [
            json!({"expectedDays":7}),
            json!({"days":0,"expectedDays":"7"}),
            json!({"days":null}),
        ] {
            assert_eq!(failure(db.native("retention", &bad)), "invalid");
        }
        assert_eq!(
            db.native("retention", &json!({"days":0,"expectedDays":7}))?,
            json!({"days":0})
        );
        Ok(())
    }

    #[test]
    fn contract_thumbnail_and_privacy_follow_demotion_at_the_same_id() -> Result<()> {
        let (_dir, mut db) = test_store();
        let mut q =
            json!({"kind":"png","source":"app","data":b64(b"image"),"thumb":b64(png(12,13))});
        let id = db.native("capture", &q)?["id"].clone();
        for private in [false, true] {
            if private {
                q["private"] = json!(true);
                assert_eq!(db.native("capture", &q)?["id"], id);
            }
            assert_eq!(
                db.native("thumbnail", &json!({"id":id}))?,
                json!({"data":q["thumb"],"private":private})
            );
            assert_eq!(
                db.native("privacy", &json!({"id":id}))?,
                json!({"private":private})
            );
        }
        db.native("delete", &json!({"id":id}))?;
        assert_eq!(
            failure(db.native("privacy", &json!({"id":id}))),
            "not_found"
        );
        Ok(())
    }

    #[test]
    fn thumbnails_are_checked_stored_and_removed_with_their_clip() -> Result<()> {
        let (_t, mut db) = test_store();
        let image = |thumb: Vec<u8>| json!({"kind":"png","source":"screen","data":b64(b"image"),"thumb":b64(thumb)});
        let id = req(&db.capture(&image(png(512, 300)), Origin::Native)?, "id")?.to_owned();
        assert_eq!(db.list(&json!({}))?["items"][0]["thumb"], true);
        assert_eq!(db.thumbnail(&id)?["data"], b64(png(512, 300)));
        db.set_thumbnail(&id, &b64(jpeg(320, 200)))?;
        assert_eq!(db.thumbnail(&id)?["data"], b64(jpeg(320, 200)));
        for (bad, code) in [
            (png(513, 10), "invalid"),
            (jpeg(10, 600), "invalid"),
            (png(0, 10), "invalid"),
            (b"GIF89a".to_vec(), "invalid"),
            ([png(10, 10), vec![0; MAX_THUMB]].concat(), "too_large"),
        ] {
            assert_eq!(failure(db.set_thumbnail(&id, &b64(&bad))), code);
            assert_eq!(failure(db.capture(&image(bad), Origin::Native)), code);
        }
        assert_eq!(
            failure(db.set_thumbnail("missing", &b64(png(8, 8)))),
            "not_found"
        );
        assert_eq!(failure(db.thumbnail("missing")), "not_found");
        // Only native captures carry a thumbnail.
        let local = db.capture(&image(png(8, 8)), Origin::Local)?;
        assert_eq!(failure(db.thumbnail(req(&local, "id")?)), "not_found");
        db.delete(&id, true)?;
        assert_eq!(db.count("SELECT count(*) FROM thumbs")?, 0);
        Ok(())
    }

    #[test]
    fn keyset_paging_visits_every_clip_once() -> Result<()> {
        let (_t, mut db) = test_store();
        for (index, created) in [300, 100, 200, 100, 300, 100, 50].into_iter().enumerate() {
            db.capture(
                &json!({"kind":"text","text":format!("clip {index}"),"source":"editor","created":created}),
                Origin::Native,
            )?;
        }
        let expected = db
            .db
            .prepare("SELECT id FROM clips ORDER BY created DESC,ord DESC")?
            .query_map([], |r| r.get::<_, String>(0))?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        let mut seen = Vec::new();
        let mut q = json!({"limit":2});
        loop {
            let page = db.list(&q)?["items"].as_array().unwrap().clone();
            let Some(last) = page.last() else { break };
            q["before"] = json!({"created":last["created"],"id":last["id"]});
            seen.extend(page.iter().map(|item| s(item, "id").to_owned()));
        }
        assert_eq!(seen, expected);
        // A deleted anchor pages from its second; the shell drops repeats by ID.
        let after = db.list(&json!({"before":{"created":100,"id":"deleted"}}))?;
        let dates: Vec<_> = after["items"]
            .as_array()
            .unwrap()
            .iter()
            .map(|i| i["created"].clone())
            .collect();
        assert_eq!(dates, [json!(100), json!(100), json!(100), json!(50)]);
        assert_eq!(failure(db.list(&json!({"before":{"id":"x"}}))), "invalid");
        Ok(())
    }

    #[test]
    fn a_restore_never_widens_agent_visibility_or_fills_the_vault() -> Result<()> {
        let (root, mut db) = test_store();
        db.paths(&json!({"blobs":db.blobs,"archive":root.path().join("archive")}))?;
        let imported = db.capture(
            &json!({"kind":"text","text":"imported note","source":"Pesty","importId":"imp"}),
            Origin::Native,
        )?;
        let typed = db.capture(
            &json!({"kind":"text","text":"typed note","source":"editor"}),
            Origin::Native,
        )?;
        // Archived as ordinary text that the detector flags today.
        let flagged = db.capture_as(
            &json!({"kind":"text","text":TEST_SECRET,"source":"editor"}),
            Class::Ordinary,
        )?;
        let mut restored = Vec::new();
        for clip in [&imported, &typed, &flagged] {
            let id = req(clip, "id")?;
            db.archive_one(id)?;
            db.delete(id, false)?;
            restored.push(db.archive_restore(id, archive::Reader::Owner)?);
        }
        let history = db.agent(&agent::request(json!({"op":"history","agent":"dev"})))?;
        let shown: Vec<_> = history["items"]
            .as_array()
            .unwrap()
            .iter()
            .map(|item| item["id"].clone())
            .collect();
        assert_eq!(shown, [restored[1]["id"].clone()]);
        assert_eq!(restored[2]["class"], "private");
        assert_eq!(db.full(req(&restored[2], "id")?)?["private"], true);
        assert_eq!(db.vault_summary()?["count"], 0);
        // Archives written before visibility was recorded restore as not visible.
        let old = db.capture(
            &json!({"kind":"text","text":"old archive","source":"editor"}),
            Origin::Restore,
        )?;
        assert_eq!(db.full(req(&old, "id")?)?["visible"], false);
        Ok(())
    }

    #[test]
    fn boards_and_labels_filter_separately_and_no_label_is_reserved() -> Result<()> {
        let (_t, mut db) = test_store();
        let capture = |db: &mut Store, extra: Value| -> Result<String> {
            let mut q = json!({"kind":"text","text":"note","source":"Pesty","importId":uuid::Uuid::new_v4().to_string()});
            q.as_object_mut()
                .unwrap()
                .extend(extra.as_object().unwrap().clone());
            Ok(req(&db.native("capture", &q)?, "id")?.to_owned())
        };
        // An imported board may carry a built-in board's name.
        let named_pinned = capture(&mut db, json!({"label":"Pinned","pinned":true}))?;
        let plain_pinned = capture(&mut db, json!({"pinned":true}))?;
        let lower = capture(&mut db, json!({"label":"pinned"}))?;
        let ids = |db: &mut Store, q: Value| -> Result<Vec<String>> {
            Ok(db.native("list", &q)?["items"]
                .as_array()
                .unwrap()
                .iter()
                .map(|i| s(i, "id").to_owned())
                .collect())
        };
        assert_eq!(
            ids(&mut db, json!({"board":"pinned"}))?,
            [plain_pinned.clone(), named_pinned.clone()]
        );
        assert_eq!(
            ids(&mut db, json!({"label":"Pinned"}))?,
            std::slice::from_ref(&named_pinned)
        );
        assert_eq!(
            ids(&mut db, json!({"label":"pinned"}))?,
            std::slice::from_ref(&lower)
        );
        assert_eq!(
            ids(&mut db, json!({"board":"pinned","label":"Pinned"}))?,
            std::slice::from_ref(&named_pinned)
        );
        assert_eq!(
            ids(&mut db, json!({"board":"pinned","label":"pinned"}))?,
            Vec::<String>::new()
        );
        assert_eq!(
            failure(db.native("list", &json!({"board":"Pinned"}))),
            "invalid"
        );
        db.native(
            "edit",
            &json!({"id":plain_pinned,"label":"Vault","pinned":true}),
        )?;
        assert_eq!(ids(&mut db, json!({"label":"Vault"}))?, [plain_pinned]);
        let mut labels = db.native("boards", &json!({}))?["labels"].clone();
        labels
            .as_array_mut()
            .unwrap()
            .sort_by_key(|l| l.to_string());
        assert_eq!(labels, json!(["Pinned", "Vault", "pinned"]));
        Ok(())
    }

    #[test]
    fn a_search_never_matches_private_clips_on_any_board() -> Result<()> {
        let (_t, mut db) = test_store();
        let private = db.capture_as(
            &json!({"kind":"png","text":"zqvault phrase","ocr":"blue kqw lettering","source":"editor",
                "data":b64(png(8, 8)),"label":"Keys"}),
            Class::Private,
        )?;
        let id = json!(req(&private, "id")?);
        let ids = |db: &mut Store, q: Value| -> Result<Vec<Value>> {
            Ok(db.native("list", &q)?["items"]
                .as_array()
                .unwrap()
                .iter()
                .map(|i| i["id"].clone())
                .collect())
        };
        for board in ["all", "private"] {
            for query in ["z", "zqvault", "phrase", "kqw", "lettering"] {
                let q = json!({"board":board,"query":query});
                assert_eq!(ids(&mut db, q.clone())?, Vec::<Value>::new(), "{q}");
            }
        }
        // Without a query the private board and the full history list it masked.
        assert_eq!(
            ids(&mut db, json!({"board":"private"}))?,
            std::slice::from_ref(&id)
        );
        assert_eq!(ids(&mut db, json!({}))?, std::slice::from_ref(&id));
        assert_eq!(
            ids(&mut db, json!({"board":"private","label":"Keys"}))?,
            [id]
        );
        assert_eq!(ids(&mut db, json!({"label":"Keys"}))?, Vec::<Value>::new());
        Ok(())
    }

    #[test]
    fn deleted_text_leaves_no_trace_in_the_search_index() -> Result<()> {
        let (_t, mut db) = test_store();
        // The trigram index stores three-character terms.
        let trace = "SELECT count(*) FROM search_data WHERE instr(block, CAST('zqx' AS BLOB))>0";
        let id = db.capture(
            &json!({"kind":"text","text":"zqxjkvbw unique","source":"editor"}),
            Origin::Native,
        )?["id"]
            .clone();
        assert!(db.count(trace)? > 0);
        db.delete(id.as_str().unwrap(), true)?;
        assert_eq!(db.count(trace)?, 0);
        Ok(())
    }
}
