//! History sync. Network waits never hold the history mutex: each step takes
//! the store briefly. Pending nonces protect edits made while a page or an
//! attachment is in flight. One change that cannot be applied is set aside
//! and never blocks the rest of the stream.
use super::*;
use archive::Preserved;
use rusqlite::OptionalExtension;
use serde::{Deserialize, Serialize};
use std::path::Path;
use std::time::{Duration, Instant};
use transport::{
    Change, Client, Gap, Http, Page, Payload, Policy, Push, Retention, Throttled, Ureq,
};
use uuid::Uuid;
use zeroize::Zeroizing;

/// The encrypted retention policy of protocol v1. The relay holds the policy
/// now; a leftover record is ignored.
const POLICY: &str = "00000000-0000-4000-8000-000000000001";
/// Uploads attempted per step.
const UPLOADS: usize = 6;
/// How long one sync call keeps taking steps while more work waits. The
/// transport paces requests below the relay's rate limit.
const BUDGET: Duration = Duration::from_secs(5);
/// Operations this account can publish. Temporary gates (snapshot,
/// storage, backoff) delay attempts but still need problem reporting.
/// A private copy's edits wait for clearance and are not upload failures.
const SYNC_OPERATIONS: &str =
    "FROM pending p LEFT JOIN clips c USING(id) LEFT JOIN versions v USING(id)
    WHERE NOT EXISTS(SELECT 1 FROM detached d WHERE d.id=p.id)
      AND (p.op='delete' OR (c.syncable AND NOT c.private)
           OR (c.id IS NULL AND p.expired_created IS NOT NULL AND v.nonce IS NOT NULL))";
/// Receipts verified and sent per call (one request).
const RECEIPTS: usize = 16;
/// Set-aside changes fetched again per call.
const RETRIES: usize = 4;
/// Local copies of synced clips wait this long past retention for a relay
/// tombstone: the relay's grace period plus a day of expiry rounding and a
/// day of clock tolerance.
pub(crate) const RELAY_HOLD: i64 = 16 * DAY;
/// Clock difference to the relay that is reported as a problem.
const SKEW: i64 = 3600;
/// Reason for changes waiting for blob storage. They retry when it returns.
pub(crate) const STORAGE: &str = "storage_unavailable";
/// Reason for a current version to apply again after this device learned
/// that its own operation, merged into it, had already been committed.
const SUPERSEDED: &str = "superseded";
const TRANSFER: &str = "transfer_failed";
/// Reason for a replacement that arrived in a gap. It applies once the gap
/// is filled, after the expiries the stream has before it.
const AWAITING_ORIGINAL: &str = "awaiting_original";
static SYNC: Mutex<()> = Mutex::new(());

/// Device credentials. Shells keep this compact JSON string in the OS key store.
#[derive(Deserialize, Serialize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Config {
    url: String,
    root: String,
    token: String,
    #[serde(rename = "deviceId")]
    device: String,
}

/// A one-time pairing code: the account key plus a ticket the relay expires.
#[derive(Deserialize, Serialize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Code {
    url: String,
    root: String,
    ticket: String,
}

fn invalid_config() -> anyhow::Error {
    coded("invalid", "Invalid sync configuration.")
}

fn invalid_pairing() -> anyhow::Error {
    coded(
        "invalid_pairing",
        "This pairing code is wrong, expired or already used.",
    )
}

impl Config {
    fn parse(text: &str) -> Result<Self> {
        serde_json::from_str(text).map_err(|_| invalid_config())
    }
    fn export(&self) -> Result<Value> {
        Ok(json!({"config":serde_json::to_string(self)?,"deviceId":self.device}))
    }
}

fn root_key(encoded: &str) -> Result<Zeroizing<[u8; 32]>> {
    Ok(Zeroizing::new(key(encoded).map_err(|_| invalid_config())?))
}

fn secret_digest(token: &str) -> String {
    use sha2::Digest;
    b64(sha2::Sha256::digest(token.as_bytes()))
}

fn aad(id: &str, nonce: &str, retention: Retention) -> String {
    match retention {
        Retention::V1 { expires } => format!("draupnir/v1/{id}/{nonce}/{expires}"),
        Retention::V2 {
            keep,
            anchor,
            grace,
        } => format!(
            "draupnir/v2/{id}/{nonce}/{}/{anchor}/{grace}",
            u8::from(keep)
        ),
    }
}
fn policy_mac(root: &[u8; 32], days: i64, at: i64, nonce: &str) -> String {
    b64(blake3::keyed_hash(
        root,
        format!("draupnir/policy/v1/{days}/{at}/{nonce}").as_bytes(),
    )
    .as_bytes())
}
impl Policy {
    fn authentic(&self, root: &[u8; 32]) -> bool {
        (0..=36500).contains(&self.days)
            && (0..=9_007_199_254_740_991).contains(&self.at)
            && self.mac == policy_mac(root, self.days, self.at, &self.nonce)
    }

    fn order(&self) -> (i64, &str) {
        (self.at, &self.nonce)
    }
}

/// Lets a joining device check its account key against the relay.
fn key_check(root: &[u8; 32]) -> String {
    b64(blake3::keyed_hash(root, b"draupnir/keycheck/v1").as_bytes())
}
fn deletion_proof(root: &[u8; 32], id: &str, nonce: &str) -> String {
    b64(blake3::keyed_hash(root, format!("draupnir/delete/v1/{id}/{nonce}").as_bytes()).as_bytes())
}
/// Proves knowledge of the account key to the relay without revealing it.
fn ticket_check(root: &[u8; 32], ticket: &str) -> String {
    b64(blake3::keyed_hash(root, format!("draupnir/pair/v1/{ticket}").as_bytes()).as_bytes())
}
fn account_id(root: &[u8; 32]) -> String {
    blake3::keyed_hash(root, b"draupnir/account/v1")
        .to_hex()
        .to_string()
}
/// Earlier versions bound the history to the relay URL.
fn legacy_account_id(root: &[u8; 32], url: &str) -> String {
    blake3::keyed_hash(root, url.as_bytes())
        .to_hex()
        .to_string()
}
// Two offline devices pinning the same expired capture must converge on one
// replacement. The account key keeps its relationship to the old ID private.
fn replacement_id(root: &[u8; 32], id: &str) -> String {
    let digest = blake3::keyed_hash(root, format!("draupnir/repin/v1/{id}").as_bytes());
    let mut bytes = [0; 16];
    bytes.copy_from_slice(&digest.as_bytes()[..16]);
    uuid::Builder::from_custom_bytes(bytes)
        .into_uuid()
        .to_string()
}
/// Read the relay's stream from the start again, leaving any gap.
fn restart_stream(db: &rusqlite::Connection) -> Result<()> {
    db.execute("UPDATE settings SET v='0' WHERE k='cursor'", [])?;
    db.execute("DELETE FROM settings WHERE k='gap'", [])?;
    Ok(())
}
/// The relay sees dates rounded up to a day, not the capture second.
fn round_up_to_day(time: i64) -> i64 {
    (time + DAY - 1).div_euclid(DAY) * DAY
}
/// What the relay needs to expire this clip under the account policy.
fn retention_of(data: &Value) -> Retention {
    let label = data["label"].as_str().unwrap_or_default();
    Retention::V2 {
        keep: data["pinned"].as_bool().unwrap_or(false) || !label.is_empty(),
        anchor: round_up_to_day(data["created"].as_i64().unwrap_or(0)),
        grace: round_up_to_day(data["grace"].as_i64().unwrap_or(0)),
    }
}

// Device names are encrypted for the account. The relay stores ciphertext.
fn label_key(root: &[u8; 32]) -> Zeroizing<[u8; 32]> {
    Zeroizing::new(blake3::derive_key("draupnir device label v1", root))
}
fn seal_label(root: &[u8; 32], device: &str, name: &str) -> Result<String> {
    let mut end = 0;
    for (index, c) in name.char_indices().take(64) {
        if index + c.len_utf8() > 128 {
            break;
        }
        end = index + c.len_utf8();
    }
    Ok(b64(encrypt(
        &label_key(root),
        &name.as_bytes()[..end],
        &format!("draupnir/label/v1/{device}"),
    )?))
}
/// A missing or unreadable label is shown as an unnamed device.
fn open_label(root: &[u8; 32], device: &str, label: &str) -> Option<String> {
    let bytes = decode(label).ok()?;
    let plain = decrypt(
        &label_key(root),
        &bytes,
        &format!("draupnir/label/v1/{device}"),
    )
    .ok()?;
    String::from_utf8(plain).ok()
}

/// Why a change was set aside instead of applied.
#[derive(Debug)]
struct SetAside(&'static str);
impl std::fmt::Display for SetAside {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "sync change set aside: {}", self.0)
    }
}
impl std::error::Error for SetAside {}

fn set_aside(reason: &'static str) -> anyhow::Error {
    anyhow::Error::new(SetAside(reason))
}

/// A database failure stops sync. Missing files wait for storage. Anything
/// else is a property of the record and is quarantined.
fn reason(error: &anyhow::Error) -> Option<&'static str> {
    if let Some(SetAside(reason)) = error.downcast_ref() {
        return Some(reason);
    }
    if error.chain().any(|e| e.is::<rusqlite::Error>()) {
        return None;
    }
    let storage = error.chain().any(|e| {
        e.is::<std::io::Error>() || e.downcast_ref::<Coded>().is_some_and(|c| c.code == STORAGE)
    });
    Some(if storage { STORAGE } else { "invalid" })
}

/// Fields of a clip that describe this device's copy. They never leave it.
const LOCAL_FIELDS: [&str; 4] = ["visible", "private", "thumb", "remote"];

/// Wire-format checks for a clip from a peer. The content limits every stored
/// clip obeys, [`store::validate`], apply when a new clip is stored, and the
/// label rule is the same [`store::validate_label`], so a local capture can
/// never produce something a peer refuses.
fn validate_clip(data: &Value, id: &str, retention: Retention) -> Result<()> {
    let kind = s(data, "kind");
    if !store::KINDS.contains(&kind) {
        return Err(set_aside("unsupported"));
    }
    let label = data["label"].as_str();
    let pinned = data["pinned"].as_bool();
    // A file clip names paths on its own device and never syncs.
    let valid = kind != "file"
        && s(data, "id") == id
        && data.get("importId").is_none()
        && data
            .get("detector")
            .is_none_or(|v| v.as_i64().is_some_and(|n| n >= 0))
        && data.get("declassified").is_none_or(Value::is_boolean)
        && data.get("data").is_none_or(Value::is_string)
        && ["text", "ocr", "purpose", "agent", "source"]
            .iter()
            .all(|key| data[key].is_string())
        && !s(data, "device").is_empty()
        && ["created", "grace"].iter().all(|key| {
            data[key]
                .as_i64()
                .is_some_and(|v| (0..=store::LAST_DATE).contains(&v))
        })
        && label.is_some_and(|label| store::validate_label(label).is_ok())
        && pinned.is_some()
        && match retention {
            Retention::V1 { expires } => {
                expires == 0 || (pinned == Some(false) && label == Some(""))
            }
            v2 => v2 == retention_of(data),
        };
    if valid {
        Ok(())
    } else {
        Err(set_aside("invalid"))
    }
}

fn decode_clip(
    root: &[u8; 32],
    id: &str,
    nonce: &str,
    retention: Retention,
    cipher: &[u8],
) -> Result<Value> {
    let raw = Zeroizing::new(
        decrypt(root, cipher, &aad(id, nonce, retention))
            .map_err(|_| set_aside("undecryptable"))?,
    );
    let data: Value = serde_json::from_slice(&raw).map_err(|_| set_aside("malformed"))?;
    validate_clip(&data, id, retention)?;
    Ok(data)
}

/// Authenticated locator for the first full envelope. The digest pins its
/// bytes even if a writer retried a nonce with a fresh encryption.
#[derive(Serialize, Deserialize, PartialEq, Clone)]
struct Content {
    nonce: String,
    retention: Retention,
    hash: String,
}
impl Content {
    fn new(nonce: &str, retention: Retention, cipher: &[u8]) -> Self {
        Self {
            nonce: nonce.into(),
            retention,
            hash: b64(blake3::hash(cipher).as_bytes()),
        }
    }
}

#[derive(Serialize, Deserialize)]
struct Metadata {
    content: Content,
    #[serde(default)]
    declassified: bool,
    pinned: bool,
    label: String,
    created: i64,
    grace: i64,
}

impl Metadata {
    fn aad(id: &str, nonce: &str, retention: Retention) -> String {
        format!("metadata/{}", aad(id, nonce, retention))
    }
    fn open(
        root: &[u8; 32],
        id: &str,
        nonce: &str,
        retention: Retention,
        cipher: &[u8],
    ) -> Result<Self> {
        let raw = Zeroizing::new(
            decrypt(root, cipher, &Self::aad(id, nonce, retention))
                .map_err(|_| set_aside("undecryptable"))?,
        );
        let meta: Self = serde_json::from_slice(&raw).map_err(|_| set_aside("malformed"))?;
        ensure!(
            (0..=store::LAST_DATE).contains(&meta.created)
                && (0..=store::LAST_DATE).contains(&meta.grace)
                && retention_of(&meta.fields()) == retention,
            set_aside("invalid")
        );
        store::validate_label(&meta.label)?;
        Ok(meta)
    }
    fn fields(&self) -> Value {
        let mut fields = json!({"pinned":self.pinned,"label":self.label,"created":self.created,"grace":self.grace});
        // Metadata may add a clearance, never revoke one in the base.
        if self.declassified {
            fields["declassified"] = json!(true);
        }
        fields
    }
}

struct PendingUpload {
    id: String,
    nonce: String,
    op: String,
    expired_base: Option<String>,
}

enum Preparation {
    Idle,
    Deferred,
    Ready(Upload),
    Expired {
        id: String,
        nonce: String,
        expected: String,
    },
}

struct Upload {
    id: String,
    nonce: String,
    cipher: Option<Vec<u8>>,
    content: Option<Content>,
    edit: bool,
    expected: Option<String>,
    /// `(keep, anchor, grace)`, all zero for a deletion.
    retention: (bool, i64, i64),
}

impl Upload {
    fn body<'a>(&'a self, proof: Option<&'a str>) -> transport::Body<'a> {
        match &self.cipher {
            Some(data) if self.edit => transport::Body::Metadata(data),
            Some(data) => transport::Body::Full(data),
            None => transport::Body::Delete(proof.expect("deletion requires proof")),
        }
    }
}

#[derive(PartialEq, Debug)]
enum Conflict {
    First,
    Rescan,
    Stuck,
}

impl Store {
    fn setting(&self, key: &str) -> Result<Option<String>> {
        Ok(self
            .db
            .query_row("SELECT v FROM settings WHERE k=?", [key], |r| r.get(0))
            .optional()?)
    }
    fn put_setting(&self, key: &str, value: &str) -> Result<()> {
        self.db.execute(
            "INSERT OR REPLACE INTO settings VALUES(?,?)",
            params![key, value],
        )?;
        Ok(())
    }
    pub(super) fn clock_skewed(&self) -> Result<bool> {
        Ok(self.setting("clockSkew")?.is_some())
    }
    fn may_expire(&self, id: &str) -> Result<bool> {
        let days = self.days()?;
        Ok(days > 0
            && !self.clock_skewed()?
            && self
                .db
                .prepare(
                    "SELECT 1 FROM clips WHERE id=? AND created<=? AND grace<=?
                     AND NOT pinned AND label=''",
                )?
                .exists(params![id, now() - days * DAY, now()])?)
    }
    fn has_clip(&self, id: &str) -> Result<bool> {
        Ok(self
            .db
            .prepare("SELECT 1 FROM clips WHERE id=?")?
            .exists([id])?)
    }
    /// A deletion of `id` is queued here.
    fn deleting(&self, id: &str) -> Result<bool> {
        Ok(self
            .db
            .prepare("SELECT 1 FROM pending WHERE id=? AND op='delete'")?
            .exists([id])?)
    }
    fn deleted_manually(&self, id: &str) -> Result<bool> {
        Ok(self
            .db
            .prepare("SELECT 1 FROM tombstones WHERE id=? AND manual")?
            .exists([id])?)
    }
    /// Applied before. A set-aside version is not known.
    fn known(&self, id: &str, nonce: &str) -> Result<bool> {
        Ok(self
            .db
            .prepare(
                "SELECT 1 FROM versions v WHERE id=? AND nonce=?
                 AND content IS NOT NULL AND (NOT stale OR EXISTS(SELECT 1 FROM clips WHERE id=v.id)) AND NOT EXISTS
                 (SELECT 1 FROM unapplied u WHERE u.id=v.id AND u.nonce=v.nonce)",
            )?
            .exists(params![id, nonce])?)
    }

    /// Bind this history to one account. The URL-based binding of earlier
    /// versions is upgraded only when binding, after the relay accepted the
    /// credentials, so a failed first contact leaves it as it was.
    fn account(&self, root: &[u8; 32], url: &str, bind: bool) -> Result<()> {
        let current = account_id(root);
        match self.setting("account")? {
            Some(bound) if bound == current => {}
            Some(bound) if bound == legacy_account_id(root, url) => {
                if bind {
                    self.put_setting("account", &current)?
                }
            }
            Some(_) => {
                return Err(coded(
                    "account_mismatch",
                    "This history belongs to another sync account. Forget that account first.",
                ));
            }
            None if bind => {
                // Joining an account this device forgot resumes its history.
                let legacy = legacy_account_id(root, url);
                let tx = self.db.unchecked_transaction()?;
                tx.execute(
                    "INSERT OR REPLACE INTO settings VALUES('account',?)",
                    [&current],
                )?;
                tx.execute(
                    "INSERT INTO pending(id,op,nonce,edits,expired_created,expired_grace)
                     SELECT id,op,nonce,edits,expired_created,expired_grace FROM parked WHERE account IN (?1,?2)
                     ON CONFLICT(id) DO UPDATE SET
                       op=CASE WHEN excluded.op='delete' THEN 'delete' ELSE op END,
                       edits=CASE WHEN excluded.op='delete' OR op='delete' THEN NULL
                         ELSE coalesce(edits,?3)|coalesce(excluded.edits,?3) END",
                    params![current, legacy, store::EDIT_LEGACY],
                )?;
                tx.execute(
                    "DELETE FROM parked WHERE account IN (?1,?2)",
                    params![current, legacy],
                )?;
                tx.execute(
                    "DELETE FROM detached WHERE account IN (?1,?2)",
                    params![current, legacy],
                )?;
                tx.commit()?;
            }
            None => {}
        }
        Ok(())
    }
    /// Whether this device may vouch for `root` to the relay: its history is
    /// bound to that account, or it created the account.
    fn key_trusted(&self, root: &[u8; 32], url: &str) -> Result<bool> {
        let current = account_id(root);
        Ok(match self.setting("account")? {
            Some(bound) => bound == current || bound == legacy_account_id(root, url),
            None => self.setting("keyFor")?.as_deref() == Some(current.as_str()),
        })
    }
    fn ensure_unbound(&self) -> Result<()> {
        ensure!(
            self.setting("account")?.is_none(),
            coded(
                "account_mismatch",
                "This history belongs to a sync account. Forget that account first."
            )
        );
        Ok(())
    }
    /// Local unbind. The account's clips stay as local-only history, and its
    /// unsent edits and deletions wait, until this device joins that account
    /// again; another account never receives them. Clips captured while no
    /// account is bound upload to the next one.
    fn forget_account(&mut self) -> Result<()> {
        let tx = self.db.transaction()?;
        let account: Option<String> = tx
            .query_row("SELECT v FROM settings WHERE k='account'", [], |r| r.get(0))
            .optional()?;
        if let Some(account) = account {
            tx.execute(
                "INSERT OR IGNORE INTO detached
                 SELECT id,?1 FROM versions UNION SELECT id,?1 FROM pending
                 UNION SELECT id,?1 FROM withdrawals JOIN clips USING(id)
                 UNION SELECT id,?1 FROM clips WHERE syncable OR remote
                 UNION SELECT id,?1 FROM archives
                 UNION SELECT id,?1 FROM lineage
                 UNION SELECT replaces,?1 FROM lineage",
                [&account],
            )?;
            // Operations wait for the account their clip belongs to. A
            // deletion supersedes an earlier edit and intents add up.
            tx.execute(
                "INSERT INTO parked(account,id,op,nonce,edits,expired_created,expired_grace)
                 SELECT coalesce(d.account,?1),p.id,p.op,p.nonce,p.edits,p.expired_created,p.expired_grace
                 FROM pending p LEFT JOIN detached d USING(id) WHERE true
                 ON CONFLICT(account,id) DO UPDATE SET nonce=excluded.nonce,
                   expired_created=excluded.expired_created,expired_grace=excluded.expired_grace,
                   op=CASE WHEN excluded.op='delete' THEN 'delete' ELSE op END,
                   edits=CASE WHEN excluded.op='delete' OR op='delete' THEN NULL
                     ELSE coalesce(edits,?2)|coalesce(excluded.edits,?2) END",
                params![account, store::EDIT_LEGACY],
            )?;
            tx.execute("DELETE FROM pending", [])?;
        }
        tx.execute(
            "DELETE FROM settings WHERE k IN ('account','epoch','labelSent',
             'restore','keyFor','policy','policyAt','policyDirty','overdueSince','clockSkew','waitingUntil')",
            [],
        )?;
        restart_stream(&tx)?;
        tx.execute("DELETE FROM versions", [])?;
        tx.execute("DELETE FROM unapplied", [])?;
        tx.commit()?;
        Ok(())
    }
    /// Credentials for redeeming one ticket. Deterministic, so a retry after
    /// a lost response registers the same device instead of failing.
    fn join_identity(&self, ticket: &str) -> (String, String) {
        let seed = Zeroizing::new(blake3::derive_key(
            "draupnir join credential v1",
            self.key.as_slice(),
        ));
        let token = blake3::keyed_hash(&seed, format!("token/{ticket}").as_bytes());
        let device = blake3::keyed_hash(&seed, format!("device/{ticket}").as_bytes());
        let mut bytes = [0; 16];
        bytes.copy_from_slice(&device.as_bytes()[..16]);
        (
            uuid::Builder::from_random_bytes(bytes)
                .into_uuid()
                .to_string(),
            b64(token.as_bytes()),
        )
    }

    /// Write `id`'s attachment again, encrypted for `new_id`.
    fn copy_attachment(&self, id: &str, new_id: &str) -> Result<()> {
        let bytes = Zeroizing::new(store::read_attachment(
            &self.db,
            &self.blobs,
            &self.key,
            id,
        )?);
        archive::stage(
            &self.db,
            &store::attachment(&self.db, &self.blobs, id)?.with_file_name(new_id),
            &encrypt(&self.key, &bytes, new_id)?,
        )?;
        Ok(())
    }

    /// Give a clip a new ID, moving its attachment. Commits with `tx`'s other
    /// changes.
    fn move_clip(
        tx: &rusqlite::Transaction,
        blobs: &Path,
        id: &str,
        new_id: &str,
        blob: bool,
    ) -> Result<()> {
        if blob {
            let from = store::retire_attachment(tx, blobs, id)?;
            archive::retain(tx, &from.with_file_name(new_id))?;
        }
        tx.execute("UPDATE clips SET id=? WHERE id=?", params![new_id, id])?;
        Ok(())
    }

    /// The owner cleared this same immutable content. A local decision
    /// outranks a peer's for agent access. Never lift a storage mask or
    /// authorize a withdrawn ID.
    fn apply_clearance(db: &rusqlite::Connection, id: &str, clearance: i64) -> Result<()> {
        let changed = db.execute(
            "UPDATE clips SET declassified=?2,private=checked<0,syncable=1,hoardable=checked>=0
             WHERE id=?1 AND (remote OR syncable) AND declassified NOT IN (?2,?3)
             AND NOT EXISTS(SELECT 1 FROM withdrawals WHERE id=?1)",
            params![id, clearance, store::CLEARED_HERE],
        )?;
        if changed != 0 && clearance == store::CLEARED_ON_PEER {
            // While private this row could have skipped a detector upgrade.
            let blocked = db.query_row("SELECT kind,text FROM clips WHERE id=?", [id], |row| {
                Ok(store::block_peer_text(
                    row.get_ref(0)?.as_str()?,
                    row.get_ref(1)?.as_str()?,
                ))
            })?;
            db.execute(
                "UPDATE clips SET agent_blocked=? WHERE id=?",
                params![blocked, id],
            )?;
        }
        Ok(())
    }

    /// Publish a local edit of an ID the relay expired under the account-keyed
    /// replacement ID, so devices doing the same offline converge. The edit
    /// keeps its intent: only the fields it changed override a replacement a
    /// peer published first.
    fn reissue(&mut self, root: &[u8; 32], id: &str, blob: bool) -> Result<()> {
        let new_id = replacement_id(root, id);
        // The replacement was deleted, so the capture was.
        if self.deleted_manually(&new_id)? || self.deleting(&new_id)? {
            self.delete_remote(id, true)?;
            return self.republish_deletion(id);
        }
        let (edits, clearance): (i64, i64) = self.db.query_row(
            "SELECT coalesce(edits,?2),declassified FROM pending JOIN clips USING(id) WHERE id=?1",
            params![id, store::EDIT_LEGACY],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        let exists = self.has_clip(&new_id)?;
        if blob {
            if exists {
                ensure!(
                    store::read_attachment(&self.db, &self.blobs, &self.key, id)?
                        == store::read_attachment(&self.db, &self.blobs, &self.key, &new_id)?,
                    "replacement attachment mismatch"
                );
            } else {
                self.copy_attachment(id, &new_id)?;
            }
        }
        let tx = self.db.transaction()?;
        if exists {
            // A full snapshot can deliver a peer's reissue before the old
            // version is found missing. Merge only the local metadata edit.
            ensure!(
                tx.execute(
                    "UPDATE clips AS dest SET (pinned,label,grace,created)=
             (SELECT CASE WHEN ?3&?4 THEN src.pinned
                       WHEN ?3&?6 THEN src.pinned OR dest.pinned ELSE dest.pinned END,
                     CASE WHEN ?3&?5 OR (?3&?6 AND dest.label='') THEN src.label ELSE dest.label END,
                     max(src.grace,dest.grace),max(src.created,dest.created)
              FROM clips src WHERE src.id=?1)
             WHERE dest.id=?2 AND EXISTS(SELECT 1 FROM clips src WHERE src.id=?1
               AND (src.kind,src.text,src.ocr,src.blob)=(dest.kind,dest.text,dest.ocr,dest.blob))",
                    params![id, new_id, edits, store::EDIT_PIN, store::EDIT_LABEL, store::EDIT_LEGACY]
                )? == 1,
                "replacement content mismatch"
            );
            if clearance != 0 {
                Self::apply_clearance(&tx, &new_id, clearance)?;
            }
            if blob {
                store::retire_attachment(&tx, &self.blobs, id)?;
            }
            tx.execute("DELETE FROM clips WHERE id=?", [id])?;
        } else {
            Self::move_clip(&tx, &self.blobs, id, &new_id, blob)?;
        }
        tx.execute("DELETE FROM versions WHERE id=?", [id])?;
        tx.execute("DELETE FROM pending WHERE id=?", [id])?;
        tx.execute(
            "INSERT OR IGNORE INTO lineage VALUES(?,?)",
            params![new_id, id],
        )?;
        store::queue_put(&tx, &new_id, edits)?;
        tx.commit()?;
        self.grants.remove(id);
        Ok(())
    }

    /// The relay expired the ID or no longer has it. A pending edit (not a
    /// plain republication) that this device still keeps (a pin, a label, or a repeated copy that moved it to
    /// the top) republishes it under a replacement ID. Otherwise the clip
    /// expires locally once local retention allows, after the archive check
    /// in `maintain` where an archive keeps it.
    fn retired(&mut self, root: &[u8; 32], id: &str) -> Result<()> {
        if self
            .db
            .prepare("SELECT 1 FROM clips WHERE id=? AND checked<0")?
            .exists([id])?
        {
            return Err(set_aside(STORAGE));
        }
        let days = self.days()?;
        let protected = self
            .db
            .query_row(
                "SELECT blob FROM clips JOIN pending USING(id)
                 WHERE id=?1 AND syncable AND op='put' AND coalesce(edits,1)!=0
                 AND (pinned OR label!='' OR ?2=0 OR created>?3)",
                params![id, days, now() - days * DAY],
                |r| r.get::<_, bool>(0),
            )
            .optional()?;
        if let Some(blob) = protected {
            return self.reissue(root, id, blob);
        }
        // An unsigned expiry never cancels a manual deletion. Edits on
        // a private import stay with the local copy until clearance can
        // reissue it, or remove_clip discards the copy and its edits.
        self.db.execute(
            "DELETE FROM pending WHERE id=?1 AND op='put' AND NOT EXISTS(
                SELECT 1 FROM clips WHERE id=?1 AND remote AND private AND NOT syncable)",
            [id],
        )?;
        self.db.execute("DELETE FROM versions WHERE id=?", [id])?;
        let archived = self
            .db
            .prepare("SELECT 1 FROM clips WHERE id=? AND hoardable")?
            .exists([id])?
            && self.archive.is_some();
        if self.may_expire(id)? && !archived {
            self.delete_remote(id, false)?;
        }
        // delete_remote leaves private copies for local maintenance,
        // even when their retention has already elapsed.
        self.db.execute(
            "INSERT OR IGNORE INTO tombstones SELECT id,0,?2 FROM clips WHERE id=?1",
            params![id, now()],
        )?;
        Ok(())
    }

    /// Withdraw the entire synced capture, including archived predecessors
    /// unknown to peers that never saw the replacement. Return journalled
    /// files so a vault move can attempt immediate removal after commit.
    pub(crate) fn withdraw(
        tx: &rusqlite::Connection,
        archive: Option<&Path>,
        id: &str,
    ) -> Result<Vec<std::path::PathBuf>> {
        let members = archive::lineage(tx, id)?;
        let reached = !members.is_empty()
            || tx
                .prepare(
                    "SELECT 1 FROM clips WHERE id=?1 AND syncable AND EXISTS(
                 SELECT 1 FROM settings WHERE k='account')
             UNION ALL SELECT 1 FROM versions WHERE id=?1
             UNION ALL SELECT 1 FROM detached WHERE id=?1
             UNION ALL SELECT 1 FROM tombstones WHERE id=?1",
                )?
                .exists([id])?;
        let mut paths = Vec::new();
        for member in std::iter::once(id).chain(members.iter().map(String::as_str)) {
            tx.execute(
                "UPDATE clips SET private=1,visible=0,seen=0,syncable=0,hoardable=0,checked=? WHERE id=?",
                params![store::DETECTOR,member],
            )?;
            tx.execute("DELETE FROM pending WHERE id=? AND op!='delete'", [member])?;
            tx.execute("DELETE FROM parked WHERE id=? AND op!='delete'", [member])?;
            let removed = tx.execute("DELETE FROM archives WHERE id=?", [member])? > 0;
            if let Some(root) = archive {
                let path = archive::archive_path(root, member);
                if removed {
                    archive::defer(tx, &path)?;
                }
                // A previous demotion may have already journalled this file.
                if removed
                    || tx
                        .prepare("SELECT 1 FROM garbage WHERE path=?")?
                        .exists([archive::path_str(&path)?])?
                {
                    paths.push(path);
                }
            } else {
                ensure!(!removed, "archive unconfigured");
            }
            if reached {
                store::ensure_deletion(tx, member)?;
                tx.execute("INSERT OR IGNORE INTO withdrawals(id) VALUES(?)", [member])?;
            }
        }
        Ok(paths)
    }

    /// Withdrawn clips that became syncable again. Their old ID is deleted on
    /// the relay, so they need a new one.
    pub(super) fn reborn(&self, local: bool) -> Result<(Vec<String>, bool)> {
        let mut due = self
            .db
            .prepare(
                "SELECT id FROM withdrawals w JOIN clips c USING(id)
                 WHERE c.syncable AND NOT c.private AND w.retry_at<=?1
                 AND (?2 OR NOT c.blob OR c.spooled>0)
                 AND (?3 OR NOT EXISTS(SELECT 1 FROM detached d WHERE d.id=w.id))
                 ORDER BY w.retry_at,w.rowid LIMIT ?4",
            )?
            .query_map(
                params![now(), self.blobs_ready(), local, UPLOADS as i64 + 1],
                |r| r.get(0),
            )?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        let more = due.len() > UPLOADS;
        due.truncate(UPLOADS);
        Ok((due, more))
    }

    /// Local archiving needs the new ID even when sync is disabled.
    /// Keep a detached clip and its outstanding delete on the same account.
    pub(super) fn try_rebirth(&mut self, id: &str) -> Result<()> {
        match self.rebirth(id) {
            Ok(()) => Ok(()),
            Err(error) if reason(&error) == Some(STORAGE) => {
                self.db.execute(
                    "UPDATE withdrawals SET retry_at=?1+(60<<min(failures,6)),failures=failures+1 WHERE id=?2",
                    params![now(),id],
                )?;
                Ok(())
            }
            Err(error) => Err(error),
        }
    }

    /// Publish a withdrawn clip that became syncable again under a new ID.
    fn rebirth(&mut self, id: &str) -> Result<()> {
        // A shell may have deleted or demoted the row since reborn().
        let Some(blob) = self
            .db
            .query_row(
                "SELECT blob FROM clips JOIN withdrawals USING(id)
             WHERE id=? AND syncable AND NOT private",
                [id],
                |r| r.get::<_, bool>(0),
            )
            .optional()?
        else {
            return Ok(());
        };
        let new_id = Uuid::new_v4().to_string();
        if blob {
            self.copy_attachment(id, &new_id)?;
        }
        let tx = self.db.transaction()?;
        Self::move_clip(&tx, &self.blobs, id, &new_id, blob)?;
        // The signed delete for the old ID must still go out.
        tx.execute("UPDATE clips SET hoardable=1 WHERE id=?", [&new_id])?;
        let detached = tx.execute(
            "INSERT INTO detached SELECT ?,account FROM detached WHERE id=?",
            params![new_id, id],
        )? != 0;
        tx.execute("DELETE FROM withdrawals WHERE id=?", [id])?;
        // A detached replacement has never had a relay version. Park a
        // full publication while live, with no edit to retain after expiry.
        store::queue_put(&tx, &new_id, if detached { 0 } else { store::EDIT_ALL })?;
        tx.commit()?;
        self.grants.remove(id);
        Ok(())
    }

    fn rescan(&mut self) -> Result<()> {
        let tx = self.db.transaction()?;
        restart_stream(&tx)?;
        tx.execute("UPDATE versions SET stale=1", [])?;
        tx.commit()?;
        Ok(())
    }

    /// A different relay epoch means the relay database was restored or
    /// replaced.
    fn check_epoch(&mut self, epoch: &str) -> Result<bool> {
        match self.setting("epoch")? {
            Some(known) if known == epoch => Ok(false),
            None => {
                self.put_setting("epoch", epoch)?;
                // Legacy versions have no authenticated content reference.
                // Obtain it before accepting a metadata-only edit.
                if self
                    .db
                    .prepare("SELECT 1 FROM versions WHERE content IS NULL")?
                    .exists([])?
                {
                    self.rescan()?;
                    return Ok(true);
                }
                Ok(false)
            }
            Some(_) => {
                self.begin_restore(epoch)?;
                Ok(true)
            }
        }
    }

    /// Rescan a restored relay and restore what it lost from this device.
    /// Until the scan ends, an older version never removes a pin or label.
    fn begin_restore(&mut self, epoch: &str) -> Result<()> {
        let tx = self.db.transaction()?;
        tx.execute("INSERT OR REPLACE INTO settings VALUES('epoch',?)", [epoch])?;
        tx.execute("INSERT OR REPLACE INTO settings VALUES('restore','1')", [])?;
        // The restored relay no longer owns the conflicts that caused
        // this delay. Leave independent attachment backoff in place.
        tx.execute(
            "UPDATE pending SET conflicts=0,retry_at=CASE WHEN conflicts>2 THEN 0 ELSE retry_at END
             WHERE conflicts>0",
            [],
        )?;
        restart_stream(&tx)?;
        tx.execute("UPDATE versions SET stale=1,received=0", [])?;
        tx.commit()?;
        Ok(())
    }

    /// A snapshot or a rejected upload may be the only indication that
    /// the relay retired this ID. Keep the stale version until rekeying
    /// succeeds. In particular, never send a metadata edit against it.
    fn retire_or_defer(&mut self, root: &[u8; 32], id: &str) -> Result<()> {
        match self.retired(root, id) {
            Ok(()) => {
                self.db.execute("DELETE FROM versions WHERE id=?", [id])?;
            }
            Err(error) if reason(&error) == Some(STORAGE) => {
                self.db
                    .execute("UPDATE versions SET stale=1 WHERE id=?", [id])?;
                // A masked source waits for authentication. No attachment
                // read was attempted, so there is no upload to back off.
                if self
                    .db
                    .prepare(
                        "SELECT 1 FROM clips WHERE id=?1 AND checked>=0 AND (?2 OR spooled>0)",
                    )?
                    .exists(params![id, self.blobs_ready()])?
                {
                    self.defer_upload(id)?;
                }
            }
            Err(error) => return Err(error),
        }
        Ok(())
    }

    /// Only a syncable copy can repair a relay backup. An import flagged
    /// private keeps local protection without claiming peer fields as edits.
    /// Storage masks retain sync intent until the source verifies.
    fn queue_restore(db: &rusqlite::Connection, id: &str, edits: i64) -> Result<()> {
        if db
            .prepare("SELECT 1 FROM clips WHERE id=? AND syncable")?
            .exists([id])?
        {
            store::queue_put(db, id, edits)?;
        }
        Ok(())
    }

    fn finish_snapshot(&mut self, root: &[u8; 32]) -> Result<()> {
        let restore = self.setting("restore")?.is_some();
        let gone = self
            .db
            .prepare(
                "SELECT id FROM versions v WHERE stale AND (?1 OR NOT EXISTS(
                SELECT 1 FROM pending p WHERE p.id=v.id AND p.retry_at>?2))",
            )?
            .query_map(params![restore, now()], |r| r.get::<_, String>(0))?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        for id in gone {
            if restore {
                // Upload what the restored relay lost. Without an edit it is
                // never reissued under a new ID, so it cannot revive a deletion.
                Self::queue_restore(&self.db, &id, 0)?;
                self.db.execute("DELETE FROM versions WHERE id=?", [&id])?;
            } else {
                self.retire_or_defer(root, &id)?;
            }
        }
        self.db
            .execute("DELETE FROM settings WHERE k='restore'", [])?;
        // A withdrawn ID needs a marker only while its local copy survives.
        self.db.execute(
            "DELETE FROM withdrawals WHERE NOT EXISTS(SELECT 1 FROM clips c WHERE c.id=withdrawals.id)
             AND NOT EXISTS(SELECT 1 FROM pending p WHERE p.id=withdrawals.id)",
            [],
        )?;
        Ok(())
    }

    fn finish_upload(&mut self, root: &[u8; 32], upload: &Upload, accepted: bool) -> Result<()> {
        if !accepted {
            return self.retire_or_defer(root, &upload.id);
        }
        let tx = self.db.transaction()?;
        tx.execute(
            "DELETE FROM pending WHERE id=? AND nonce=?",
            params![upload.id, upload.nonce],
        )?;
        // Whatever was set aside for this ID is older than this version.
        tx.execute("DELETE FROM unapplied WHERE id=?", [&upload.id])?;
        if upload.cipher.is_some() {
            tx.execute(
                "INSERT INTO versions(id,nonce,content) VALUES(?1,?2,?3)
                     ON CONFLICT(id) DO UPDATE SET nonce=?2,stale=0,received=0,content=?3",
                params![
                    upload.id,
                    upload.nonce,
                    serde_json::to_string(&upload.content)?
                ],
            )?;
        } else {
            tx.execute("DELETE FROM versions WHERE id=?", [&upload.id])?;
            tx.execute(
                "INSERT OR REPLACE INTO tombstones VALUES(?,1,?)",
                params![upload.id, now()],
            )?;
        }
        tx.commit()?;
        Ok(())
    }

    /// This device's operation reached the relay earlier and was replaced by
    /// a later version, which built on it. Nothing is left to send, and the
    /// current version is applied again without the operation's local merge.
    fn finish_superseded(&mut self, upload: &Upload, current: &str) -> Result<()> {
        let tx = self.db.transaction()?;
        tx.execute(
            "DELETE FROM pending WHERE id=? AND nonce=?",
            params![upload.id, upload.nonce],
        )?;
        tx.execute(
            "INSERT OR REPLACE INTO unapplied(id,nonce,cursor,reason,version,at) VALUES(?,?,0,?,?,?)",
            params![
                upload.id,
                current,
                SUPERSEDED,
                env!("CARGO_PKG_VERSION"),
                now()
            ],
        )?;
        tx.commit()?;
        Ok(())
    }

    /// The second conflict of an upload rescans. From the third, pulling
    /// cannot resolve it: it waits behind every other upload.
    fn conflict(&mut self, id: &str, nonce: &str) -> Result<Conflict> {
        let count: Option<i64> = self
            .db
            .query_row(
                "UPDATE pending SET conflicts=conflicts+1,
                 retry_at=CASE WHEN conflicts>=2 THEN ?3+(60<<min(conflicts-2,6)) ELSE retry_at END
                 WHERE id=?1 AND nonce=?2 RETURNING conflicts",
                params![id, nonce, now()],
                |r| r.get(0),
            )
            .optional()?;
        Ok(match count {
            Some(2) => {
                self.rescan()?;
                Conflict::Rescan
            }
            Some(count) if count > 2 => Conflict::Stuck,
            _ => Conflict::First,
        })
    }

    pub fn days(&self) -> Result<i64> {
        Ok(self
            .db
            .query_row("SELECT v FROM settings WHERE k='days'", [], |r| {
                r.get::<_, String>(0)
            })?
            .parse()?)
    }
    /// Set the retention policy. A local change is sent to the relay, which
    /// applies it to every synced item at once; no item is uploaded again.
    pub fn set_days(&mut self, days: i64, local: bool) -> Result<()> {
        ensure!((0..=36500).contains(&days), "invalid retention policy");
        let tx = self.db.transaction()?;
        tx.execute("UPDATE settings SET v=? WHERE k='days'", [days.to_string()])?;
        if local {
            tx.execute(
                "INSERT OR REPLACE INTO settings VALUES('policyDirty','1')",
                [],
            )?;
        }
        tx.commit()?;
        Ok(())
    }

    /// Reconcile the account policy with the relay's. Returns the policy to
    /// send: this device changed it, or the relay has none, an older one than
    /// this device adopted, or one no device of this account set.
    fn reconcile_policy(
        &mut self,
        root: &[u8; 32],
        remote: Option<&Policy>,
    ) -> Result<Option<Policy>> {
        let adopted: i64 = self.setting("policyAt")?.map_or(Ok(0), |at| at.parse())?;
        let dirty = self.setting("policyDirty")?.is_some();
        let adopted_nonce = self.setting("policy")?;
        if let Some(policy) = remote
            && !dirty
            && policy.authentic(root)
            && policy.order() >= (adopted, adopted_nonce.as_deref().unwrap_or_default())
        {
            if policy.at > adopted || adopted_nonce.as_deref() != Some(policy.nonce.as_str()) {
                self.set_days(policy.days, false)?;
                self.policy_sent(policy)?;
            }
            return Ok(None);
        }
        let days = self.days()?;
        let at = now().max(adopted + 1);
        let nonce = Uuid::new_v4().to_string();
        Ok(Some(Policy {
            days,
            at,
            mac: policy_mac(root, days, at, &nonce),
            nonce,
        }))
    }

    /// Record `policy` as the account's current one.
    fn policy_sent(&self, policy: &Policy) -> Result<()> {
        // A local change made while this one was in flight stays dirty.
        if self.days()? == policy.days {
            self.db
                .execute("DELETE FROM settings WHERE k='policyDirty'", [])?;
        }
        self.put_setting("policyAt", &policy.at.to_string())?;
        self.put_setting("policy", &policy.nonce)
    }
    fn cursor(&self) -> Result<i64> {
        Ok(self.setting("cursor")?.context("missing cursor")?.parse()?)
    }
    fn set_cursor(&self, cursor: i64) -> Result<()> {
        self.put_setting("cursor", &cursor.to_string())
    }
    /// The gap this device is filling newest first, if any.
    fn gap(&self) -> Result<Option<Gap>> {
        self.setting("gap")?
            .map(|gap| serde_json::from_str(&gap).context("invalid gap"))
            .transpose()
    }
    fn set_gap(&self, gap: &Gap) -> Result<()> {
        self.put_setting("gap", &serde_json::to_string(gap)?)
    }
    /// Leave the gap and read the stream from `cursor`.
    fn close_gap(&mut self, cursor: i64) -> Result<()> {
        let tx = self.db.transaction()?;
        tx.execute("DELETE FROM settings WHERE k='gap'", [])?;
        tx.execute(
            "UPDATE settings SET v=? WHERE k='cursor'",
            [cursor.to_string()],
        )?;
        tx.commit()?;
        Ok(())
    }

    fn defer_upload(&self, id: &str) -> Result<()> {
        self.db.execute(
            "UPDATE pending SET failures=failures+1,retry_at=?2+(60<<min(failures,6))
             WHERE id=?1 AND op='put'",
            params![id, now()],
        )?;
        Ok(())
    }

    /// The next pending operation. Uploads that keep
    /// meeting conflicts go last. Attachments wait while
    /// their storage is offline; text still syncs. Operations on the history
    /// of a forgotten account wait until it is joined again. A clip that stopped being
    /// syncable after it was queued is never sent. An edit waits while the
    /// relay's current version of its clip is unread here, so it never
    /// replaces a version nobody on this device has seen; a deletion does not.
    fn next_pending(&self) -> Result<Option<PendingUpload>> {
        Ok(self
            .db
            .query_row(
                &format!("SELECT p.id,p.nonce,p.op,CASE WHEN p.expired_created IS NOT NULL AND c.id IS NULL AND v.content IS NULL THEN v.nonce END
                 {SYNC_OPERATIONS} AND p.retry_at<=?2
                 AND (p.op='delete' OR (NOT coalesce(v.stale,0)
                   AND (v.content IS NOT NULL OR ?1 OR c.spooled>0 OR NOT coalesce(c.blob,0))
                   AND NOT EXISTS(SELECT 1 FROM unapplied u WHERE u.id=p.id)))
                 ORDER BY p.op='delete' DESC,p.conflicts>2,p.failures,coalesce(c.blob,0),p.conflicts,p.rowid
                 LIMIT 1"),
                params![self.blobs_ready(), now()],
                |r| Ok(PendingUpload{id:r.get(0)?,nonce:r.get(1)?,op:r.get(2)?,expired_base:r.get(3)?}),
            ).optional()?)
    }

    fn prepare_next(&self, root: &[u8; 32]) -> Result<Preparation> {
        let Some(PendingUpload {
            id,
            nonce,
            op,
            expired_base: expected,
        }) = self.next_pending()?
        else {
            return Ok(Preparation::Idle);
        };
        if let Some(expected) = expected {
            return Ok(Preparation::Expired {
                id,
                nonce,
                expected,
            });
        }
        match self.prepare_upload(root, &id, &nonce, &op) {
            Ok(upload) => Ok(Preparation::Ready(upload)),
            Err(error) if reason(&error).is_some() => {
                self.defer_upload(&id)?;
                Ok(Preparation::Deferred)
            }
            Err(error) => Err(error),
        }
    }

    // Maintenance has removed the active contents. The fields it can
    // remove are known to be unpinned and unlabelled. A concurrent change
    // to the other field still wins.
    // For fields without an explicit edit, a legacy put may clear
    // protection only on the exact version the user edited.
    fn merge_expired(&self, id: &str, nonce: &str, value: &mut Value) -> Result<()> {
        let remaining = self
            .db
            .query_row(
                "SELECT coalesce(p.edits,0) | CASE WHEN v.nonce=?2 AND coalesce(p.edits,?4)&?4 THEN ?3 ELSE 0 END,
                    p.expired_created,p.expired_grace FROM pending p LEFT JOIN versions v USING(id)
                 WHERE p.id=?1 AND p.op='put' AND p.expired_created IS NOT NULL",
                params![id, nonce, store::EDIT_ALL, store::EDIT_LEGACY],
                |r| {
                    Ok((
                        r.get::<_, i64>(0)?,
                        r.get::<_, i64>(1)?,
                        r.get::<_, i64>(2)?,
                    ))
                },
            )
            .optional()?;
        if let Some((edits, created, grace)) = remaining {
            if edits & store::EDIT_CLEARED != 0 {
                value["declassified"] = json!(true);
            }
            if edits & store::EDIT_PIN != 0 {
                value["pinned"] = json!(false);
            }
            if edits & store::EDIT_LABEL != 0 {
                value["label"] = json!("");
            }
            value["created"] = json!(created.max(value["created"].as_i64().unwrap_or_default()));
            value["grace"] = json!(grace.max(value["grace"].as_i64().unwrap_or_default()));
        }
        Ok(())
    }

    fn content(&self, id: &str) -> Result<Option<Content>> {
        let encoded: Option<String> = self
            .db
            .query_row("SELECT content FROM versions WHERE id=?", [id], |r| {
                r.get(0)
            })
            .optional()?
            .flatten();
        Ok(encoded
            .map(|value| serde_json::from_str(&value))
            .transpose()?)
    }

    fn prepare_upload(&self, root: &[u8; 32], id: &str, nonce: &str, op: &str) -> Result<Upload> {
        if op == "delete" {
            return Ok(Upload {
                id: id.into(),
                nonce: nonce.into(),
                cipher: None,
                expected: None,
                retention: (false, 0, 0),
                content: None,
                edit: false,
            });
        }
        let content = self.content(id)?;
        let value = if content.is_some() {
            // The common case needs neither the attachment drive nor a
            // large text fetch. Expiry retains dates and owner clearance.
            self.db.query_row(
                "SELECT coalesce(c.pinned,0),coalesce(c.label,''),
                        coalesce(c.created,p.expired_created),coalesce(c.grace,p.expired_grace),
                        coalesce(c.declassified,p.edits&?2,0)!=0
                 FROM pending p LEFT JOIN clips c USING(id) WHERE p.id=?1",
                params![id, store::EDIT_CLEARED],
                |r| {
                    Ok(json!({
                        "pinned":r.get::<_,bool>(0)?,"label":r.get::<_,String>(1)?,
                        "created":r.get::<_,i64>(2)?,"grace":r.get::<_,i64>(3)?,
                        "declassified":r.get::<_,bool>(4)?
                    }))
                },
            )?
        } else {
            let mut value = self.full(id)?;
            let object = value.as_object_mut().context("invalid clip")?;
            for local in LOCAL_FIELDS {
                object.remove(local);
            }
            let (grace, checked, cleared): (i64, i64, bool) = self.db.query_row(
                "SELECT grace,checked,declassified!=0 FROM clips WHERE id=?",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )?;
            value["grace"] = json!(grace);
            value["detector"] = json!(checked);
            value["declassified"] = json!(cleared);
            let replaces: Option<String> = self
                .db
                .query_row("SELECT replaces FROM lineage WHERE id=?", [id], |r| {
                    r.get(0)
                })
                .optional()?;
            if let Some(previous) = replaces {
                value["replaces"] = json!(previous);
            }
            value
        };
        self.seal_upload(root, id, nonce, &value, content)
    }

    fn seal_upload(
        &self,
        root: &[u8; 32],
        id: &str,
        nonce: &str,
        value: &Value,
        content: Option<Content>,
    ) -> Result<Upload> {
        let bound = retention_of(value);
        let Retention::V2 {
            keep,
            anchor,
            grace,
        } = bound
        else {
            unreachable!()
        };
        let expected = self
            .db
            .query_row("SELECT nonce FROM versions WHERE id=?", [id], |r| r.get(0))
            .optional()?;
        let edit = content.is_some();
        let (cipher, content) = if let Some(content) = content {
            let metadata = Metadata {
                content,
                declassified: value["declassified"] == true,
                pinned: value["pinned"].as_bool().context("missing pin")?,
                label: s(value, "label").into(),
                created: value["created"].as_i64().context("missing date")?,
                grace: value["grace"].as_i64().context("missing grace")?,
            };
            let cipher = encrypt(
                root,
                &serde_json::to_vec(&metadata)?,
                &Metadata::aad(id, nonce, bound),
            )?;
            (cipher, metadata.content)
        } else {
            let cipher = encrypt(
                root,
                &Zeroizing::new(serde_json::to_vec(value)?),
                &aad(id, nonce, bound),
            )?;
            let content = Content::new(nonce, bound, &cipher);
            (cipher, content)
        };
        Ok(Upload {
            expected,
            id: id.into(),
            nonce: nonce.into(),
            cipher: Some(cipher),
            content: Some(content),
            edit,
            retention: (keep, anchor, grace),
        })
    }

    fn decode_version(
        &self,
        root: &[u8; 32],
        id: &str,
        nonce: &str,
        retention: Retention,
        cipher: Option<&[u8]>,
        metadata: Option<&[u8]>,
    ) -> Result<(Value, Content)> {
        let Some(metadata) = metadata else {
            let cipher = cipher.ok_or_else(|| set_aside(TRANSFER))?;
            return Ok((
                decode_clip(root, id, nonce, retention, cipher)?,
                Content::new(nonce, retention, cipher),
            ));
        };
        let meta = Metadata::open(root, id, nonce, retention, metadata)?;
        let mut data = meta.fields();
        if !self.has_clip(id)? || self.content(id)?.as_ref() != Some(&meta.content) {
            let cipher = cipher.ok_or_else(|| set_aside(TRANSFER))?;
            let content = &meta.content;
            ensure!(
                content.hash == b64(blake3::hash(cipher).as_bytes()),
                set_aside("invalid")
            );
            let mut base = decode_clip(root, id, &content.nonce, content.retention, cipher)?;
            for (name, value) in data.as_object().context("invalid metadata")? {
                base[name] = value.clone();
            }
            data = base;
        }
        Ok((data, meta.content))
    }
    /// Whether to download an attachment-sized version now.
    fn wants_blob(&self, id: &str, nonce: &str) -> Result<bool> {
        // An object-sized envelope can contain plain text alone.
        Ok(!self.known(id, nonce)? && !self.deleted_manually(id)?)
    }

    /// Apply one change, or set it aside with its reason. Only database
    /// failures propagate. Returns whether it was applied.
    fn receive(&mut self, root: &[u8; 32], change: Change) -> Result<bool> {
        let Change {
            cursor,
            id,
            nonce,
            retention,
            payload,
            metadata,
        } = change;
        // The relay holds the policy now. The old record means nothing.
        if id == POLICY {
            return Ok(true);
        }
        if self.known(&id, &nonce)? {
            self.db
                .execute("UPDATE versions SET stale=0 WHERE id=?", [&id])?;
            return Ok(true);
        }
        let version = matches!(
            payload,
            Payload::Data(_)
                | Payload::Blob(_)
                | Payload::Lost
                | Payload::Malformed
                | Payload::TransferFailed
        );
        let outcome = match payload {
            // The newer version follows later in the stream.
            Payload::Superseded => return Ok(true),
            Payload::Data(_) | Payload::Blob(_) if self.deleted_manually(&id)? => {
                self.republish_deletion(&id)
            }
            Payload::Data(cipher) => self.apply(
                root,
                &id,
                &nonce,
                retention,
                Some(&cipher),
                metadata.as_deref(),
            ),
            Payload::Blob(_) => self.apply(root, &id, &nonce, retention, None, metadata.as_deref()),
            Payload::Lost => {
                // A rescan may discover that a previously applied object
                // disappeared. Keep the CAS nonce for a full repair. Merely
                // seeing a nonce in quarantine never proves we applied it.
                let known = self.db.execute(
                    "UPDATE versions SET stale=0,content=NULL
                     WHERE id=?1 AND nonce=?2
                     AND EXISTS(SELECT 1 FROM clips WHERE id=?1 AND syncable AND NOT private)
                     AND NOT EXISTS(SELECT 1 FROM unapplied WHERE id=?1)",
                    params![id, nonce],
                )?;
                if known == 1 {
                    Ok(())
                } else {
                    Err(set_aside("missing_blob"))
                }
            }
            Payload::TransferFailed => Err(set_aside(TRANSFER)),
            Payload::Malformed => Err(set_aside("malformed")),
            Payload::Expired => self.retired(root, &id),
            Payload::Deleted(proof) => self.apply_deletion(root, &id, &nonce, &proof),
        };
        match outcome {
            Ok(()) => {
                self.db.execute("DELETE FROM unapplied WHERE id=?", [&id])?;
                Ok(true)
            }
            Err(error) => {
                let reason = reason(&error).ok_or(error)?;
                self.db.execute(
                    "INSERT INTO unapplied(id,nonce,cursor,reason,version,at,attempts,retry_at)
                     VALUES(?1,?2,?3,?4,?5,?6,1,?7)
                     ON CONFLICT(id) DO UPDATE SET nonce=?2,cursor=?3,reason=?4,version=?5,at=?6,
                       attempts=CASE WHEN nonce=?2 THEN attempts+1 ELSE 1 END,
                       retry_at=CASE WHEN nonce=?2 THEN ?6+(60<<min(attempts,6)) ELSE ?7 END",
                    params![
                        id,
                        nonce,
                        cursor,
                        reason,
                        env!("CARGO_PKG_VERSION"),
                        now(),
                        if reason == STORAGE && !self.blobs_ready() {
                            0
                        } else {
                            now() + 60
                        }
                    ],
                )?;
                // Local edits of this ID must build on the relay's version.
                if version {
                    self.db.execute(
                        "INSERT INTO versions(id,nonce) VALUES(?1,?2) ON CONFLICT(id) DO UPDATE
                         SET stale=0,received=CASE WHEN nonce=?2 THEN received ELSE 0 END,nonce=?2",
                        params![id, nonce],
                    )?;
                }
                Ok(false)
            }
        }
    }

    /// A live version of an ID this account deleted came back, as after a
    /// relay restore. Delete it there again.
    fn republish_deletion(&mut self, id: &str) -> Result<()> {
        if !self.deleting(id)? {
            store::queue_delete(&self.db, id)?;
        }
        Ok(())
    }

    fn apply_deletion(
        &mut self,
        root: &[u8; 32],
        id: &str,
        nonce: &str,
        proof: &str,
    ) -> Result<()> {
        // Nothing changes here before the proof is authenticated.
        if proof != deletion_proof(root, id, nonce) {
            return Err(set_aside("invalid_proof"));
        }
        // A relay proof is authoritative only inside sync. Each private
        // member of the lineage stays local, regardless of who signed it.
        let members = archive::lineage(&self.db, id)?;
        self.delete_remote(id, true)?;
        let tx = self.db.transaction()?;
        for member in std::iter::once(id).chain(members.iter().map(String::as_str)) {
            tx.execute(
                "DELETE FROM pending WHERE id=? AND (?2 OR op!='delete')",
                params![member, member == id],
            )?;
            // This device may be the only one that saw an intermediate
            // replacement. Its proof must reach peers that missed the link.
            if member != id {
                store::ensure_deletion(&tx, member)?;
            }
            // The proof retires this ID even if a newer detector kept
            // the received clip privately. A later owner clearance must
            // publish a fresh ID without ever reviving the deleted one.
            tx.execute(
                "INSERT OR IGNORE INTO withdrawals(id)
                 SELECT id FROM clips WHERE id=? AND remote AND private AND NOT syncable",
                [member],
            )?;
            tx.execute("DELETE FROM versions WHERE id=?", [member])?;
            tx.execute(
                "INSERT OR REPLACE INTO tombstones VALUES(?,1,?)",
                params![member, now()],
            )?;
        }
        tx.commit()?;
        Ok(())
    }

    fn apply(
        &mut self,
        root: &[u8; 32],
        id: &str,
        nonce: &str,
        retention: Retention,
        cipher: Option<&[u8]>,
        metadata: Option<&[u8]>,
    ) -> Result<()> {
        let (mut data, content) =
            self.decode_version(root, id, nonce, retention, cipher, metadata)?;
        self.merge_expired(id, nonce, &mut data)?;
        // A replacement names the capture it replaces, which only a device
        // of this account can do.
        let replaces = match data.as_object_mut().and_then(|o| o.remove("replaces")) {
            None => None,
            Some(Value::String(previous)) if replacement_id(root, &previous) == id => {
                Some(previous)
            }
            Some(_) => return Err(set_aside("invalid")),
        };
        if let Some(previous) = &replaces {
            self.db.execute(
                "INSERT OR IGNORE INTO lineage VALUES(?,?)",
                params![id, previous],
            )?;
            // The capture was deleted here before its replacement arrived.
            if self.deleted_manually(previous)? || self.deleting(previous)? {
                self.delete_remote(id, true)?;
                return self.republish_deletion(id);
            }
            // A gap reads newest first, so the replacement can come before
            // the expiry that made it, of a capture here or of an earlier
            // replacement of one. Wait for the expiries, as in the stream, so
            // this device never holds two editable copies of one clip.
            if self.gap()?.is_some() {
                let created = data["created"].as_i64().unwrap_or(0).clamp(0, now());
                let until = self.waiting_until()?.map_or(created, |u| u.max(created));
                self.put_setting("waitingUntil", &until.to_string())?;
                return Err(set_aside(AWAITING_ORIGINAL));
            }
        }
        let pending: Option<(String, i64)> = self
            .db
            .query_row(
                "SELECT op,coalesce(edits,?2) FROM pending WHERE id=?1",
                params![id, store::EDIT_LEGACY],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?;
        // A local deletion is on its way and wins.
        if pending.as_ref().is_some_and(|(op, _)| op == "delete") {
            return self.record_version(id, nonce, &content);
        }
        let exists = self.has_clip(id)?;
        if !exists && self.has_clip(&replacement_id(root, id))? {
            return Ok(());
        }
        let remote_pinned = data["pinned"].as_bool().unwrap_or(false);
        let remote_label = s(&data, "label").to_owned();
        let remote_grace = data["grace"].as_i64().unwrap_or(0);
        // A repeated copy moves a clip to the top on its device. Dates only
        // move forward here, so an older version never makes a clip expire
        // sooner, and like captures they are never in the future.
        let remote_created = data["created"].as_i64().unwrap_or(0).min(now());
        // Even a private import needs the metadata corresponding to the
        // version we acknowledge. Only actual local edits override it.
        let mut restore_edits = 0;
        let (pinned, label) = if exists {
            let (pinned, label, created, grace, cleared): (bool, String, i64, i64, bool) =
                self.db.query_row(
                    "SELECT pinned,label,created,grace,declassified!=0 FROM clips WHERE id=?",
                    [id],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
                )?;
            let mut edits = pending.map_or(0, |(_, edits)| edits);
            if self.setting("restore")?.is_some() {
                // A restored relay can predate our last successful upload.
                // Repair missing fields even if another edit is waiting.
                if pinned && !remote_pinned {
                    restore_edits |= store::EDIT_PIN;
                }
                if !label.is_empty() && label != remote_label {
                    restore_edits |= store::EDIT_LABEL;
                }
                if cleared && data["declassified"] != true {
                    restore_edits |= store::EDIT_CLEARED;
                }
                if created > remote_created || grace > remote_grace {
                    restore_edits |= store::EDIT_DATE;
                }
                // Keep the pending nonce if it already covers the repair.
                restore_edits &= !edits;
                edits |= restore_edits;
            }
            // New edits override a legacy snapshot one field at a time.
            let legacy = edits & store::EDIT_LEGACY != 0;
            let pinned = if edits & store::EDIT_PIN != 0 {
                pinned
            } else {
                remote_pinned || (legacy && pinned)
            };
            let label = if edits & store::EDIT_LABEL != 0 || (legacy && remote_label.is_empty()) {
                label
            } else {
                remote_label
            };
            (pinned, label)
        } else {
            self.capture(&data, Origin::Remote)?;
            if !self.has_clip(id)? {
                return Err(set_aside("invalid"));
            }
            (remote_pinned, remote_label)
        };
        let tx = self.db.transaction()?;
        // This record can clear a private import. Decide whether it can
        // repair the restored relay using its resulting sync eligibility.
        if exists && data["declassified"] == true {
            Self::apply_clearance(&tx, id, store::CLEARED_ON_PEER)?;
        }
        if restore_edits != 0 {
            Self::queue_restore(&tx, id, restore_edits)?;
        }
        tx.execute(
            "UPDATE clips SET pinned=?1,label=?2,grace=max(grace,?3),created=max(created,?4) WHERE id=?5",
            params![pinned, label, remote_grace, remote_created, id],
        )?;
        tx.execute(
            "UPDATE pending SET expired_created=NULL,expired_grace=NULL WHERE id=?",
            [id],
        )?;
        // The relay holds a live version again, so an earlier expiry is void.
        tx.execute("DELETE FROM tombstones WHERE id=? AND NOT manual", [id])?;
        tx.commit()?;
        self.record_version(id, nonce, &content)
    }

    /// Remember the relay's current version, the one the next upload replaces.
    fn record_version(&self, id: &str, nonce: &str, content: &Content) -> Result<()> {
        self.db.execute(
            "INSERT INTO versions(id,nonce,content) VALUES(?1,?2,?3)
             ON CONFLICT(id) DO UPDATE SET stale=0,content=?3,
               received=CASE WHEN nonce=?2 THEN received ELSE 0 END,nonce=?2",
            params![id, nonce, serde_json::to_string(content)?],
        )?;
        Ok(())
    }

    /// Set-aside changes worth fetching again: waiting for storage that is
    /// back, superseded, or quarantined by a different core version.
    /// Replacements a gap set aside wait for `waiting_replacements`.
    fn retries_due(&self) -> Result<Vec<(String, String)>> {
        Ok(self
            .db
            .prepare(
                "SELECT id,nonce FROM unapplied
                 WHERE (version!=?3 AND reason!=?8) OR (retry_at<=?6 AND
                      ((reason=?1 AND ?2) OR reason IN (?5,?7)))
                 ORDER BY attempts,cursor LIMIT ?4",
            )?
            .query_map(
                params![
                    STORAGE,
                    self.blobs_ready(),
                    env!("CARGO_PKG_VERSION"),
                    RETRIES as i64,
                    SUPERSEDED,
                    now(),
                    TRANSFER,
                    AWAITING_ORIGINAL
                ],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )?
            .collect::<rusqlite::Result<Vec<_>>>()?)
    }

    /// Replacements a gap set aside, in stream order.
    fn waiting_replacements(&self) -> Result<Vec<(String, String)>> {
        Ok(self
            .db
            .prepare("SELECT id,nonce FROM unapplied WHERE reason=? ORDER BY cursor")?
            .query_map([AWAITING_ORIGINAL], |r| Ok((r.get(0)?, r.get(1)?)))?
            .collect::<rusqlite::Result<Vec<_>>>()?)
    }

    /// Whether a replacement just fetched still waits, because a peer changed
    /// it since the stream was read. The stream then has its newer version or
    /// its end. If it waits again once the stream is read on, the relay has
    /// neither, as after a reset, and there is nothing left to wait for.
    fn still_waiting(&self, id: &str, nonce: &str) -> Result<bool> {
        let first = self.db.execute(
            "UPDATE unapplied SET retry_at=0 WHERE id=? AND nonce=? AND reason=? AND retry_at>0",
            params![id, nonce, AWAITING_ORIGINAL],
        )? == 1;
        if !first {
            self.db.execute(
                "DELETE FROM unapplied WHERE id=? AND nonce=? AND reason=?",
                params![id, nonce, AWAITING_ORIGINAL],
            )?;
        }
        Ok(first)
    }

    /// The newest capture date among the replacements a gap set aside.
    fn waiting_until(&self) -> Result<Option<i64>> {
        if self.waiting_replacements()?.is_empty() {
            return Ok(None);
        }
        Ok(self
            .setting("waitingUntil")?
            .map(|v| v.parse())
            .transpose()?)
    }

    /// Archived versions awaiting a receipt. Each is verified before sending.
    fn receipts_due(&self) -> Result<Vec<(String, String)>> {
        if !self.archive_ready() {
            return Ok(Vec::new());
        }
        Ok(self
            .db
            .prepare(
                "SELECT id,nonce FROM versions v JOIN archives USING(id)
                 WHERE received=0 AND NOT stale AND receipt_after<=?
                 AND NOT EXISTS(SELECT 1 FROM clips c WHERE c.id=v.id AND c.private)
                 AND NOT EXISTS(SELECT 1 FROM pending p WHERE p.id=v.id)
                 AND NOT EXISTS(SELECT 1 FROM unapplied u WHERE u.id=v.id)
                 ORDER BY receipt_after,archives.rowid LIMIT ?",
            )?
            .query_map([now(), RECEIPTS as i64], |r| Ok((r.get(0)?, r.get(1)?)))?
            .collect::<rusqlite::Result<Vec<_>>>()?)
    }

    fn label_due(&self) -> Result<Option<String>> {
        Ok(
            (self.setting("labelSent")?.as_deref() != Some(self.device.as_str()))
                .then(|| self.device.clone()),
        )
    }

    /// Current conditions of this device's sync, as problems.
    fn sync_problems(&self, problems: &mut Vec<Value>) -> Result<i64> {
        let quarantined: i64 = self.db.query_row(
            "SELECT count(*) FROM unapplied WHERE reason NOT IN (?,?,?,?)",
            [STORAGE, SUPERSEDED, TRANSFER, AWAITING_ORIGINAL],
            |r| r.get(0),
        )?;
        let (conflict, failed_upload): (bool, bool) = self.db.query_row(
            &format!(
                "SELECT coalesce(max(p.conflicts),0)>2,coalesce(max(p.failures),0)>0
                      {SYNC_OPERATIONS} AND (p.conflicts>2 OR p.failures>0)"
            ),
            [],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )?;
        if conflict {
            problems.push(problem("conflict","A change repeatedly conflicted with a newer version. Sync will retry it after a delay."));
        }
        if quarantined > 0 {
            problems.push(problem(
                "quarantined",
                format!(
                    "{quarantined} synced changes could not be applied and were set aside. \
                     They are retried after an update."
                ),
            ));
        }
        if self
            .db
            .prepare("SELECT 1 FROM unapplied WHERE reason=?")?
            .exists([TRANSFER])?
        {
            problems.push(problem(
                TRANSFER,
                "Some synced attachments could not be downloaded. They will be retried.",
            ));
        }
        if failed_upload || self.db.prepare("SELECT 1 FROM withdrawals w JOIN clips USING(id) WHERE syncable AND w.failures>0 AND blob AND (?1 OR spooled>0)
            AND NOT EXISTS(SELECT 1 FROM detached d WHERE d.id=w.id)
            UNION ALL SELECT 1 FROM archives JOIN versions USING(id) WHERE receipt_after>0 AND received=0")?.exists([self.blobs_ready()])? {
            problems.push(problem("attachment_unreadable","Some attachments could not be read or verified. Check storage access. Sync will retry them."));
        }
        let lost: i64 =
            self.db
                .query_row("SELECT count(*) FROM archives WHERE damaged AND NOT EXISTS(SELECT 1 FROM clips WHERE clips.id=archives.id)", [], |r| {
                    r.get(0)
                })?;
        if lost > 0 {
            problems.push(problem(
                "archive_corrupt",
                format!(
                    "{lost} archived items failed verification and are no longer in history. \
                     They were not confirmed to the relay."
                ),
            ));
        }
        Ok(quarantined)
    }

    pub(super) fn waiting_for_storage(&self) -> Result<i64> {
        // A deferred expiry, a masked source and an upload can all
        // refer to the same attachment. Count IDs, not reasons.
        Ok(self.db.query_row(
            "SELECT count(*) FROM (
               SELECT id FROM unapplied WHERE reason=?1
               UNION SELECT id FROM clips WHERE checked<0 OR spooled>0
               UNION SELECT id FROM clips c WHERE ?2 AND blob AND syncable
                 AND (EXISTS(SELECT 1 FROM withdrawals w WHERE w.id=c.id)
                      OR (EXISTS(SELECT 1 FROM pending p WHERE p.id=c.id AND p.op!='delete')
                          AND NOT EXISTS(SELECT 1 FROM detached d WHERE d.id=c.id)))
               UNION SELECT id FROM versions JOIN archives USING(id) WHERE ?3 AND received=0
             )",
            params![
                STORAGE,
                !self.blobs_ready(),
                self.archive.is_some() && !self.archive_ready()
            ],
            |r| r.get(0),
        )?)
    }
}

/// What the engine needs from its surroundings. Production uses the shared
/// store and the network; tests use a private store and an in-process relay.
trait Host {
    fn store<T>(&self, f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T>;
    fn http(&self) -> Box<dyn Http>;
    /// How long one sync call keeps taking steps.
    fn budget(&self) -> Duration;
}

struct Live;
impl Host for Live {
    fn store<T>(&self, f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T> {
        with_store(f)
    }
    fn http(&self) -> Box<dyn Http> {
        Box::new(Ureq::new())
    }
    fn budget(&self) -> Duration {
        BUDGET
    }
}

pub fn run(op: &str, q: &Value) -> Result<Value> {
    let _guard = match SYNC.try_lock() {
        Ok(guard) => guard,
        // The lock guards no data, so a panic in an earlier sync leaves
        // nothing inconsistent behind it.
        Err(std::sync::TryLockError::Poisoned(poisoned)) => poisoned.into_inner(),
        Err(std::sync::TryLockError::WouldBlock) => {
            return Err(coded("busy", "Sync is already running."));
        }
    };
    execute(&Live, op, q)
}

fn execute(host: &impl Host, op: &str, q: &Value) -> Result<Value> {
    let session = || Session::open(host, Config::parse(req(q, "config")?)?);
    match op {
        "bootstrap" => bootstrap(host, req(q, "url")?),
        "join" => join(host, req(q, "config")?),
        "forgetAccount" => {
            host.store(|db| db.forget_account())?;
            Ok(json!({}))
        }
        "sync" => session()?.sync(),
        "pair" => session()?.pair(),
        "devices" => session()?.devices(),
        "revoke" => session()?.revoke(req(q, "deviceId")?),
        _ => Err(coded("invalid", "unknown sync operation")),
    }
}

fn bootstrap(host: &impl Host, url: &str) -> Result<Value> {
    let config = Config {
        url: url.trim_end_matches('/').to_owned(),
        root: b64(OsRng.r#gen::<[u8; 32]>()),
        token: b64(OsRng.r#gen::<[u8; 32]>()),
        device: Uuid::new_v4().to_string(),
    };
    Client::new(&config.url, &config.token, &config.device, host.http())?;
    let account = account_id(&*root_key(&config.root)?);
    // The first device vouches for the new account key on its first sync.
    host.store(|db| {
        db.ensure_unbound()?;
        db.put_setting("keyFor", &account)
    })?;
    let mut out = config.export()?;
    out["digest"] = json!(secret_digest(&config.token));
    Ok(out)
}

fn join(host: &impl Host, text: &str) -> Result<Value> {
    if let Ok(code) = serde_json::from_str::<Code>(text) {
        return redeem(host, &code);
    }
    // A full configuration from a recovery copy or an earlier version.
    let config: Config = serde_json::from_str(text).map_err(|_| invalid_pairing())?;
    let session = Session::open(host, config)?;
    let page =
        session
            .client
            .pull(0, None)
            .map_err(|error| match error.downcast_ref::<Coded>() {
                Some(coded) if coded.code == "unauthorized" => invalid_pairing(),
                _ => error,
            })?;
    // A bearer credential alone does not prove the account key.
    let confirmed =
        confirm_key(&session.root, page.keycheck.as_deref()).map_err(|_| invalid_pairing())?;
    if !confirmed && !host.store(|db| db.key_trusted(&session.root, &session.config.url))? {
        return Err(unverified_key());
    }
    host.store(|db| db.account(&session.root, &session.config.url, true))?;
    session.config.export()
}

fn redeem(host: &impl Host, code: &Code) -> Result<Value> {
    let root = root_key(&code.root).map_err(|_| invalid_pairing())?;
    transport::check_key(&code.ticket).map_err(|_| invalid_pairing())?;
    let (device, token, name) = host.store(|db| {
        db.account(&root, &code.url, false)?;
        let (device, token) = db.join_identity(&code.ticket);
        Ok((device, token, db.device.clone()))
    })?;
    // The relay learns only the digest of the credential this device made.
    Client::anonymous(&code.url, host.http())?.join(
        &code.ticket,
        &ticket_check(&root, &code.ticket),
        &device,
        &secret_digest(&token),
        &seal_label(&root, &device, &name)?,
    )?;
    let config = Config {
        url: code.url.clone(),
        root: code.root.clone(),
        token,
        device,
    };
    let session = Session::open(host, config)?;
    // The ticket proved the key to the relay. The check record must agree.
    confirm_key(
        &session.root,
        session.client.pull(0, None)?.keycheck.as_deref(),
    )?;
    host.store(|db| {
        db.account(&session.root, &session.config.url, true)?;
        db.put_setting("labelSent", &name)
    })?;
    session.config.export()
}

/// Whether the relay's account key check confirms `root`. `false` when the
/// relay has none yet.
fn confirm_key(root: &[u8; 32], check: Option<&str>) -> Result<bool> {
    match check {
        None => Ok(false),
        Some(check) if check == key_check(root) => Ok(true),
        Some(_) => Err(coded(
            "account_key_mismatch",
            "This device's sync key does not match the account. Pair it again.",
        )),
    }
}

fn unverified_key() -> anyhow::Error {
    coded(
        "account_unverified",
        "The relay cannot confirm this sync key yet. Sync a device that is already paired, then try again.",
    )
}

struct Session<'h, H: Host> {
    host: &'h H,
    config: Config,
    root: Zeroizing<[u8; 32]>,
    client: Client,
}

impl<'h, H: Host> Session<'h, H> {
    /// Refuses credentials of another account. Binding waits for the relay.
    fn open(host: &'h H, config: Config) -> Result<Self> {
        let root = root_key(&config.root)?;
        let client = Client::new(&config.url, &config.token, &config.device, host.http())?;
        host.store(|db| db.account(&root, &config.url, false))?;
        Ok(Self {
            host,
            config,
            root,
            client,
        })
    }

    fn pair(&self) -> Result<Value> {
        let ticket = b64(OsRng.r#gen::<[u8; 32]>());
        let expires = self
            .client
            .ticket(&secret_digest(&ticket), &ticket_check(&self.root, &ticket))?;
        let code = Code {
            url: self.config.url.clone(),
            root: self.config.root.clone(),
            ticket,
        };
        Ok(json!({"code":serde_json::to_string(&code)?,"expires":expires}))
    }

    fn devices(&self) -> Result<Value> {
        let current = transport::check_uuid(&self.config.device)?;
        let items = self
            .client
            .devices()?
            .into_iter()
            .map(|device| {
                let label = device
                    .label
                    .as_deref()
                    .and_then(|label| open_label(&self.root, &device.id, label));
                json!({
                    "id":device.id,"label":label,
                    "created":(device.created > 0).then_some(device.created),
                    "lastSeen":(device.last_seen > 0).then_some(device.last_seen),
                    "current":device.id == current,
                })
            })
            .collect::<Vec<_>>();
        Ok(json!({"items":items}))
    }

    /// Revoking this device also forgets the account locally.
    fn revoke(&self, device: &str) -> Result<Value> {
        let device = transport::check_uuid(device)?;
        self.client.revoke(&device)?;
        if device == transport::check_uuid(&self.config.device)? {
            self.host.store(|db| db.forget_account())?;
        }
        Ok(json!({}))
    }

    fn sync(&self) -> Result<Value> {
        let mut report = Report::default();
        let mut allowance = Allowance::new(self.host.budget());
        let more = loop {
            match self.step(&mut report, &mut allowance) {
                Ok(true) if allowance.open() => continue,
                Ok(more) => break more,
                Err(error) => match error.downcast_ref::<Throttled>() {
                    Some(Throttled(seconds)) => {
                        report.retry_after = Some(*seconds);
                        break true;
                    }
                    None => return Err(error),
                },
            }
        };
        if report.repaired > 0 {
            report
                .problems
                .push(archive::repaired_problem(report.repaired));
        }
        let (quarantined, overdue, loading) = self.host.store(|db| {
            if db.clock_skewed()? {
                report.problems.push(problem(
                    "clock_skew",
                    "This device's clock differs from the relay's by more than an hour. \
                     Local expiry is paused until a sync confirms the time.",
                ));
            }
            let overdue = db
                .setting("overdueSince")?
                .map(|v| v.parse::<i64>())
                .transpose()?;
            if overdue.is_some() {
                report.problems.push(problem(
                    "archive_overdue",
                    "The relay last reported items more than two days overdue for archiving. \
                     It deletes unconfirmed items 14 days after they fall due.",
                ));
            }
            Ok((
                db.sync_problems(&mut report.problems)?,
                overdue,
                loading(db.gap()?, db.waiting_until()?),
            ))
        })?;
        let mut out = json!({
            "more":more,"problems":report.problems,"quarantined":quarantined,
        });
        if let Some(time) = report.server_time {
            out["serverTime"] = json!(time);
        }
        if let Some(since) = overdue {
            out["overdueSince"] = json!(since);
        }
        if let Some(seconds) = report.retry_after {
            out["retryAfter"] = json!(seconds);
        }
        if let Some(loading) = loading {
            out["loading"] = loading;
        }
        Ok(out)
    }

    /// One pull, then, once caught up, retries, receipts and uploads.
    /// Returns whether more work is waiting.
    fn step(&self, report: &mut Report, allowance: &mut Allowance) -> Result<bool> {
        let root = &*self.root;
        let (cursor, gap) = self.host.store(|db| Ok((db.cursor()?, db.gap()?)))?;
        let page = self.client.pull(cursor, gap.as_ref())?;
        if !confirm_key(root, page.keycheck.as_deref())? {
            // Upgraded accounts get the check from a device that already
            // holds the verified key.
            if !self
                .host
                .store(|db| db.key_trusted(root, &self.config.url))?
            {
                return Err(unverified_key());
            }
            confirm_key(root, Some(&self.client.keycheck(&key_check(root))?))?;
        }
        // Bind only once the relay accepted these credentials and the key.
        self.host
            .store(|db| db.account(root, &self.config.url, true))?;
        report.server_time = Some(page.server_time);
        // A positive signal matters immediately. An empty page at the
        // end of a successful poll is required to clear an overdue warning.
        self.host.store(|db| {
            if page.server_time.abs_diff(now()) > SKEW as u64 {
                db.put_setting("clockSkew", "1")?;
            } else {
                db.db
                    .execute("DELETE FROM settings WHERE k='clockSkew'", [])?;
            }
            if let Some(since) = page.overdue_since {
                db.put_setting("overdueSince", &since.to_string())?;
            }
            Ok(())
        })?;
        let policy = self
            .host
            .store(|db| db.reconcile_policy(root, page.policy.as_ref()))?;
        if let Some(policy) = policy {
            let winner = self.client.policy(&policy)?;
            self.host.store(|db| {
                if let Some(current) = winner {
                    check(
                        current.authentic(root) && current.order() > policy.order(),
                        "error",
                        "The relay returned an invalid retention policy.",
                    )?;
                    // Preserve a second local edit made while this was in flight.
                    if db.days()? == policy.days {
                        db.set_days(current.days, false)?;
                    }
                    db.policy_sent(&current)
                } else {
                    db.policy_sent(&policy)
                }
            })?;
        }
        if self.host.store(|db| db.check_epoch(&page.epoch))? {
            return Ok(true);
        }
        // A cursor beyond the relay's head: the relay lost history.
        if page.restore {
            self.host.store(|db| db.begin_restore(&page.epoch))?;
            return Ok(true);
        }
        if page.reset {
            self.host.store(|db| db.rescan())?;
            return Ok(true);
        }
        match (gap, page.head) {
            (Some(gap), Some(_)) => return self.fill(gap, page),
            // A relay without gaps answered with the stream. Read on in order.
            (Some(_), None) if cursor > 0 => self.host.store(|db| db.close_gap(cursor))?,
            // A snapshot read past what the gap applied. A version it applied
            // may have expired since and left no tombstone, so scan again.
            (Some(_), None) => {
                self.host.store(|db| db.rescan())?;
                if cursor < 0 {
                    return Ok(true);
                }
            }
            (None, Some(head)) => {
                // A restore merges what this device protects in stream order.
                let ordered = self.host.store(|db| Ok(db.setting("restore")?.is_some()))?;
                if !ordered && page.changes.last().is_some_and(|last| last.cursor < head) {
                    // More than this page is waiting. Read it newest first.
                    let gap = Gap {
                        top: head,
                        before: None,
                    };
                    self.host.store(|db| db.set_gap(&gap))?;
                    return Ok(true);
                }
            }
            (None, None) => {}
        }
        if !page.changes.is_empty() {
            self.receive_all(page.changes)?;
            self.host.store(|db| db.set_cursor(page.cursor))?;
            return Ok(true);
        }
        self.host.store(|db| {
            db.finish_snapshot(root)?;
            db.set_cursor(page.cursor)
        })?;
        // Only now are captures retired whose expiries the relay pruned.
        if self.apply_waiting(allowance)? {
            return Ok(true);
        }
        let (rekeys, mut more) = self.host.store(|db| db.reborn(false))?;
        for id in rekeys {
            // Failed rekeys are reported by sync_problems.
            self.host.store(|db| db.try_rebirth(&id))?;
        }
        // The phases take turns going first, so one whose operations keep
        // using up the budget never starves the others.
        let turn = self.host.store(|db| {
            let turn = db.sync_turn;
            db.sync_turn = (turn + 1) % PHASES.len();
            Ok(turn)
        })?;
        for phase in PHASES.iter().cycle().skip(turn).take(PHASES.len()) {
            more |= match phase {
                Phase::Retry => self.retry(allowance)?,
                Phase::Receipts => self.send_receipts(report, allowance)?,
                Phase::Label => self.send_label(allowance)?,
                Phase::Upload => self.upload(allowance)?,
            };
        }
        if !more && page.overdue_since.is_none() {
            self.host.store(|db| {
                db.db
                    .execute("DELETE FROM settings WHERE k='overdueSince'", [])?;
                Ok(())
            })?;
        }
        Ok(more)
    }

    /// Apply one page of the gap, or leave the gap once it is filled.
    fn fill(&self, gap: Gap, page: Page) -> Result<bool> {
        if page.changes.is_empty() {
            // Read on above the top. The top is the relay's head when the
            // gap opened, never below its tombstone floor then. A floor that
            // passed it meanwhile pruned tombstones this device never saw,
            // and the relay asks for a rescan.
            self.host.store(|db| db.close_gap(gap.top))?;
            return Ok(true);
        }
        self.receive_all(page.changes)?;
        let gap = Gap {
            before: page.last,
            ..gap
        };
        self.host.store(|db| db.set_gap(&gap))?;
        Ok(true)
    }

    fn receive_all(&self, changes: Vec<Change>) -> Result<()> {
        for change in changes {
            let change = self.download(change)?;
            self.host.store(|db| db.receive(&self.root, change))?;
        }
        Ok(())
    }

    fn download(&self, change: Change) -> Result<Change> {
        let Payload::Blob(size) = change.payload else {
            return Ok(change);
        };
        if !self.host.store(|db| {
            if let Some(metadata) = &change.metadata {
                // Verification failures are classified by receive below.
                let Ok(meta) = Metadata::open(
                    &self.root,
                    &change.id,
                    &change.nonce,
                    change.retention,
                    metadata,
                ) else {
                    return Ok(false);
                };
                if db.has_clip(&change.id)?
                    && db.content(&change.id)?.as_ref() == Some(&meta.content)
                {
                    return Ok(false);
                }
            }
            db.wants_blob(&change.id, &change.nonce)
        })? {
            return Ok(change);
        }
        let payload = self.client.blob(&change.id, &change.nonce, size)?;
        Ok(Change { payload, ..change })
    }

    fn send_label(&self, allowance: &mut Allowance) -> Result<bool> {
        let Some(name) = self.host.store(|db| db.label_due())? else {
            return Ok(false);
        };
        if !allowance.claim() {
            return Ok(true);
        }
        self.client
            .label(&seal_label(&self.root, &self.config.device, &name)?)?;
        self.host.store(|db| db.put_setting("labelSent", &name))?;
        Ok(false)
    }

    /// Apply the replacements a filled gap set aside, now that the stream
    /// is read to its end. Returns whether some still wait.
    fn apply_waiting(&self, allowance: &mut Allowance) -> Result<bool> {
        let mut waiting = false;
        for (id, nonce) in self.host.store(|db| db.waiting_replacements())? {
            if !allowance.claim() {
                return Ok(true);
            }
            if let Some(change) = self.client.record(&id, &nonce)? {
                let change = self.download(change)?;
                self.host.store(|db| db.receive(&self.root, change))?;
            }
            waiting |= self.host.store(|db| db.still_waiting(&id, &nonce))?;
        }
        if !waiting {
            self.host.store(|db| {
                db.db
                    .execute("DELETE FROM settings WHERE k='waitingUntil'", [])?;
                Ok(())
            })?;
        }
        Ok(waiting)
    }

    fn retry(&self, allowance: &mut Allowance) -> Result<bool> {
        let due = self.host.store(|db| db.retries_due())?;
        for (id, nonce) in &due {
            if !allowance.claim() {
                return Ok(true);
            }
            match self.client.record(id, nonce)? {
                // The relay moved on. The stream carries the newer version.
                None => self.host.store(|db| {
                    db.db.execute(
                        "DELETE FROM unapplied WHERE id=? AND nonce=?",
                        params![id, nonce],
                    )?;
                    Ok(())
                })?,
                Some(change) => {
                    let change = self.download(change)?;
                    self.host.store(|db| db.receive(&self.root, change))?;
                }
            }
        }
        Ok(due.len() == RETRIES && self.host.store(|db| Ok(!db.retries_due()?.is_empty()))?)
    }

    fn send_receipts(&self, report: &mut Report, allowance: &mut Allowance) -> Result<bool> {
        // Verification can replace a damaged archive and its recorded digest.
        // Never race a path switch copying the old file, and never wait for
        // a slow drive under the history mutex or hold file work over HTTP.
        let files = self.host.store(|db| Ok(db.file_work.clone()))?;
        let guard = match files.try_lock() {
            Ok(guard) => guard,
            Err(std::sync::TryLockError::WouldBlock) => return Ok(false),
            Err(std::sync::TryLockError::Poisoned(poisoned)) => poisoned.into_inner(),
        };
        let due = self.host.store(|db| db.receipts_due())?;
        if !due.is_empty() && !allowance.claim() {
            return Ok(true);
        }
        let mut verified = Vec::new();
        let mut repaired = 0;
        for (id, nonce) in &due {
            let preserved = self.host.store(|db| {
                check(
                    std::sync::Arc::ptr_eq(&db.file_work, &files),
                    "busy",
                    "History was reopened. Try again.",
                )?;
                let status = match db.preserved(id) {
                    Ok(status) => status,
                    Err(error) if reason(&error).is_some() => Preserved::Unavailable,
                    Err(error) => return Err(error),
                };
                if matches!(status, Preserved::Unavailable) {
                    if db.archive_ready() {
                        db.db.execute(
                            "UPDATE archives SET receipt_after=?1+(60<<min(receipt_failures,6)),
                             receipt_failures=receipt_failures+1 WHERE id=?2",
                            params![now(),id],
                        )?;
                    }
                } else {
                    db.db.execute("UPDATE archives SET receipt_after=0,receipt_failures=0 WHERE id=? AND receipt_failures>0",[id])?;
                }
                Ok(status)
            })?;
            match preserved {
                Preserved::Verified => verified.push((id.clone(), nonce.clone())),
                Preserved::Repaired => {
                    repaired += 1;
                    verified.push((id.clone(), nonce.clone()));
                }
                // Reported by `sync_problems` while storage is away.
                Preserved::Unavailable => continue,
                Preserved::Lost => self.host.store(|db| {
                    db.db.execute(
                        "UPDATE versions SET received=-1 WHERE id=? AND nonce=?",
                        params![id, nonce],
                    )?;
                    Ok(())
                })?,
            }
        }
        drop(guard);
        report.repaired += repaired;
        if verified.is_empty() {
            return self.host.store(|db| {
                Ok(due.len() == RECEIPTS && db.archive_ready() && !db.receipts_due()?.is_empty())
            });
        }
        self.client.receipts(&verified)?;
        self.host.store(|db| {
            for (id, nonce) in &verified {
                db.db.execute(
                    "UPDATE versions SET received=1 WHERE id=? AND nonce=?",
                    params![id, nonce],
                )?;
            }
            Ok(())
        })?;
        Ok(due.len() == RECEIPTS)
    }

    fn upload(&self, allowance: &mut Allowance) -> Result<bool> {
        let root = &*self.root;
        let mut progressed = false;
        for _ in 0..UPLOADS {
            if !allowance.claim() {
                return Ok(true);
            }
            let upload = match self.host.store(|db| db.prepare_next(root))? {
                Preparation::Idle => return Ok(false),
                Preparation::Deferred => continue,
                Preparation::Ready(upload) => upload,
                Preparation::Expired {
                    id,
                    nonce,
                    expected,
                } => {
                    // Use the remote content only in memory. Never depend on
                    // local disk space to forward an offline unpin.
                    let Some(mut change) = self.client.record(&id, &expected)? else {
                        self.host.store(|db| db.rescan())?;
                        return Ok(true);
                    };
                    if let Payload::Blob(size) = change.payload {
                        change.payload = self.client.blob(&id, &expected, size)?;
                    }
                    let upload = self.host.store(|db| {
                        if !db
                            .db
                            .prepare("SELECT 1 FROM pending WHERE id=? AND nonce=?")?
                            .exists(params![id, nonce])?
                        {
                            return Ok(None);
                        }
                        if let Payload::Data(cipher) = &change.payload
                            && let Ok((mut data, content)) = db.decode_version(
                                root,
                                &id,
                                &expected,
                                change.retention,
                                Some(cipher),
                                change.metadata.as_deref(),
                            )
                        {
                            db.merge_expired(&id, &expected, &mut data)?;
                            return Ok(Some(db.seal_upload(
                                root,
                                &id,
                                &nonce,
                                &data,
                                Some(content),
                            )?));
                        }
                        // Let the same quarantine and retry path as a pull
                        // handle unreadable versions.
                        db.db
                            .execute("UPDATE versions SET stale=1 WHERE id=?", [&id])?;
                        db.receive(root, change)?;
                        Ok(None)
                    })?;
                    let Some(upload) = upload else { continue };
                    upload
                }
            };
            let proof = upload
                .cipher
                .is_none()
                .then(|| deletion_proof(root, &upload.id, &upload.nonce));
            let accepted = match self.client.push(
                &upload.id,
                &upload.nonce,
                upload.body(proof.as_deref()),
                upload.retention,
                upload.expected.as_deref(),
            )? {
                Push::MissingContent => {
                    self.host.store(|db| {
                        db.db.execute(
                            "UPDATE versions SET content=NULL WHERE id=? AND nonce=?",
                            params![upload.id, upload.expected],
                        )?;
                        if !db.has_clip(&upload.id)? {
                            db.db.execute(
                                "INSERT OR REPLACE INTO unapplied(id,nonce,cursor,reason,version,at)
                                 VALUES(?,?,0,'missing_blob',?,?)",
                                params![upload.id, upload.expected, env!("CARGO_PKG_VERSION"), now()],
                            )?;
                        }
                        Ok(())
                    })?;
                    continue;
                }
                Push::Accepted => true,
                Push::Rejected => false,
                // A deletion that was replaced by a later one still deleted.
                Push::Superseded(_) if upload.cipher.is_none() => true,
                // Apply the current version again before anything else.
                Push::Superseded(current) => {
                    self.host
                        .store(|db| db.finish_superseded(&upload, &current))?;
                    return Ok(true);
                }
                // Someone else wrote first: pull it, merge, then retry.
                Push::Conflict => {
                    let conflict = self
                        .host
                        .store(|db| db.conflict(&upload.id, &upload.nonce))?;
                    if conflict != Conflict::Stuck {
                        return Ok(true);
                    }
                    // This nonce is backed off. Let other operations pass.
                    continue;
                }
            };
            self.host
                .store(|db| db.finish_upload(root, &upload, accepted))?;
            progressed = true;
        }
        Ok(progressed || self.host.store(|db| Ok(db.next_pending()?.is_some()))?)
    }
}

/// The work a sync step does once it has read the stream.
#[derive(Clone, Copy)]
enum Phase {
    Retry,
    Receipts,
    Label,
    Upload,
}

const PHASES: [Phase; 4] = [Phase::Retry, Phase::Receipts, Phase::Label, Phase::Upload];

/// What one sync call may still start. Its first operation after a pull
/// always runs, so even a spent budget makes progress. Later ones start
/// only before the deadline.
struct Allowance {
    deadline: Instant,
    used: bool,
}

impl Allowance {
    fn new(budget: Duration) -> Self {
        Self {
            deadline: Instant::now() + budget,
            used: false,
        }
    }

    fn open(&self) -> bool {
        Instant::now() < self.deadline
    }

    /// Claim the next operation, or report that the call is out of time.
    fn claim(&mut self) -> bool {
        let granted = !self.used || self.open();
        self.used |= granted;
        granted
    }
}

#[derive(Default)]
struct Report {
    problems: Vec<Value>,
    server_time: Option<i64>,
    retry_after: Option<u64>,
    /// Damaged archive files rewritten from history.
    repaired: usize,
}

/// How far a gap has arrived, for a loading row in the history list. Live
/// versions arrive newest capture day first, so clips created up to the day
/// before the last one applied are still on their way, and some of that
/// day's may be too. Without a position nothing has arrived yet. Clips
/// without a capture date come last: `until` 0 puts the row after every
/// clip. Once only tombstones and deletions remain, no clip is missing but
/// the replacements set aside, the newest of them created at `waiting`.
fn loading(gap: Option<Gap>, waiting: Option<i64>) -> Option<Value> {
    let arriving = match gap.map(|gap| gap.before) {
        Some(None) => return Some(json!({})),
        Some(Some((transport::ENDED, _))) | None => None,
        Some(Some((rank, _))) => Some((rank - DAY).max(0)),
    };
    arriving.max(waiting).map(|until| json!({"until": until}))
}

#[cfg(test)]
mod tests;
