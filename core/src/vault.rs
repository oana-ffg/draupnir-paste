//! Optional, device-bound outer layer for the local vault. The original
//! epoch-encrypted Curve25519 sealed box stays intact inside this envelope.
use super::*;
use aws_lc_rs::kem::{EncapsulationKey, ML_KEM_768};
use rusqlite::{Connection, OptionalExtension};
use zeroize::Zeroizing;

const MAGIC: &[u8] = b"Draupnir/ML-KEM-768/v1\0";
const HEADER: usize = MAGIC.len() + 1088; // FIPS 203 ML-KEM-768 ciphertext

fn pin(db: &Connection) -> Result<Option<String>> {
    Ok(db
        .query_row("SELECT v FROM settings WHERE k='public'", [], |r| r.get(0))
        .optional()?)
}

fn existing_pin(q: &Value) -> Result<Option<String>> {
    let (db, _) = Store::connect(q, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    let table = db
        .prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='settings'")?
        .exists([])?;
    if table { pin(&db) } else { Ok(None) }
}

/// Inspect an existing database before deciding whether to enrol keys.
pub fn binding(q: &Value) -> Result<Value> {
    let stored = existing_pin(q)?;
    let binding = match stored.as_deref() {
        None => "none",
        Some(pin) if pin.starts_with("v1:") => "hybrid",
        Some(_) => "classical",
    };
    let mut reply = json!({"binding":binding});
    if q.get("publicKey").is_some() || q.get("vaultMLKEM768").is_some() {
        let classical = b64(key(req(q, "publicKey")?)?);
        let kem = kem_bytes(q.get("vaultMLKEM768"))?;
        let candidate = public_pin(&classical, kem.as_deref());
        reply["matches"] = json!(stored.as_ref() == Some(&candidate));
        // A reset can identify the slot to protect even if the old enclave
        // is gone. Opening the vault still requires the entire pin.
        reply["classicalMatches"] = json!(stored.as_deref().is_some_and(|pin| {
            pin == classical || pin.starts_with(&format!("v1:{classical}:"))
        }));
    }
    Ok(reply)
}

fn public_pin(classical: &str, kem: Option<&[u8]>) -> String {
    match kem {
        Some(bytes) => format!("v1:{classical}:{}", b64(bytes)),
        None => classical.to_owned(),
    }
}

// Never synthesize a replacement for an already bound database.
pub fn check_enrollment(q: &Value) -> Result<Value> {
    if let Some(bound) = existing_pin(q)? {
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

/// The ML-KEM-768 public key a request carries as Base64, if any.
pub fn kem_bytes(value: Option<&Value>) -> Result<Option<Vec<u8>>> {
    value
        .map(|value| {
            let encoded = value
                .as_str()
                .ok_or_else(|| coded("invalid", "missing ML-KEM public key"))?;
            let bytes = decode(encoded)?;
            kem_key(&bytes)?;
            Ok(bytes)
        })
        .transpose()
}

fn kem_key(bytes: &[u8]) -> Result<EncapsulationKey> {
    EncapsulationKey::new(&ML_KEM_768, bytes)
        .map_err(|_| coded("invalid", "invalid ML-KEM public key"))
}

// Pin both public keys together. A pre-upgrade binary compares this same
// setting with its bare Curve25519 key and refuses to write weaker entries.
// A failure leaves the vault unavailable: no entry can be written with keys
// weaker than, or different from, the pinned ones.
pub fn bind(
    db: &Connection,
    public: Option<[u8; 32]>,
    kem: Option<&[u8]>,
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
    let pin = public_pin(&classical, kem);
    let key = kem.map(kem_key).transpose()?;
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

/// How long a reset challenge stays valid.
const RESET_SECONDS: i64 = 300;

/// A Sensitive Vault reset waiting for the caller to prove it holds the
/// private keys it is about to bind.
pub struct Reset {
    id: String,
    created: i64,
    /// The new ML-KEM-768 public key, and the secret encapsulated to it,
    /// which only the holder of its decapsulation key can recover.
    kem: Option<(Vec<u8>, Zeroizing<[u8; 32]>)>,
}

#[cfg(test)]
impl Reset {
    /// Let the challenge run out.
    pub(crate) fn expire(&mut self) {
        self.created -= RESET_SECONDS;
    }
}

impl Store {
    /// Start a vault reset. Binding keys whose private half the caller cannot
    /// use would destroy the vault for nothing, so the reset itself
    /// (`draupnir_vault("vaultReset", id, privateKey, entryKey)`) must present
    /// the new Curve25519 private key and, with an enclave key, the secret
    /// encapsulated here. A newer challenge replaces an older one.
    pub fn vault_reset_challenge(&mut self, q: &Value) -> Result<Value> {
        let kem = kem_bytes(q.get("vaultMLKEM768"))?;
        let hybrid = pin(&self.db)?.is_some_and(|bound| bound.starts_with("v1:"));
        check(
            !hybrid || kem.is_some(),
            "invalid",
            "This vault is protected by a Secure Enclave key. Reset it with a new one.",
        )?;
        let id = uuid::Uuid::new_v4().to_string();
        let mut reply = json!({"id":id});
        let kem = match kem {
            Some(bytes) => {
                let (ciphertext, shared) = kem_key(&bytes)?
                    .encapsulate()
                    .map_err(|_| anyhow::anyhow!("ML-KEM encapsulation failed"))?;
                let shared = Zeroizing::new(
                    <[u8; 32]>::try_from(shared.as_ref()).context("invalid ML-KEM key length")?,
                );
                reply["encapsulation"] = json!(b64(ciphertext.as_ref()));
                Some((bytes, shared))
            }
            None => None,
        };
        self.reset = Some(Reset {
            id,
            created: now(),
            kem,
        });
        Ok(reply)
    }

    /// Discard every vault entry and bind the keys of the pending challenge
    /// `id`. Any attempt uses the challenge up. The shell authenticates the
    /// user first.
    pub(crate) fn vault_reset(
        &mut self,
        id: &str,
        private: &[u8; 32],
        entry: Option<&[u8; 32]>,
    ) -> Result<Value> {
        let reset = self
            .reset
            .take()
            .filter(|reset| reset.id == id && reset.created + RESET_SECONDS > now())
            .ok_or_else(|| coded("invalid", "The vault reset expired. Start it again."))?;
        let proven = match (&reset.kem, entry) {
            (Some((_, shared)), Some(entry)) => {
                aws_lc_rs::constant_time::verify_slices_are_equal(shared.as_slice(), entry).is_ok()
            }
            (None, None) => true,
            _ => false,
        };
        check(proven, "unauthorized", "Secure Enclave key rejected")?;
        // Derived, so it is a valid key whose private half the caller holds.
        let public = *crypto_box::SecretKey::from(*private)
            .public_key()
            .as_bytes();
        let tx = self.db.transaction()?;
        tx.execute("DELETE FROM vault", [])?;
        tx.execute("DELETE FROM epochs", [])?;
        tx.execute("DELETE FROM settings WHERE k='public'", [])?;
        let kem = bind(
            &tx,
            Some(public),
            reset.kem.as_ref().map(|(bytes, _)| bytes.as_slice()),
        )?;
        tx.commit()?;
        self.public = Some(public);
        self.kem = kem;
        Ok(json!({}))
    }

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
    fn contract_vault_binding_is_read_only_even_without_a_public_key() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let mut q = json!({"db":dir.path().join("db"),"key":b64([42;32]),"device":"test","blobs":dir.path().join("blobs")});
        let mut status = json!({"op":"vaultBinding","db":q["db"],"key":q["key"]});
        assert_eq!(
            code_of(&dispatch(&status, false).unwrap_err()),
            "storage_unavailable"
        );
        assert!(!dir.path().join("db").exists());
        drop(Store::open(&q)?);
        assert_eq!(dispatch(&status, false)?["binding"], "none");
        q["publicKey"] = pair()["publicKey"].take();
        drop(Store::open(&q)?);
        assert_eq!(dispatch(&status, false)?["binding"], "classical");
        let kem = DecapsulationKey::generate(&ML_KEM_768).unwrap();
        q["vaultMLKEM768"] = json!(b64(kem
            .encapsulation_key()
            .unwrap()
            .key_bytes()
            .unwrap()
            .as_ref()));
        drop(Store::open(&q)?);
        assert_eq!(dispatch(&status, false)?["binding"], "hybrid");
        status["key"] = json!(b64([43; 32]));
        assert_eq!(
            code_of(&dispatch(&status, false).unwrap_err()),
            "unauthorized"
        );
        Ok(())
    }

    #[test]
    fn contract_vault_binding_matches_both_pinned_keys_without_enrolling() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let mut q = json!({"op":"vaultBinding","db":dir.path().join("db"),"key":b64([42;32]),
            "device":"test","blobs":dir.path().join("blobs")});
        drop(Store::open(&q)?);
        q["publicKey"] = pair()["publicKey"].take();
        assert_eq!(
            dispatch(&q, false)?,
            json!({"binding":"none","matches":false,"classicalMatches":false})
        );
        drop(Store::open(&q)?);
        assert_eq!(
            dispatch(&q, false)?,
            json!({"binding":"classical","matches":true,"classicalMatches":true})
        );
        let mut hybrid = q.clone();
        let generate = || {
            b64(DecapsulationKey::generate(&ML_KEM_768)
                .unwrap()
                .encapsulation_key()
                .unwrap()
                .key_bytes()
                .unwrap()
                .as_ref())
        };
        hybrid["vaultMLKEM768"] = json!(generate());
        assert_eq!(dispatch(&hybrid, false)?["matches"], false);
        assert_eq!(dispatch(&q, false)?["matches"], true);
        drop(Store::open(&hybrid)?);
        assert_eq!(dispatch(&q, false)?["matches"], false);
        // Missing or obsolete enclave hardware must not make the pinned
        // Curve25519 key look like a stale reset candidate.
        assert_eq!(dispatch(&q, false)?["classicalMatches"], true);
        let mut other = hybrid.clone();
        other["publicKey"] = pair()["publicKey"].take();
        assert_eq!(dispatch(&other, false)?["matches"], false);
        assert_eq!(dispatch(&other, false)?["classicalMatches"], false);
        other = hybrid.clone();
        other["vaultMLKEM768"] = json!(generate());
        assert_eq!(dispatch(&other, false)?["matches"], false);
        assert_eq!(dispatch(&other, false)?["classicalMatches"], true);
        other.as_object_mut().unwrap().remove("publicKey");
        assert_eq!(code_of(&dispatch(&other, false).unwrap_err()), "invalid");
        assert_eq!(
            dispatch(&hybrid, false)?,
            json!({"binding":"hybrid","matches":true,"classicalMatches":true})
        );
        Ok(())
    }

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
            // Not the rescued text: the user declared that one not a secret.
            let secret = "-----BEGIN PRIVATE KEY-----\nMIIkept\n-----END PRIVATE KEY-----";
            let kept = db.capture(
                &json!({"kind":"text","text":secret,"source":"test"}),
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
    fn a_hybrid_reset_proves_the_new_enclave_key() -> Result<()> {
        let temp = tempfile::tempdir()?;
        let enclave = |kem: &DecapsulationKey| -> String {
            b64(kem
                .encapsulation_key()
                .unwrap()
                .key_bytes()
                .unwrap()
                .as_ref())
        };
        let first = DecapsulationKey::generate(&ML_KEM_768).unwrap();
        let options = json!({"db":temp.path().join("db"), "blobs":temp.path().join("images"),
            "device":"test", "key":b64([42;32]), "publicKey":pair()["publicKey"],
            "vaultMLKEM768":enclave(&first)});
        let (mut db, _) = Store::open(&options)?;
        db.native("generate", &json!({}))?;
        // A reset must not quietly drop the enclave protection.
        assert_eq!(
            code_of(&db.native("vaultResetChallenge", &json!({})).unwrap_err()),
            "invalid"
        );
        let next = DecapsulationKey::generate(&ML_KEM_768).unwrap();
        let keys = pair();
        let private = key(req(&keys, "privateKey")?)?;
        let start = |db: &mut Store| -> Result<(String, [u8; 32])> {
            let challenge = db.native(
                "vaultResetChallenge",
                &json!({"vaultMLKEM768":enclave(&next)}),
            )?;
            let ciphertext = decode(req(&challenge, "encapsulation")?)?;
            let shared = next
                .decapsulate(Ciphertext::from(ciphertext.as_slice()))
                .unwrap();
            Ok((
                req(&challenge, "id")?.to_owned(),
                <[u8; 32]>::try_from(shared.as_ref())?,
            ))
        };
        // The old enclave key's answer, or none, is not proof.
        let (id, _) = start(&mut db)?;
        let refused = |result: Result<Value>| code_of(&result.unwrap_err());
        assert_eq!(
            refused(db.unlock_vault("vaultReset", &id, &private, None)),
            "unauthorized"
        );
        let (id, shared) = start(&mut db)?;
        assert_eq!(
            refused(db.unlock_vault("vaultReset", &id, &private, Some(&[7; 32]))),
            "unauthorized"
        );
        assert_eq!(db.vault_summary()?["count"], 1);
        assert_eq!(
            refused(db.unlock_vault("vaultReset", &id, &private, Some(&shared))),
            "invalid"
        );
        let (id, shared) = start(&mut db)?;
        db.unlock_vault("vaultReset", &id, &private, Some(&shared))?;
        assert_eq!(db.vault_summary()?["count"], 0);
        let generated = db.native("generate", &json!({}))?;
        let id = req(&generated, "id")?;
        let ciphertext = decode(req(&db.vault_challenge(id)?, "encapsulation")?)?;
        let entry = next
            .decapsulate(Ciphertext::from(ciphertext.as_slice()))
            .unwrap();
        let entry = <[u8; 32]>::try_from(entry.as_ref())?;
        db.unlock_vault("reveal", id, &private, Some(&entry))?;
        drop(db);
        let mut options = options;
        options["publicKey"] = keys["publicKey"].clone();
        options["vaultMLKEM768"] = json!(enclave(&next));
        assert_eq!(Store::open(&options)?.1, json!({"vault":"ready"}));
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
