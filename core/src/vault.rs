//! Optional, device-bound outer layer for the local vault. The original
//! epoch-encrypted Curve25519 sealed box stays intact inside this envelope.
use super::*;
use aws_lc_rs::kem::{EncapsulationKey, ML_KEM_768};
use rusqlite::{Connection, OptionalExtension};

const MAGIC: &[u8] = b"Draupnir/ML-KEM-768/v1\0";
const HEADER: usize = MAGIC.len() + 1088; // FIPS 203 ML-KEM-768 ciphertext

fn pin(db: &Connection) -> Result<Option<String>> {
    Ok(db
        .query_row("SELECT v FROM settings WHERE k='public'", [], |r| r.get(0))
        .optional()?)
}

// Called only when the Mac has a database but no enclave representation.
// Never synthesize a replacement for an already bound database.
pub fn check_enrollment(q: &Value) -> Result<Value> {
    let (db, _) = Store::connect(q, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    let table = db
        .prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='settings'")?
        .exists([])?;
    if table && let Some(bound) = pin(&db)? {
        ensure!(
            !bound.starts_with("v1:"),
            "Secure Enclave key missing for this database. Restore the original Keychain on this Mac."
        );
        ensure!(bound == req(q, "publicKey")?, "vault public key changed");
    }
    Ok(json!({}))
}

// Pin both public keys together. A pre-upgrade binary compares this same
// setting with its bare Curve25519 key and refuses to write weaker entries.
pub fn bind(
    db: &Connection,
    public: Option<[u8; 32]>,
    kem: Option<&Value>,
) -> Result<Option<EncapsulationKey>> {
    let stored = pin(db)?;
    let Some(pk) = public else {
        ensure!(
            kem.is_none() && stored.is_none(),
            "vault public key missing"
        );
        return Ok(None);
    };
    let classical = b64(pk);
    let mut pin = classical.clone();
    let mut key = None;
    if let Some(value) = kem {
        let bytes = decode(value.as_str().context("missing ML-KEM public key")?)?;
        key = Some(
            EncapsulationKey::new(&ML_KEM_768, &bytes)
                .map_err(|_| anyhow::anyhow!("invalid ML-KEM public key"))?,
        );
        pin = format!("v1:{classical}:{}", b64(bytes));
    }
    if stored.as_ref() != Some(&pin) {
        ensure!(
            stored.is_none() || stored.as_ref() == Some(&classical),
            "vault public key changed or unavailable"
        );
        let bound = db.execute(
            "INSERT INTO settings VALUES('public',?1)
             ON CONFLICT(k) DO UPDATE SET v=?1 WHERE v=?2",
            params![pin, classical],
        )?;
        ensure!(bound == 1, "vault key binding failed");
    }
    Ok(key)
}

pub fn protect(pk: &EncapsulationKey, data: &[u8], id: &str) -> Result<Vec<u8>> {
    let (ciphertext, shared) = pk
        .encapsulate()
        .map_err(|_| anyhow::anyhow!("ML-KEM encapsulation failed"))?;
    let key = shared
        .as_ref()
        .try_into()
        .context("invalid ML-KEM key length")?;
    let mut boxed = Vec::with_capacity(HEADER + data.len() + 40);
    boxed.extend_from_slice(MAGIC);
    boxed.extend_from_slice(ciphertext.as_ref());
    ensure!(boxed.len() == HEADER, "invalid ML-KEM ciphertext length");
    boxed.extend(encrypt(key, data, &format!("draupnir/vault/v1/{id}"))?);
    Ok(boxed)
}

impl Store {
    pub fn vault_challenge(&self, id: &str) -> Result<Value> {
        let header: Vec<u8> = self.db.query_row(
            "SELECT substr(boxed,1,?) FROM vault WHERE id=? AND created>?",
            params![HEADER as i64, id, now() - 30 * DAY],
            |r| r.get(0),
        )?;
        if let Some(ciphertext) = header.strip_prefix(MAGIC) {
            ensure!(header.len() == HEADER, "truncated vault header");
            Ok(json!({"encapsulation": b64(ciphertext)}))
        } else {
            Ok(json!({}))
        }
    }
}

pub fn open(data: Vec<u8>, entry: Option<&[u8; 32]>, id: &str) -> Result<Vec<u8>> {
    if !data.starts_with(MAGIC) {
        ensure!(entry.is_none(), "vault format mismatch");
        return Ok(data);
    }
    let key = entry.context("Secure Enclave unlock required")?;
    decrypt(
        key,
        data.get(HEADER..).context("truncated vault header")?,
        &format!("draupnir/vault/v1/{id}"),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use aws_lc_rs::kem::{Ciphertext, DecapsulationKey};

    #[test]
    fn hybrid_access_upgrade_and_downgrade_protection() -> Result<()> {
        let temp = tempfile::tempdir()?;
        let pair = pair();
        let private = key(req(&pair, "privateKey")?)?;
        let mut options = json!({"db":temp.path().join("db"), "blobs":temp.path().join("images"),
            "device":"test", "key":b64([42;32]), "publicKey":pair["publicKey"]});
        let mut original = Store::open(&options)?;
        let status = json!({"op":"config","agent":"test"});
        assert_eq!(original.agent(&status)?["vaultMLKEM768"], false);
        let legacy = original.native("generate", &json!({}))?;
        let legacy_id = req(&legacy, "id")?;
        drop(original);
        check_enrollment(&options)?;
        let kem = DecapsulationKey::generate(&ML_KEM_768).unwrap();
        let public = kem.encapsulation_key().unwrap();
        options["vaultMLKEM768"] = json!(b64(public.key_bytes().unwrap().as_ref()));
        let mut db = Store::open(&options)?;
        assert!(
            db.vault_challenge(legacy_id)?
                .get("encapsulation")
                .is_none()
        );
        db.unlock_vault("reveal", legacy_id, &private, None)?;
        let generated = db.native("generate", &json!({"length":32}))?;
        let id = req(&generated, "id")?;
        let flagged = db.capture(
            &json!({"kind":"text","text":"password=synthetic","source":"test"}),
            Origin::Local,
        )?;
        let other = req(&flagged, "id")?;
        drop(db);
        let mut db = Store::open(&options)?;
        assert_eq!(db.agent(&status)?["vaultMLKEM768"], true);
        let challenge = |id| -> Result<_> {
            let ct = decode(req(&db.vault_challenge(id)?, "encapsulation")?)?;
            let shared = kem.decapsulate(Ciphertext::from(ct.as_slice())).unwrap();
            Ok(<[u8; 32]>::try_from(shared.as_ref())?)
        };
        let first = challenge(id)?;
        let second = challenge(other)?;
        assert_ne!(first, second);
        assert!(db.unlock_vault("reveal", id, &private, None).is_err());
        assert!(
            db.unlock_vault("reveal", id, &private, Some(&second))
                .is_err()
        );
        assert!(
            db.unlock_vault("reveal", id, &[0; 32], Some(&first))
                .is_err()
        );
        assert_eq!(
            db.unlock_vault("reveal", id, &private, Some(&first))?["item"]["text"]
                .as_str()
                .unwrap()
                .len(),
            32
        );
        assert!(
            db.unlock_vault("rescue", id, &private, Some(&first))
                .is_err()
        );
        assert!(!db.db.prepare("SELECT 1 FROM pending")?.exists([])?);
        db.unlock_vault("rescue", other, &private, Some(&second))?;
        assert!(db.vault_challenge(other).is_err());
        db.db.execute(
            "UPDATE vault SET boxed = substr(boxed,?1) WHERE id=?2",
            params![HEADER as i64 + 1, id],
        )?;
        assert!(db.unlock_vault("reveal", id, &private, None).is_err());
        drop(db);
        assert!(check_enrollment(&options).is_err());
        options["vaultMLKEM768"] = json!(b64([0; 1184]));
        assert!(Store::open(&options).is_err());
        options.as_object_mut().unwrap().remove("vaultMLKEM768");
        assert!(Store::open(&options).is_err());
        Ok(())
    }
}
