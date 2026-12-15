//! Native callers and the untrusted agent pipe deliberately have separate entry points.
mod agent;
mod archive;
mod crypto;
mod migrate;
mod policy;
mod store;
mod sync;
mod transport;
mod vault;
use anyhow::{Context, Result, ensure};
use crypto::*;
use rand::{Rng, rngs::OsRng};
use rusqlite::params;
use serde_json::{Value, json};
use std::{
    ffi::{CStr, CString, c_char},
    sync::Mutex,
    time::{SystemTime, UNIX_EPOCH},
};
use store::Store;
use zeroize::{Zeroize, Zeroizing};

const DAY: i64 = 86400;
/// Where a capture comes from. It decides which fields are trusted and
/// whether the content is classified.
#[derive(Clone, Copy, PartialEq)]
enum Origin {
    /// A native shell capture. It may carry an import ID, an original date,
    /// a label, a pin and a thumbnail.
    Native,
    /// Created inside the core on this device for an agent: a stage.
    Local,
    /// Brought back from this device's archive. Keeps the agent visibility it
    /// was archived with and never deposits into the vault.
    Restore,
    /// Received from another device through sync.
    Remote,
    /// Moved out of the vault after the user declared it not a secret.
    Rescue,
}
fn now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("system clock before 1970")
        .as_secs() as i64
}
fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("system clock before 1970")
        .as_millis() as i64
}
fn s<'a>(q: &'a Value, k: &str) -> &'a str {
    q[k].as_str().unwrap_or_default()
}
fn req<'a>(q: &'a Value, k: &str) -> Result<&'a str> {
    q[k].as_str()
        .filter(|v| !v.is_empty())
        .ok_or_else(|| coded("invalid", format!("missing {k}")))
}
/// A failure with a stable machine-readable class. Shells and the CLI branch
/// on `code`; `message` is for people and never contains clip content.
#[derive(Debug)]
struct Coded {
    code: &'static str,
    message: String,
}
impl std::fmt::Display for Coded {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}
impl std::error::Error for Coded {}
/// Build a classified failure. Unclassified failures report the code `error`.
fn coded(code: &'static str, message: impl Into<String>) -> anyhow::Error {
    anyhow::Error::new(Coded {
        code,
        message: message.into(),
    })
}
/// Fail with a classified error unless `condition` holds.
fn check(condition: bool, code: &'static str, message: &str) -> Result<()> {
    if condition {
        Ok(())
    } else {
        Err(coded(code, message))
    }
}
/// The stable code of a failure, `error` when it was never classified.
fn code_of(error: &anyhow::Error) -> &'static str {
    error.downcast_ref::<Coded>().map_or("error", |c| c.code)
}
/// A degraded condition reported in a reply's `problems`. The shell shows it
/// until a later reply of the same operation no longer contains it.
fn problem(code: &'static str, message: impl Into<String>) -> Value {
    json!({"code":code,"message":message.into()})
}
/// Overwrite every string in a request or reply before it is freed.
fn wipe(value: &mut Value) {
    match value {
        Value::String(text) => text.zeroize(),
        Value::Array(items) => items.iter_mut().for_each(wipe),
        Value::Object(fields) => fields.values_mut().for_each(wipe),
        Value::Null | Value::Bool(_) | Value::Number(_) => {}
    }
}
static STORE: Mutex<Option<Store>> = Mutex::new(None);
fn with_store<T>(f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T> {
    let mut guard = STORE
        .lock()
        .map_err(|_| anyhow::anyhow!("restart required after core failure"))?;
    f(guard
        .as_mut()
        .ok_or_else(|| coded("invalid", "open history first"))?)
}
/// The value observed under the store lock when the comparison failed.
#[derive(Debug)]
struct CurrentDays(i64);
impl std::fmt::Display for CurrentDays {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            f,
            "Retention changed to {} days. Review it and try again.",
            self.0
        )
    }
}

impl Store {
    fn retention(&mut self, q: &Value) -> Result<Value> {
        let days = |value: &Value| {
            value
                .as_i64()
                .filter(|n| (0..=36500).contains(n))
                .ok_or_else(|| coded("invalid", "invalid days"))
        };
        let current = self.days()?;
        let Some(value) = q.get("days") else {
            check(
                q.get("expectedDays").is_none(),
                "invalid",
                "expectedDays requires days",
            )?;
            return Ok(json!({"days":current}));
        };
        let requested = days(value)?;
        if let Some(expected) = q.get("expectedDays")
            && days(expected)? != current
        {
            return Err(coded(
                "stale",
                "Retention changed. Review the current value and try again.",
            )
            .context(CurrentDays(current)));
        }
        self.set_days(requested, true)?;
        Ok(json!({"days":requested}))
    }

    fn native(&mut self, op: &str, q: &Value) -> Result<Value> {
        match op {
            "capture" => self.capture(q, Origin::Native),
            "list" => self.list(q),
            "get" => self.get(req(q, "id")?, s(q, "mode")),
            "boards" => self.boards(),
            "edit" => self.edit(q),
            "delete" => self.delete(req(q, "id")?, true),
            "thumbnail" => self.thumbnail(req(q, "id")?),
            "setThumbnail" => self.set_thumbnail(req(q, "id")?, req(q, "data")?),
            "declassify" => self.declassify(req(q, "id")?),
            "audit" => self.audit_log(),
            "slots" => Ok(self.slots.metadata()),
            "storage" => self.storage(),
            "grant" => self.grant(req(q, "id")?),
            "grantArchive" => self.grant_archive(),
            "archiveSearch" => self.archive_search(q, archive::Reader::Owner),
            "archiveDelete" => self.archive_delete(req(q, "id")?),
            "revokeGrants" => self.revoke_grants(),
            "retention" => self.retention(q),
            "vaultDisable" => {
                self.public = None;
                self.kem = None;
                self.reset = None;
                Ok(json!({}))
            }
            "privacy" => self.privacy(req(q, "id")?),
            "auditOutcome" => self.audit_outcome(q),
            "generate" => self.generate(q),
            "vaultChallenge" => self.vault_challenge(req(q, "id")?),
            "vault" | "reveal" | "rescue" | "vaultReset" => self.vault(op, q),
            "forget" => self.forget(req(q, "id")?),
            "vaultMove" => self.vault_move(req(q, "id")?),
            "vaultSummary" => self.vault_summary(),
            "vaultResetChallenge" => self.vault_reset_challenge(q),
            _ => Err(coded("invalid", "unknown operation")),
        }
    }
}
fn dispatch(q: &Value, agent: bool) -> Result<Value> {
    let op = req(q, "op")?;
    if agent {
        return with_store(|db| db.agent(q));
    }
    match op {
        "keypair" => Ok(pair()),
        "vaultBinding" => vault::binding(q),
        "checkVaultEnrollment" => vault::check_enrollment(q),
        "open" => {
            let mut guard = STORE
                .lock()
                .map_err(|_| anyhow::anyhow!("core unavailable"))?;
            check(guard.is_none(), "invalid", "already open")?;
            let (store, opened) = Store::open(q)?;
            *guard = Some(store);
            Ok(opened)
        }
        "bootstrap" | "join" | "sync" | "pair" | "revoke" | "devices" | "forgetAccount" => {
            sync::run(op, q)
        }
        "maintain" | "paths" | "archiveRestore" => archive::run(op, q),
        _ => with_store(|db| db.native(op, q)),
    }
}
fn bridge(input: *const c_char, agent: bool) -> *mut c_char {
    reply(|| {
        ensure!(!input.is_null(), "null request");
        // SAFETY: the caller keeps the NUL-terminated UTF-8 buffer alive for the call.
        let bytes = unsafe { CStr::from_ptr(input) }.to_bytes();
        check(
            bytes.len() <= if agent { 1024 * 1024 } else { 48 * 1024 * 1024 },
            "too_large",
            "request too large",
        )?;
        let mut q: Value =
            serde_json::from_slice(bytes).map_err(|_| coded("invalid", "invalid JSON"))?;
        let result = dispatch(&q, agent);
        // Requests carry slot text, keys and captured content.
        wipe(&mut q);
        result
    })
}

/// Counts encoded bytes so the reply buffer is allocated once at its final size.
struct Measure(usize);
impl std::io::Write for Measure {
    fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
        self.0 += bytes.len();
        Ok(bytes.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

/// Encode JSON into a buffer allocated once at its final size, plus `spare`
/// bytes. A growing buffer would leave copies of secrets in freed memory.
fn encode_exact(value: &Value, spare: usize) -> Zeroizing<Vec<u8>> {
    let mut size = Measure(0);
    serde_json::to_writer(&mut size, value).expect("JSON values always serialize");
    let mut encoded = Zeroizing::new(Vec::with_capacity(size.0 + spare));
    serde_json::to_writer(&mut *encoded, value).expect("JSON values always serialize");
    encoded
}

/// `{name: value}`, moving `value` in. `json!` would copy it and leave the
/// original, which may hold decrypted content, to be dropped unwiped.
fn wrap(name: &str, value: Value) -> Value {
    let mut fields = serde_json::Map::new();
    fields.insert(name.into(), value);
    Value::Object(fields)
}

fn reply(f: impl FnOnce() -> Result<Value> + std::panic::UnwindSafe) -> *mut c_char {
    let mut out = match std::panic::catch_unwind(f) {
        Ok(Ok(mut value)) => {
            value["ok"] = json!(true);
            value
        }
        Ok(Err(e)) => {
            let mut failed = json!({"ok":false,"error":e.to_string(),"code":code_of(&e)});
            if let Some(CurrentDays(days)) = e.downcast_ref() {
                failed["days"] = json!(days);
            }
            failed
        }
        Err(_) => json!({"ok":false,"error":"core failure, restart required","code":"error"}),
    };
    let mut encoded = encode_exact(&out, 1);
    encoded.push(0);
    wipe(&mut out);
    // The C string takes over the buffer; draupnir_free wipes it.
    let encoded = std::mem::take(&mut *encoded);
    CString::from_vec_with_nul(encoded)
        .expect("JSON escapes NUL")
        .into_raw()
}

/// Native vault entry point. Keep raw key material out of strings and JSON.
///
/// # Safety
/// Both strings must be live and NUL-terminated. Non-null key pointers must
/// reference 32 readable bytes until return. Free the result with draupnir_free.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn draupnir_vault(
    operation: *const c_char,
    id: *const c_char,
    private_key: *const [u8; 32],
    entry_key: *const [u8; 32],
) -> *mut c_char {
    reply(|| {
        ensure!(
            !operation.is_null() && !id.is_null() && !private_key.is_null(),
            "missing vault input"
        );
        // SAFETY: all buffers are borrowed from the native caller for this call only.
        let (op, id, private, entry) = unsafe {
            (
                CStr::from_ptr(operation).to_str()?,
                CStr::from_ptr(id).to_str()?,
                &*private_key,
                entry_key.as_ref(),
            )
        };
        with_store(|store| store.unlock_vault(op, id, private, entry))
    })
}
/// # Safety
/// Pass a live NUL-terminated request. Release the result once with draupnir_free.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn draupnir_call(input: *const c_char) -> *mut c_char {
    bridge(input, false)
}
/// # Safety
/// Same ownership rules as draupnir_call. This is the only agent entry point.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn draupnir_agent(input: *const c_char) -> *mut c_char {
    bridge(input, true)
}
/// # Safety
/// Only pass null or an unreleased pointer returned by this library.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn draupnir_free(ptr: *mut c_char) {
    if !ptr.is_null() {
        unsafe { CString::from_raw(ptr) }
            .into_bytes_with_nul()
            .zeroize();
    }
}
/// Synthetic text every detector version must treat as a secret.
#[cfg(test)]
const TEST_SECRET: &str = "-----BEGIN PRIVATE KEY-----\nMIIsynthetic\n-----END PRIVATE KEY-----";
#[cfg(test)]
fn test_store() -> (tempfile::TempDir, Store) {
    let t = tempfile::tempdir().unwrap();
    let (db, _) = Store::open(&json!({"db":t.path().join("db"),"blobs":t.path().join("blobs"),"device":"test","key":b64([42;32]),"publicKey":pair()["publicKey"]})).unwrap();
    (t, db)
}
#[cfg(test)]
mod tests {
    use super::*;

    fn decoded(raw: *mut c_char) -> Value {
        // SAFETY: `reply` returns an owned NUL-terminated string.
        let value = serde_json::from_slice(unsafe { CStr::from_ptr(raw) }.to_bytes()).unwrap();
        unsafe { draupnir_free(raw) };
        value
    }

    #[test]
    fn contract_stale_reply_includes_current_days() {
        let result = decoded(reply(|| {
            let (_dir, mut db) = test_store();
            db.native("retention", &json!({"days":2,"expectedDays":4}))
        }));
        assert_eq!(result["ok"], false);
        assert_eq!(result["code"], "stale");
        assert_eq!(result["days"], 30);
    }

    #[test]
    fn failures_carry_a_stable_code_through_added_context() {
        let plain = decoded(reply(|| Err(anyhow::anyhow!("unexpected"))));
        assert_eq!(plain["code"], "error");
        let wrapped = decoded(reply(|| {
            Err(coded("offline", "relay unreachable")).context("sync")
        }));
        assert_eq!(wrapped["code"], "offline");
        assert_eq!(wrapped["error"], "sync");
        assert_eq!(wrapped["ok"], false);
        let checked = decoded(reply(|| check(false, "invalid", "bad").map(|()| json!({}))));
        assert_eq!(checked["code"], "invalid");
    }

    #[test]
    fn wrapping_moves_a_value_without_copying_it() {
        let item = json!({"text":"synthetic secret"});
        let text = item["text"].as_str().unwrap().as_ptr();
        let wrapped = wrap("item", item);
        assert_eq!(wrapped["item"]["text"].as_str().unwrap().as_ptr(), text);
        let encoded = encode_exact(&wrapped, 1);
        assert_eq!(encoded.capacity(), encoded.len() + 1);
    }

    #[test]
    fn replies_encode_exactly_and_wipe_nested_strings() {
        let reply = decoded(reply(|| {
            Ok(json!({"item":{"text":"é\u{0}x","list":["a"]}}))
        }));
        assert_eq!(reply["item"]["text"], "é\u{0}x");
        assert_eq!(reply["ok"], true);
        let mut value = json!({"a":["secret",{"b":"secret"}],"n":1});
        wipe(&mut value);
        assert_eq!(value, json!({"a":["",{"b":""}],"n":1}));
    }
}
