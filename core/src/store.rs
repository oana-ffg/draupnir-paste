use super::*;
use rand::{Rng, rngs::OsRng};
use rusqlite::{Connection, Row, params};
use std::fs;
use std::path::{Path, PathBuf};
use zeroize::Zeroizing;

pub(crate) struct Store {
    pub db: Connection,
    pub blobs: PathBuf,
    pub archive: Option<PathBuf>,
    pub key: Zeroizing<[u8; 32]>,
    pub public: Option<[u8; 32]>,
    pub kem: Option<aws_lc_rs::kem::EncapsulationKey>,
    pub device: String,
    pub slots: agent::Slots,
    pub grants: std::collections::HashMap<String, i64>,
}
pub fn dir(path: &str) -> Result<PathBuf> {
    let p = Path::new(path);
    ensure!(p.is_absolute(), "absolute directory required");
    if path.starts_with("/Volumes/") {
        ensure!(
            p.ancestors()
                .find(|p| p.parent() == Some(Path::new("/Volumes")))
                .is_some_and(Path::is_dir),
            "external drive offline"
        );
    }
    fs::create_dir_all(p)?;
    Ok(fs::canonicalize(p)?)
}
const FIELDS: &str =
    "id,kind,substr(text,1,512),device,source,created,pinned,label,agent,purpose,remote";
fn item(r: &Row) -> rusqlite::Result<Value> {
    Ok(
        json!({"id":r.get::<_,String>(0)?,"kind":r.get::<_,String>(1)?,"text":r.get::<_,String>(2)?,"device":r.get::<_,String>(3)?,"source":r.get::<_,String>(4)?,"created":r.get::<_,i64>(5)?,"pinned":r.get::<_,bool>(6)?,"label":r.get::<_,String>(7)?,"agent":r.get::<_,String>(8)?,"purpose":r.get::<_,String>(9)?,"remote":r.get::<_,bool>(10)?}),
    )
}
impl Store {
    pub(super) fn connect(
        q: &Value,
        flags: rusqlite::OpenFlags,
    ) -> Result<(Connection, Zeroizing<[u8; 32]>)> {
        let k = Zeroizing::new(key(req(q, "key")?)?);
        let path = Path::new(req(q, "db")?);
        ensure!(path.is_absolute(), "absolute database path required");
        if flags.contains(rusqlite::OpenFlags::SQLITE_OPEN_CREATE) {
            fs::create_dir_all(path.parent().context("missing parent")?)?;
        }
        let db = Connection::open_with_flags(path, flags)?;
        let hex = Zeroizing::new(k.iter().map(|b| format!("{b:02x}")).collect::<String>());
        let pragma = Zeroizing::new(format!("x'{}'", hex.as_str()));
        db.pragma_update(None, "key", pragma.as_str())?;
        let version: String = db.query_row("PRAGMA cipher_version", [], |r| r.get(0))?;
        ensure!(!version.is_empty(), "SQLCipher missing");
        Ok((db, k))
    }

    pub fn open(q: &Value) -> Result<Self> {
        let (mut db, k) = Self::connect(q, rusqlite::OpenFlags::default())?;
        migrate::apply(&mut db, Path::new(req(q, "db")?))?;
        let public = q["publicKey"].as_str().map(key).transpose()?;
        let kem = vault::bind(&db, public, q.get("vaultMLKEM768"))?;
        let (blobs, archive) = Self::storage_paths(&db, q)?;
        Ok(Self {
            db,
            blobs,
            archive,
            key: Zeroizing::new(blake3::derive_key(
                "Draupnir local attachment and archive v1",
                k.as_slice(),
            )),
            public,
            kem,
            device: req(q, "device")?.into(),
            slots: Default::default(),
            grants: Default::default(),
        })
    }
    pub fn list(&self, q: &Value) -> Result<Value> {
        let query = s(q, "query");
        let board = s(q, "board");
        let limit = q["limit"].as_i64().unwrap_or(50).clamp(1, 200);
        let offset = q["offset"].as_i64().unwrap_or_default().max(0);
        let filter = if query.chars().count() >= 3 {
            "rowid IN (SELECT rowid FROM search WHERE search MATCH ?2)"
        } else {
            "(?2='' OR instr(lower(text||ocr||label||purpose),lower(?2))>0)"
        };
        let term = if query.chars().count() >= 3 {
            format!("\"{}\"", query.replace('"', "\"\""))
        } else {
            query.into()
        };
        let sql = format!(
            "SELECT {FIELDS} FROM clips WHERE CASE ?1 WHEN '' THEN 1 WHEN 'all' THEN 1 WHEN 'pinned' THEN pinned WHEN 'staged' THEN agent!='' ELSE label=?1 END AND {filter} ORDER BY created DESC,rowid DESC LIMIT ?3 OFFSET ?4"
        );
        let items = self
            .db
            .prepare(&sql)?
            .query_map(params![board, term, limit, offset], item)?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        Ok(json!({"items":items}))
    }
    pub fn metadata(&self, id: &str) -> Result<(Value, bool)> {
        Ok(self.db.query_row(
            &format!("SELECT {FIELDS},text,ocr,blob FROM clips WHERE id=?"),
            [id],
            |r| {
                let mut value = item(r)?;
                value["text"] = json!(r.get::<_, String>(11)?);
                value["ocr"] = json!(r.get::<_, String>(12)?);
                Ok((value, r.get::<_, bool>(13)?))
            },
        )?)
    }
    pub fn full(&self, id: &str) -> Result<Value> {
        let (mut value, blob) = self.metadata(id)?;
        if blob {
            value["data"] = json!(b64(decrypt(
                &self.key,
                &fs::read(self.blobs.join(id))?,
                id
            )?));
        }
        Ok(value)
    }
    pub fn capture(&mut self, q: &Value, origin: Origin) -> Result<Value> {
        let import = s(q, "importId");
        if !import.is_empty()
            && self
                .db
                .prepare("SELECT 1 FROM imports WHERE origin=?")?
                .exists([import])?
        {
            return Ok(json!({"ignored":true,"sensitive":false}));
        }
        let kind = req(q, "kind")?;
        let text = s(q, "text");
        let ocr = s(q, "ocr");
        let source = req(q, "source")?;
        let data = decode(s(q, "data"))?;
        let image = matches!(kind, "png" | "webp");
        ensure!(
            matches!(kind, "text" | "file" | "url" | "color" | "html" | "rtf") || image,
            "unknown format"
        );
        ensure!(
            (!text.is_empty() || !data.is_empty())
                && data.len() <= 25 * 1024 * 1024
                && text.len() + ocr.len() <= 1024 * 1024,
            "empty or oversized clip"
        );
        ensure!(!image || !data.is_empty(), "missing image");
        ensure!(
            data.is_empty() || image || matches!(kind, "html" | "rtf"),
            "unexpected binary content"
        );
        let remote = origin == Origin::Remote;
        let id = if remote {
            uuid::Uuid::parse_str(req(q, "id")?)?.to_string()
        } else {
            uuid::Uuid::new_v4().to_string()
        };
        let created = if remote || !import.is_empty() {
            q["created"].as_i64().unwrap_or_else(now).min(now())
        } else {
            now()
        };
        let flagged = origin == Origin::Local
            && policy::classify(text)
                .max(policy::classify(ocr))
                .max(if image {
                    policy::Class::Ordinary
                } else {
                    policy::classify_markup(&String::from_utf8_lossy(&data))
                })
                == policy::Class::Secret;
        let mut result = json!({"id":id,"sensitive":flagged});
        if flagged {
            if self.public.is_none() {
                return Ok(json!({"ignored":true,"sensitive":true}));
            }
            if created <= now() - 30 * DAY {
                return Ok(json!({"ignored":true,"sensitive":true}));
            }
            self.deposit_import(
                &id,
                created,
                source,
                kind,
                &json!({"kind":kind,"text":text,"ocr":ocr,"data":s(q,"data"),"source":source}),
                import,
            )?;
        } else {
            let device = if remote {
                req(q, "device")?
            } else {
                self.device.as_str()
            };
            let visible = !q["remote"].as_bool().unwrap_or(false)
                && !remote
                && matches!(kind, "text" | "url" | "color")
                && import.is_empty();
            let syncable = kind != "file";
            let label = s(q, "label");
            let pinned = q["pinned"].as_bool().unwrap_or(false);
            if !data.is_empty() {
                archive::stage(
                    &self.db,
                    &self.blobs.join(&id),
                    &[&encrypt(&self.key, &data, &id)?],
                )?;
            }
            let tx = self.db.transaction()?;
            tx.execute("INSERT INTO clips(id,kind,text,ocr,created,source,device,remote,pinned,label,agent,purpose,visible,syncable,hoardable,blob) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",params![id,kind,text,ocr,created,source,device,remote,pinned,label,s(q,"agent"),s(q,"purpose"),visible,syncable,syncable,!data.is_empty()])?;
            if !data.is_empty() {
                archive::retain(&tx, &self.blobs.join(&id))?;
            }
            if !import.is_empty() {
                tx.execute("INSERT INTO imports VALUES(?,?)", params![import, id])?;
            }
            if !remote && syncable {
                queue(&tx, &id, "put")?;
            }
            tx.commit()?;
            result["ignored"] = json!(false);
        }
        Ok(result)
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
        let public = self.public.context("vault unavailable")?;
        let epoch = created / DAY;
        let tx = self.db.transaction()?;
        tx.execute(
            "INSERT OR IGNORE INTO epochs VALUES(?,?)",
            params![epoch, OsRng.r#gen::<[u8; 32]>().as_slice()],
        )?;
        let k: [u8; 32] = tx.query_row("SELECT key FROM epochs WHERE epoch=?", [epoch], |r| {
            r.get(0)
        })?;
        let boxed = encrypt(
            &k,
            &seal(public, &Zeroizing::new(serde_json::to_vec(item)?))?,
            id,
        )?;
        let boxed = match &self.kem {
            Some(pk) => vault::protect(pk, &boxed, id)?,
            None => boxed,
        };
        tx.execute(
            "INSERT INTO vault VALUES(?,?,?,?,?,?)",
            params![id, created, source, kind, boxed, epoch],
        )?;
        if !import.is_empty() {
            tx.execute("INSERT INTO imports VALUES(?,?)", params![import, id])?;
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
        ensure!(
            matches!(op, "vault" | "reveal" | "rescue"),
            "invalid vault operation"
        );
        let secret = crypto_box::SecretKey::from(*private);
        ensure!(
            Some(*secret.public_key().as_bytes()) == self.public,
            "vault key rejected"
        );
        if op == "vault" {
            let items=self.db.prepare("SELECT id,created,source,kind FROM vault WHERE created>? ORDER BY created DESC,rowid DESC")?.query_map([now()-30*DAY],|r|Ok(json!({"id":r.get::<_,String>(0)?,"created":r.get::<_,i64>(1)?,"source":r.get::<_,String>(2)?,"kind":r.get::<_,String>(3)?})))?.collect::<rusqlite::Result<Vec<_>>>()?;
            return Ok(json!({"items":items}));
        }
        let (k, data, kind): ([u8; 32], Vec<u8>, String) = self.db.query_row(
            "SELECT key,boxed,kind FROM vault JOIN epochs USING(epoch) WHERE id=? AND created>?",
            params![id, now() - 30 * DAY],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        )?;
        let boxed = vault::open(data, entry, id)?;
        let value: Value = serde_json::from_slice(&unseal(&secret, &decrypt(&k, &boxed, id)?)?)?;
        if op == "reveal" {
            let mut response = json!({});
            response["item"] = value;
            return Ok(response);
        }
        ensure!(
            kind != "password",
            "generated passwords cannot be declassified"
        );
        let result = self.capture(&value, Origin::Rescue)?;
        self.db.execute("DELETE FROM vault WHERE id=?", [id])?;
        Ok(result)
    }
}
pub fn queue(db: &Connection, id: &str, op: &str) -> Result<()> {
    db.execute(
        "INSERT OR REPLACE INTO pending VALUES(?,?,?)",
        params![id, op, uuid::Uuid::new_v4().to_string()],
    )?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sealed_ingestion_import_and_generated_password() -> Result<()> {
        let (_t, mut db) = test_store();
        let keys = pair();
        db.public = Some(key(req(&keys, "publicKey")?)?);
        let q = json!({"kind":"text","source":"editor","text":"PASSWORD=synthetic","importId":"source1"});
        let flagged = db.capture(&q, Origin::Local)?;
        assert_eq!(flagged["sensitive"], true);
        assert_eq!(db.capture(&q, Origin::Local)?["ignored"], true);
        assert_eq!(db.list(&json!({}))?["items"], json!([]));
        assert!(!db.db.prepare("SELECT 1 FROM pending")?.exists([])?);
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
        assert!(db.vault("rescue", &access).is_err());
        assert!(db.vault("vault", &pair()).is_err());
        let rescued = db.vault(
            "rescue",
            &json!({"privateKey":keys["privateKey"],"id":flagged["id"]}),
        )?;
        assert_eq!(db.full(req(&rescued, "id")?)?["text"], q["text"]);
        Ok(())
    }
    #[test]
    fn encrypted_file_and_idempotent_import() -> Result<()> {
        let (t, mut db) = test_store();
        let q = json!({"kind":"text","text":"synthetic private history","source":"editor","importId":"source2"});
        let result = db.capture(&q, Origin::Local)?;
        db.delete(req(&result, "id")?, true)?;
        assert_eq!(db.capture(&q, Origin::Local)?["ignored"], true);
        drop(db);
        let bytes = fs::read(t.path().join("db"))?;
        assert!(!bytes.starts_with(b"SQLite format"));
        assert!(Store::open(&json!({"db":t.path().join("db"),"blobs":t.path().join("blobs"),"device":"test","key":b64([43;32])})).is_err());
        Ok(())
    }
}
