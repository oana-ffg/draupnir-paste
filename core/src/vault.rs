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
        check(
            !bound.starts_with("v1:"),
            "vault_unavailable",
            "Secure Enclave key missing for this database. Restore the original Keychain on this Mac.",
        )?;
        check(
            bound == req(q, "publicKey")?,
            "vault_unavailable",
            "The Sensitive Vault was created with a different key.",
        )?;
    }
    Ok(json!({}))
}

// Pin both public keys together. A pre-upgrade binary compares this same
// setting with its bare Curve25519 key and refuses to write weaker entries.
// A failure leaves the vault unavailable: no entry can be written with keys
// weaker than, or different from, the pinned ones.
pub fn bind(
    db: &Connection,
    public: Option<[u8; 32]>,
    kem: Option<&Value>,
) -> Result<Option<EncapsulationKey>> {
    let stored = pin(db)?;
    let Some(pk) = public else {
        check(
            kem.is_none() && stored.is_none(),
            "vault_unavailable",
            "The Sensitive Vault key is missing on this device.",
        )?;
        return Ok(None);
    };
    let classical = b64(pk);
    let mut pin = classical.clone();
    let mut key = None;
    if let Some(value) = kem {
        let bytes = decode(
            value
                .as_str()
                .ok_or_else(|| coded("invalid", "missing ML-KEM public key"))?,
        )?;
        key = Some(
            EncapsulationKey::new(&ML_KEM_768, &bytes)
                .map_err(|_| coded("invalid", "invalid ML-KEM public key"))?,
        );
        pin = format!("v1:{classical}:{}", b64(bytes));
    }
    match stored.as_deref() {
        Some(bound) if bound == pin => {}
        None => {
            db.execute("INSERT INTO settings VALUES('public',?)", [&pin])?;
        }
        Some(bound) if bound == classical => {
            // Upgrade the pin; the condition keeps a concurrent writer's pin.
            let upgraded = db.execute(
                "UPDATE settings SET v=?1 WHERE k='public' AND v=?2",
                params![pin, classical],
            )?;
            check(
                upgraded == 1,
                "vault_unavailable",
                "vault key binding failed",
            )?;
        }
        Some(bound) if bound.starts_with(&format!("v1:{classical}:")) => {
            return Err(coded(
                "vault_unavailable",
                if kem.is_none() {
                    "The Sensitive Vault needs this Mac's Secure Enclave key, which is unavailable."
                } else {
                    "The Sensitive Vault's Secure Enclave key changed."
                },
            ));
        }
        Some(_) => {
            return Err(coded(
                "vault_unavailable",
                "The Sensitive Vault was created with a different key.",
            ));
        }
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
        self.vault_ready()?;
        let header: Vec<u8> = store::found(
            self.db.query_row(
                "SELECT substr(boxed,1,?) FROM vault WHERE id=? AND created>?",
                params![HEADER as i64, id, now() - store::VAULT_DAYS * DAY],
                |r| r.get(0),
            ),
            "vault entry",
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
        check(entry.is_none(), "invalid", "vault format mismatch")?;
        return Ok(data);
    }
    let key = entry.ok_or_else(|| coded("unauthorized", "Secure Enclave unlock required"))?;
    decrypt(
        key,
        data.get(HEADER..).context("truncated vault header")?,
        &format!("draupnir/vault/v1/{id}"),
    )
    .map_err(|_| coded("unauthorized", "Secure Enclave key rejected"))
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
        let (mut original, opened) = Store::open(&options)?;
        assert_eq!(opened, json!({"vault":"ready"}));
        let status = || agent::request(json!({"op":"config","agent":"test"}));
        assert_eq!(original.agent(&status())?["vaultMLKEM768"], false);
        let legacy = original.native("generate", &json!({}))?;
        let legacy_id = req(&legacy, "id")?;
        drop(original);
        check_enrollment(&options)?;
        let kem = DecapsulationKey::generate(&ML_KEM_768).unwrap();
        let public = kem.encapsulation_key().unwrap();
        options["vaultMLKEM768"] = json!(b64(public.key_bytes().unwrap().as_ref()));
        let (mut db, _) = Store::open(&options)?;
        assert!(
            db.vault_challenge(legacy_id)?
                .get("encapsulation")
                .is_none()
        );
        db.unlock_vault("reveal", legacy_id, &private, None)?;
        let generated = db.native("generate", &json!({"length":32}))?;
        let id = req(&generated, "id")?;
        let flagged = db.capture(
            &json!({"kind":"text","text":TEST_SECRET,"source":"test"}),
            Origin::Native,
        )?;
        assert_eq!(flagged["class"], "secret");
        let other = req(&flagged, "id")?;
        drop(db);
        let (mut db, _) = Store::open(&options)?;
        assert_eq!(db.agent(&status())?["vaultMLKEM768"], true);
        let challenge = |id| -> Result<_> {
            let ct = decode(req(&db.vault_challenge(id)?, "encapsulation")?)?;
            let shared = kem.decapsulate(Ciphertext::from(ct.as_slice())).unwrap();
            Ok(<[u8; 32]>::try_from(shared.as_ref())?)
        };
        let first = challenge(id)?;
        let second = challenge(other)?;
        assert_ne!(first, second);
        let refused = |result: Result<Value>| code_of(&result.unwrap_err());
        assert_eq!(
            refused(db.unlock_vault("reveal", id, &private, None)),
            "unauthorized"
        );
        assert_eq!(
            refused(db.unlock_vault("reveal", id, &private, Some(&second))),
            "unauthorized"
        );
        assert_eq!(
            refused(db.unlock_vault("reveal", id, &[0; 32], Some(&first))),
            "unauthorized"
        );
        assert_eq!(
            db.unlock_vault("reveal", id, &private, Some(&first))?["item"]["text"]
                .as_str()
                .unwrap()
                .len(),
            32
        );
        assert_eq!(
            refused(db.unlock_vault("rescue", id, &private, Some(&first))),
            "refused"
        );
        assert!(!db.db.prepare("SELECT 1 FROM pending")?.exists([])?);
        db.unlock_vault("rescue", other, &private, Some(&second))?;
        assert_eq!(
            code_of(&db.vault_challenge(other).unwrap_err()),
            "not_found"
        );
        db.db.execute(
            "UPDATE vault SET boxed = substr(boxed,?1) WHERE id=?2",
            params![HEADER as i64 + 1, id],
        )?;
        assert!(db.unlock_vault("reveal", id, &private, None).is_err());
        drop(db);
        assert!(check_enrollment(&options).is_err());
        // A different or missing enclave key never blocks history. The vault
        // stays shut, so nothing is ever written to it with weaker keys.
        let mut other_kem = options.clone();
        other_kem["vaultMLKEM768"] = json!(b64(DecapsulationKey::generate(&ML_KEM_768)
            .unwrap()
            .encapsulation_key()
            .unwrap()
            .key_bytes()
            .unwrap()
            .as_ref()));
        options.as_object_mut().unwrap().remove("vaultMLKEM768");
        for options in [other_kem, options] {
            let (mut db, opened) = Store::open(&options)?;
            assert_eq!(opened["vault"], "unavailable");
            assert!(opened["vaultReason"].is_string());
            let pin: String =
                db.db
                    .query_row("SELECT v FROM settings WHERE k='public'", [], |r| r.get(0))?;
            assert!(pin.starts_with("v1:"));
            let kept = db.capture(
                &json!({"kind":"text","text":TEST_SECRET,"source":"test"}),
                Origin::Native,
            )?;
            assert_eq!(kept["class"], "private");
            assert_eq!(db.full(req(&kept, "id")?)?["private"], true);
            assert_eq!(
                code_of(&db.native("generate", &json!({})).unwrap_err()),
                "vault_unavailable"
            );
            assert_eq!(
                refused(db.unlock_vault("vault", "", &private, None)),
                "vault_unavailable"
            );
            assert_eq!(
                code_of(&db.vault_challenge(legacy_id).unwrap_err()),
                "vault_unavailable"
            );
        }
        Ok(())
    }

    #[test]
    fn a_device_without_a_vault_opens_and_keeps_secrets_private() -> Result<()> {
        let temp = tempfile::tempdir()?;
        let options = json!({"db":temp.path().join("db"), "blobs":temp.path().join("images"),
            "device":"phone", "key":b64([42;32])});
        let (mut db, opened) = Store::open(&options)?;
        assert_eq!(opened["vault"], "unavailable");
        assert!(opened["vaultReason"].is_string());
        let kept = db.capture(
            &json!({"kind":"text","text":TEST_SECRET,"source":"Share"}),
            Origin::Native,
        )?;
        assert_eq!(kept["class"], "private");
        assert_eq!(db.vault_summary()?, json!({"count":0}));
        Ok(())
    }
}
