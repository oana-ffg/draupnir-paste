//! Network waits never hold the history mutex. Pending nonces protect edits
//! made while a page or an attachment is in flight.
use super::*;
use rusqlite::OptionalExtension;
use serde::{Deserialize, Serialize};
use transport::{Change, Client};
use uuid::Uuid;
const POLICY: &str = "00000000-0000-4000-8000-000000000001";
static SYNC: Mutex<()> = Mutex::new(());
#[derive(Deserialize, Serialize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Config {
    url: String,
    root: String,
    token: String,
    #[serde(rename = "deviceId")]
    device: String,
}
impl Config {
    fn new(url: String, root: String) -> Self {
        Self {
            url,
            root,
            token: b64(OsRng.r#gen::<[u8; 32]>()),
            device: Uuid::new_v4().to_string(),
        }
    }
    fn export(&self) -> Result<Value> {
        Ok(json!({"config":serde_json::to_string(self)?,"deviceId":self.device}))
    }
    fn client(&self) -> Result<Client> {
        Client::new(&self.url, &self.token, &self.device)
    }
}
struct Upload {
    id: String,
    nonce: String,
    cipher: Option<Vec<u8>>,
    expected: Option<String>,
    expires: i64,
}
fn aad(id: &str, nonce: &str, expires: i64) -> String {
    format!("draupnir/v1/{id}/{nonce}/{expires}")
}
fn deletion_proof(root: &[u8; 32], id: &str, nonce: &str) -> String {
    b64(blake3::keyed_hash(root, format!("draupnir/delete/v1/{id}/{nonce}").as_bytes()).as_bytes())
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

fn validate_clip(data: &Value, id: &str, expires: i64) -> Result<()> {
    let label = data["label"].as_str().context("missing label")?;
    let pinned = data["pinned"].as_bool().context("missing pin state")?;
    ensure!(
        s(data, "id") == id
            && matches!(
                s(data, "kind"),
                "text" | "url" | "color" | "html" | "rtf" | "png" | "webp"
            )
            && data.get("importId").is_none()
            && data.get("data").is_none_or(Value::is_string)
            && ["text", "ocr", "purpose", "agent"]
                .iter()
                .all(|key| data[key].is_string())
            && !s(data, "source").is_empty()
            && !s(data, "device").is_empty()
            && ["created", "grace"].iter().all(|key| data[key]
                .as_i64()
                .is_some_and(|v| (0..=253402300799).contains(&v)))
            && label.len() <= 128
            && policy::classify(label) != policy::Class::Secret
            && (expires == 0 || (!pinned && label.is_empty())),
        "invalid remote capture"
    );
    Ok(())
}

impl Store {
    fn may_expire(&self, id: &str) -> Result<bool> {
        let days = self.days()?;
        Ok(days>0 && self.db.prepare("SELECT 1 FROM clips WHERE id=? AND created<=? AND grace<=? AND NOT pinned AND label=''")?
            .exists(params![id,now()-days*DAY,now()])?)
    }
    fn has_clip(&self, id: &str) -> Result<bool> {
        Ok(self
            .db
            .prepare("SELECT 1 FROM clips WHERE id=?")?
            .exists([id])?)
    }

    fn reissue_pin(&mut self, root: &[u8; 32], id: &str, blob: bool) -> Result<()> {
        let new_id = replacement_id(root, id);
        let exists = self.has_clip(&new_id)?;
        let dest = self.blobs.join(&new_id);
        let source = self.blobs.join(id);
        if blob {
            let bytes = decrypt(&self.key, &std::fs::read(&source)?, id)?;
            if exists {
                ensure!(
                    bytes == decrypt(&self.key, &std::fs::read(&dest)?, &new_id)?,
                    "replacement attachment mismatch"
                );
            } else {
                archive::stage(&self.db, &dest, &[&encrypt(&self.key, &bytes, &new_id)?])?;
            }
        }
        let tx = self.db.transaction()?;
        if exists {
            // A full snapshot can deliver a peer's reissue before the old
            // version is found missing. Merge only the local metadata edit.
            ensure!(
                tx.execute(
                    "UPDATE clips AS dest SET (pinned,label,grace)=
             (SELECT pinned,label,grace FROM clips WHERE id=?1)
             WHERE dest.id=?2 AND EXISTS(SELECT 1 FROM clips src WHERE src.id=?1
               AND (src.kind,src.text,src.ocr,src.blob)=(dest.kind,dest.text,dest.ocr,dest.blob))",
                    params![id, new_id]
                )? == 1,
                "replacement content mismatch"
            );
            tx.execute("DELETE FROM clips WHERE id=?", [id])?;
        } else {
            tx.execute("UPDATE clips SET id=? WHERE id=?", params![new_id, id])?;
        }
        if blob {
            archive::retain(&tx, &dest)?;
            archive::defer(&tx, &source)?;
        }
        tx.execute("UPDATE imports SET id=? WHERE id=?", params![new_id, id])?;
        tx.execute("DELETE FROM versions WHERE id=?", [id])?;
        tx.execute("DELETE FROM pending WHERE id=?", [id])?;
        queue(&tx, &new_id, "put")?;
        tx.commit()?;
        self.grants.remove(id);
        Ok(())
    }

    fn retired(&mut self, root: &[u8; 32], id: &str) -> Result<()> {
        // Only a pending user edit authorizes republishing on a fresh ID.
        let protected = self
            .db
            .query_row(
                "SELECT blob FROM clips JOIN pending USING(id)
            WHERE id=? AND syncable AND op='put' AND (pinned OR label!='')",
                [id],
                |r| r.get::<_, bool>(0),
            )
            .optional()?;
        if let Some(blob) = protected {
            return self.reissue_pin(root, id, blob);
        }
        // An expiry or missing server row never authorizes purging the hoard.
        if self.may_expire(id)? {
            if self.archive.is_some() {
                self.archive_one(id)?;
            }
            self.delete_remote(id, false)?;
        }
        self.db.execute("DELETE FROM versions WHERE id=?", [id])?;
        Ok(())
    }

    fn finish_snapshot(&mut self, root: &[u8; 32]) -> Result<()> {
        let gone = self
            .db
            .prepare("SELECT id FROM versions WHERE stale")?
            .query_map([], |r| r.get::<_, String>(0))?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        for id in gone {
            if id != POLICY {
                self.retired(root, &id)?;
            }
        }
        self.db.execute("DELETE FROM versions WHERE stale", [])?;
        Ok(())
    }

    fn finish_upload(&mut self, root: &[u8; 32], upload: &Upload, accepted: bool) -> Result<()> {
        if !accepted && upload.id != POLICY {
            self.retired(root, &upload.id)?;
        }
        self.db.execute(
            "DELETE FROM pending WHERE id=? AND nonce=?",
            params![upload.id, upload.nonce],
        )?;
        Ok(())
    }

    pub fn days(&self) -> Result<i64> {
        Ok(self
            .db
            .query_row("SELECT v FROM settings WHERE k='days'", [], |r| {
                r.get::<_, String>(0)
            })?
            .parse()?)
    }
    pub fn set_days(&mut self, days: i64, local: bool) -> Result<()> {
        ensure!((0..=36500).contains(&days), "invalid retention policy");
        let tx = self.db.transaction()?;
        tx.execute("UPDATE settings SET v=? WHERE k='days'", [days.to_string()])?;
        if local {
            queue(&tx, POLICY, "put")?;
            let ids = tx
                .prepare("SELECT id FROM clips WHERE syncable AND NOT pinned AND label=''")?
                .query_map([], |r| r.get::<_, String>(0))?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            for id in ids {
                if !tx
                    .prepare("SELECT 1 FROM pending WHERE id=?")?
                    .exists([&id])?
                {
                    queue(&tx, &id, "retime")?;
                }
            }
        }
        tx.commit()?;
        Ok(())
    }
    fn cursor(&self) -> Result<i64> {
        Ok(self
            .db
            .query_row("SELECT v FROM settings WHERE k='cursor'", [], |r| {
                r.get::<_, String>(0)
            })?
            .parse()?)
    }
    fn account(&self, config: &Config, root: &[u8; 32]) -> Result<String> {
        let fingerprint = blake3::keyed_hash(root, config.url.as_bytes())
            .to_hex()
            .to_string();
        let account = self
            .db
            .query_row("SELECT v FROM settings WHERE k='account'", [], |r| {
                r.get::<_, String>(0)
            })
            .optional()?;
        ensure!(
            account.is_none_or(|a| a == fingerprint),
            "different sync account, use a separate profile"
        );
        Ok(fingerprint)
    }
    fn next_upload(&self, root: &[u8; 32]) -> Result<Option<Upload>> {
        let row = self
            .db
            .query_row(
                "SELECT p.id,p.nonce,p.op FROM pending p LEFT JOIN clips c USING(id)
                 ORDER BY p.op='delete' DESC,coalesce(c.blob,0),p.rowid LIMIT 1",
                [],
                |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, String>(1)?,
                        r.get::<_, String>(2)?,
                    ))
                },
            )
            .optional()?;
        let Some((id, nonce, op)) = row else {
            return Ok(None);
        };
        let mut expires = 0;
        let cipher = if op == "delete" {
            None
        } else {
            let payload = if id == POLICY {
                json!({"days":self.days()?})
            } else {
                let mut value = self.full(&id)?;
                let days = self.days()?;
                let grace: i64 =
                    self.db
                        .query_row("SELECT grace FROM clips WHERE id=?", [&id], |r| r.get(0))?;
                value["grace"] = json!(grace);
                if days != 0 && value["pinned"] == false && s(&value, "label").is_empty() {
                    expires = (value["created"].as_i64().context("missing date")? + days * DAY)
                        .max(grace);
                }
                value
            };
            Some(encrypt(
                root,
                &serde_json::to_vec(&payload)?,
                &aad(&id, &nonce, expires),
            )?)
        };
        let expected = self
            .db
            .query_row("SELECT nonce FROM versions WHERE id=?", [&id], |r| r.get(0))
            .optional()?;
        Ok(Some(Upload {
            expected,
            id,
            nonce,
            cipher,
            expires,
        }))
    }
    fn apply(&mut self, root: &[u8; 32], change: Change) -> Result<()> {
        let Change {
            id,
            nonce,
            cipher,
            expires,
            expired,
            proof,
            ..
        } = change;
        let Some(cipher) = cipher else {
            if id != POLICY {
                if expired {
                    self.retired(root, &id)?;
                } else {
                    ensure!(
                        proof.as_deref() == Some(&deletion_proof(root, &id, &nonce)),
                        "invalid deletion authentication"
                    );
                    // A replay for a retired ID cannot remove an archive-only item.
                    if self.has_clip(&id)? {
                        self.delete_remote(&id, true)?;
                    }
                    self.db.execute("DELETE FROM versions WHERE id=?", [&id])?;
                }
                self.db.execute("DELETE FROM pending WHERE id=?", [&id])?;
            }
            return Ok(());
        };
        let raw = decrypt(root, &cipher, &aad(&id, &nonce, expires))?;
        drop(cipher);
        let data: Value = serde_json::from_slice(&raw).context("invalid encrypted clip")?;
        drop(raw);
        if id != POLICY {
            validate_clip(&data, &id, expires)?;
            if !self.has_clip(&id)? && self.has_clip(&replacement_id(root, &id))? {
                return Ok(());
            }
        }
        let pending: Option<String> = self
            .db
            .query_row("SELECT op FROM pending WHERE id=?", [&id], |r| r.get(0))
            .optional()?;
        // A retention-only write must preserve a concurrent pin/label change.
        if pending.is_none() || pending.as_deref() == Some("retime") {
            if id == POLICY {
                self.set_days(data["days"].as_i64().context("missing policy")?, false)?;
            } else {
                if !self.has_clip(&id)? {
                    let result = self.capture(&data, Origin::Remote)?;
                    ensure!(
                        s(&result, "id") == id && result["ignored"] == false,
                        "remote capture was not stored"
                    );
                }
                self.db.execute(
                    "UPDATE clips SET pinned=?,label=?,grace=? WHERE id=?",
                    params![
                        data["pinned"].as_bool().unwrap_or(false),
                        s(&data, "label"),
                        data["grace"].as_i64().unwrap_or(0),
                        id
                    ],
                )?;
            }
        }
        self.db.execute("INSERT INTO versions(id,nonce) VALUES(?,?) ON CONFLICT(id) DO UPDATE SET stale=0,received=CASE WHEN nonce=excluded.nonce THEN received ELSE 0 END,nonce=excluded.nonce",params![id,nonce])?;
        Ok(())
    }
    fn receipt(&self) -> Result<Option<(String, String)>> {
        Ok(self.db.query_row("SELECT id,nonce FROM versions JOIN archives USING(id) WHERE received=0 AND NOT EXISTS (SELECT 1 FROM pending p WHERE p.id=versions.id) LIMIT 1",[],|r|Ok((r.get(0)?,r.get(1)?))).optional()?)
    }
}
pub fn run(op: &str, q: &Value) -> Result<Value> {
    let _guard = SYNC.try_lock().map_err(|_| anyhow::anyhow!("sync busy"))?;
    if op == "bootstrap" {
        let config = Config::new(
            req(q, "url")?.trim_end_matches('/').to_owned(),
            b64(OsRng.r#gen::<[u8; 32]>()),
        );
        config.client()?;
        let mut out = config.export()?;
        use sha2::Digest;
        out["digest"] = json!(b64(sha2::Sha256::digest(config.token.as_bytes())));
        return Ok(out);
    }
    let config: Config = serde_json::from_str(req(q, "config")?)
        .map_err(|_| anyhow::anyhow!("invalid pairing code"))?;
    let client = config.client()?;
    let root = zeroize::Zeroizing::new(key(&config.root)?);
    let fingerprint = with_store(|db| db.account(&config, &root))?;
    match op {
        "join" => {
            client.pull(0)?;
            return Ok(json!({"deviceId":config.device}));
        }
        "pair" => {
            let child = Config::new(config.url.clone(), config.root.clone());
            client.pair(&child.device, &child.token)?;
            return child.export();
        }
        "revoke" => {
            client.revoke(req(q, "deviceId")?)?;
            return Ok(json!({}));
        }
        _ => {}
    }
    let page = client.pull(with_store(|db| db.cursor())?)?;
    let mut result = json!({"more":true});
    if page.overdue {
        result["warning"] = json!(
            "Archive overdue. Reconnect archive storage before the 14-day grace period ends."
        );
    }
    let downloading = page.reset || !page.changes.is_empty();
    with_store(|db| {
        db.db.execute(
            "INSERT OR IGNORE INTO settings VALUES ('account',?)",
            [fingerprint],
        )?;
        if page.reset {
            db.db.execute("UPDATE versions SET stale=1", [])?;
        }
        for change in page.changes {
            ensure!(change.cursor > 0, "invalid cursor");
            db.apply(&root, change)?;
        }
        if !downloading {
            db.finish_snapshot(&root)?;
        }
        db.db.execute(
            "UPDATE settings SET v=? WHERE k='cursor'",
            [page.cursor.to_string()],
        )?;
        Ok(())
    })?;
    if downloading {
        return Ok(result);
    }
    for _ in 0..6 {
        if let Some((id, nonce)) = with_store(|db| db.receipt())? {
            client.receipt(&id, &nonce)?;
            with_store(|db| {
                db.db.execute(
                    "UPDATE versions SET received=1 WHERE id=? AND nonce=?",
                    params![id, nonce],
                )?;
                Ok(())
            })?;
            continue;
        }
        let Some(upload) = with_store(|db| db.next_upload(&root))? else {
            result["more"] = json!(false);
            break;
        };
        let proof = upload
            .cipher
            .is_none()
            .then(|| deletion_proof(&root, &upload.id, &upload.nonce));
        let accepted = client.push(
            &upload.id,
            &upload.nonce,
            upload.cipher.as_deref(),
            upload.expires,
            proof.as_deref(),
            upload.expected.as_deref(),
        )?;
        with_store(|db| db.finish_upload(&root, &upload, accepted))?;
    }
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn next(store: &Store, root: &[u8; 32]) -> Result<Change> {
        let u = store.next_upload(root)?.context("missing upload")?;
        let proof = u
            .cipher
            .is_none()
            .then(|| deletion_proof(root, &u.id, &u.nonce));
        Ok(Change {
            cursor: 1,
            id: u.id,
            nonce: u.nonce,
            cipher: u.cipher,
            expires: u.expires,
            expired: false,
            proof,
        })
    }
    #[test]
    fn encrypted_roundtrip_and_authenticated_deletion() -> Result<()> {
        let (_a, mut a) = test_store();
        let (_b, mut b) = test_store();
        let root = [4; 32];
        let id = a.capture(
            &json!({"kind":"text","text":"alpha","source":"editor"}),
            Origin::Local,
        )?["id"]
            .clone();
        assert!(b.apply(&[9; 32], next(&a, &root)?).is_err());
        b.apply(&root, next(&a, &root)?)?;
        assert_eq!(b.list(&json!({"query":"lph"}))?["items"][0]["remote"], true);
        assert_eq!(
            b.agent(&json!({"op":"history","agent":"reader"}))?["items"],
            json!([])
        );
        a.delete(id.as_str().unwrap(), true)?;
        let mut forged = next(&a, &root)?;
        forged.proof = None;
        assert!(b.apply(&root, forged).is_err());
        let mut early = next(&a, &root)?;
        early.expired = true;
        early.proof = None;
        b.apply(&root, early)?;
        assert_eq!(b.list(&json!({}))?["items"][0]["text"], "alpha");
        b.apply(&root, next(&a, &root)?)?;
        assert_eq!(b.list(&json!({}))?["items"], json!([]));
        Ok(())
    }
    fn tombstone(id: &str, expired: bool, root: &[u8; 32]) -> Change {
        let nonce = Uuid::new_v4().to_string();
        Change {
            cursor: 2,
            id: id.to_owned(),
            proof: (!expired).then(|| deletion_proof(root, id, &nonce)),
            nonce,
            cipher: None,
            expires: 0,
            expired,
        }
    }

    #[test]
    fn expired_offline_pin_is_rekeyed_once_and_old_archive_survives() -> Result<()> {
        let (tmp, mut db) = test_store();
        let root = [7; 32];
        db.paths(&json!({"blobs":db.blobs,"archive":tmp.path().join("archive")}))?;
        let image = b64(b"encrypted attachment");
        let capture = db.capture(
            &json!({"kind":"png","text":"old title","source":"app","data":image,"importId":"item"}),
            Origin::Local,
        )?;
        let id = req(&capture, "id")?;
        db.archive_one(id)?;
        db.native("edit", &json!({"id":id,"pinned":true,"label":""}))?;
        let new_id = replacement_id(&root, id);
        let source = db.blobs.join(id);
        let hidden = tmp.path().join("disconnected");
        std::fs::rename(&source, &hidden)?;
        assert!(db.apply(&root, tombstone(id, true, &root)).is_err());
        assert!(db.has_clip(id)?);
        std::fs::rename(&hidden, &source)?;
        db.apply(&root, tombstone(id, true, &root))?;
        db.apply(&root, tombstone(id, true, &root))?;
        db.apply(&root, tombstone(id, false, &root))?;
        db.maintain()?;
        assert!(!source.exists());
        assert_eq!(db.archive_search(&json!({}))?["items"][0]["id"], id);
        assert_eq!(db.full(&new_id)?["data"], image);
        assert_eq!(
            db.list(&json!({"query":"title"}))?["items"]
                .as_array()
                .unwrap()
                .len(),
            1
        );
        assert_eq!(
            db.db
                .query_row("SELECT id FROM imports WHERE origin='item'", [], |r| r
                    .get::<_, String>(
                    0
                ))?,
            new_id
        );
        let recovered = db.next_upload(&root)?.unwrap();
        assert_eq!(recovered.id, new_id);
        assert_eq!(recovered.expected, None);
        assert_eq!(recovered.expires, 0);
        db.finish_upload(&root, &recovered, true)?;
        assert!(db.next_upload(&root)?.is_none());
        Ok(())
    }

    #[test]
    fn stale_snapshot_and_rejected_push_converge_on_one_replacement() -> Result<()> {
        let (_left, mut left) = test_store();
        let (_right, mut right) = test_store();
        let root = [8; 32];
        let capture = left.capture(
            &json!({"kind":"png","text":"same","source":"app","data":b64(b"image")}),
            Origin::Local,
        )?;
        let id = req(&capture, "id")?;
        right.apply(&root, next(&left, &root)?)?;
        right.db.execute("UPDATE versions SET stale=1", [])?;
        for db in [&mut left, &mut right] {
            db.native("edit", &json!({"id":id,"pinned":false,"label":"Board"}))?;
        }
        let upload = left.next_upload(&root)?.unwrap();
        left.finish_upload(&root, &upload, false)?;
        left.finish_upload(&root, &upload, false)?;
        let elected = next(&left, &root)?;
        let new_id = elected.id.clone();
        let nonce = elected.nonce.clone();
        right.apply(&root, elected)?;
        right.finish_snapshot(&root)?;
        right.finish_snapshot(&root)?;
        let merged = right.next_upload(&root)?.unwrap();
        assert_eq!(merged.expected, Some(nonce));
        assert_eq!(merged.id, new_id);
        assert_eq!(merged.expires, 0);
        for db in [left, right] {
            assert_eq!(
                db.list(&json!({"board":"Board"}))?["items"]
                    .as_array()
                    .unwrap()
                    .len(),
                1
            );
            assert!(!db.has_clip(id)?);
            assert_eq!(db.full(&new_id)?["data"], b64(b"image"));
        }
        Ok(())
    }

    #[test]
    fn local_vault_items_never_enter_device_sync() -> Result<()> {
        let (_a, mut a) = test_store();
        let (_b, mut b) = test_store();
        let keys = pair();
        a.public = Some(key(req(&keys, "publicKey")?)?);
        let generated = a.native("generate", &json!({}))?;
        let flagged = a.capture(
            &json!({"kind":"text","text":"PASSWORD=synthetic","source":"app"}),
            Origin::Local,
        )?;
        assert_eq!(flagged["sensitive"], true);
        let local = json!({"privateKey": keys["privateKey"], "id": generated["id"]});
        assert_eq!(
            a.vault("vault", &local)?["items"].as_array().unwrap().len(),
            2
        );
        assert!(a.vault("rescue", &local).is_err());
        assert!(a.next_upload(&[1; 32])?.is_none());
        assert!(b.vault("vault", &local).is_err());
        assert!(!b.db.prepare("SELECT 1 FROM vault")?.exists([])?);
        Ok(())
    }

    #[test]
    fn rescued_ciphertext_is_idempotent_and_invalid_metadata_is_rejected() -> Result<()> {
        let (_a, mut a) = test_store();
        let (_b, mut b) = test_store();
        let root = [9; 32];
        let keys = pair();
        a.public = Some(key(req(&keys, "publicKey")?)?);
        let capture = a.capture(
            &json!({"kind":"text","text":"PASSWORD=synthetic","source":"app"}),
            Origin::Local,
        )?;
        assert_eq!(capture["sensitive"], true);
        let rescued = a.vault(
            "rescue",
            &json!({"id":capture["id"],"privateKey":keys["privateKey"]}),
        )?;
        let mut malformed = next(&a, &root)?;
        let mut data = a.full(&malformed.id)?;
        data["grace"] = json!(0);
        data["importId"] = json!("foreign");
        malformed.cipher = Some(encrypt(
            &root,
            &serde_json::to_vec(&data)?,
            &aad(&malformed.id, &malformed.nonce, malformed.expires),
        )?);
        assert!(b.apply(&root, malformed).is_err());
        assert!(!b.db.prepare("SELECT 1 FROM versions")?.exists([])?);
        b.apply(&root, next(&a, &root)?)?;
        b.apply(&root, next(&a, &root)?)?;
        assert_eq!(b.full(req(&rescued, "id")?)?["text"], "PASSWORD=synthetic");
        assert_eq!(b.list(&json!({}))?["items"].as_array().unwrap().len(), 1);
        assert!(!b.db.prepare("SELECT 1 FROM vault")?.exists([])?);
        assert_eq!(
            b.agent(&json!({"op":"history","agent":"reader"}))?["items"],
            json!([])
        );
        Ok(())
    }

    #[test]
    fn retiming_cannot_unpin_an_offline_edit() -> Result<()> {
        let (_a, mut a) = test_store();
        let (_b, mut b) = test_store();
        let root = [6; 32];
        let created = a.capture(
            &json!({"kind":"text","text":"retain me","source":"editor"}),
            Origin::Local,
        )?;
        b.apply(&root, next(&a, &root)?)?;
        b.set_days(10, true)?;
        a.native(
            "edit",
            &json!({"id":created["id"],"pinned":true,"label":"Board"}),
        )?;
        let change = next(&a, &root)?;
        let nonce = change.nonce.clone();
        b.apply(&root, change)?;
        b.db.execute("DELETE FROM pending WHERE id=?", [POLICY])?;
        let update = b.next_upload(&root)?.unwrap();
        assert_eq!(update.expected, Some(nonce));
        assert_eq!(update.expires, 0);
        assert_eq!(
            b.list(&json!({"board":"Board"}))?["items"][0]["pinned"],
            true
        );
        Ok(())
    }
}
