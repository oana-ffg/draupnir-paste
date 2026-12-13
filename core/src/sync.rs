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
impl Store {
    fn may_expire(&self, id: &str) -> Result<bool> {
        let days = self.days()?;
        Ok(days>0 && self.db.prepare("SELECT 1 FROM clips WHERE id=? AND created<=? AND grace<=? AND NOT pinned AND label=''")?
            .exists(params![id,now()-days*DAY,now()])?)
    }
    fn expire_if_due(&mut self, id: &str) -> Result<()> {
        // A server can withhold history, but cannot authorize local destruction.
        if self.may_expire(id)? {
            if self.archive.is_some() {
                self.archive_one(id)?;
            }
            self.delete_remote(id, false)?;
        }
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
                    self.expire_if_due(&id)?;
                } else {
                    ensure!(
                        proof.as_deref() == Some(&deletion_proof(root, &id, &nonce)),
                        "invalid deletion authentication"
                    );
                    self.delete_remote(&id, true)?;
                }
                self.db.execute("DELETE FROM versions WHERE id=?", [&id])?;
                self.db.execute("DELETE FROM pending WHERE id=?", [&id])?;
            }
            return Ok(());
        };
        let raw = decrypt(root, &cipher, &aad(&id, &nonce, expires))?;
        drop(cipher);
        let data: Value = serde_json::from_slice(&raw).context("invalid encrypted clip")?;
        drop(raw);
        let pending: Option<String> = self
            .db
            .query_row("SELECT op FROM pending WHERE id=?", [&id], |r| r.get(0))
            .optional()?;
        // A retention-only write must preserve a concurrent pin/label change.
        if pending.is_none() || pending.as_deref() == Some("retime") {
            if id == POLICY {
                self.set_days(data["days"].as_i64().context("missing policy")?, false)?;
            } else {
                ensure!(
                    s(&data, "id") == id && s(&data, "kind") != "file",
                    "invalid remote capture"
                );
                if !self
                    .db
                    .prepare("SELECT 1 FROM clips WHERE id=?")?
                    .exists([&id])?
                {
                    self.capture(&data, Origin::Remote)?;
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
            let gone = db
                .db
                .prepare("SELECT id FROM versions WHERE stale")?
                .query_map([], |r| r.get::<_, String>(0))?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            for id in gone {
                if id != POLICY {
                    db.expire_if_due(&id)?;
                }
            }
            db.db.execute("DELETE FROM versions WHERE stale", [])?;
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
        with_store(|db| {
            if !accepted && upload.id != POLICY {
                db.expire_if_due(&upload.id)?;
            }
            db.db.execute(
                "DELETE FROM pending WHERE id=? AND nonce=?",
                params![upload.id, upload.nonce],
            )?;
            Ok(())
        })?;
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
