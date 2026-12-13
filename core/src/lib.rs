//! Native callers and the untrusted agent pipe deliberately have separate entry points.
mod agent;
mod archive;
mod crypto;
mod policy;
mod store;
mod sync;
mod transport;
use anyhow::{Context, Result, bail, ensure};
use crypto::*;
use rand::{Rng, rngs::OsRng};
use rusqlite::params;
use serde_json::{Value, json};
use std::{
    ffi::{CStr, CString, c_char},
    sync::Mutex,
    time::{SystemTime, UNIX_EPOCH},
};
use store::{Store, queue};
use zeroize::Zeroize;

const DAY: i64 = 86400;
#[derive(PartialEq)]
enum Origin {
    Local,
    Remote,
    Rescue,
}
fn now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("system clock before 1970")
        .as_secs() as i64
}
fn s<'a>(q: &'a Value, k: &str) -> &'a str {
    q[k].as_str().unwrap_or_default()
}
fn req<'a>(q: &'a Value, k: &str) -> Result<&'a str> {
    q[k].as_str()
        .filter(|v| !v.is_empty())
        .with_context(|| format!("missing {k}"))
}
static STORE: Mutex<Option<Store>> = Mutex::new(None);
fn with_store<T>(f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T> {
    let mut guard = STORE
        .lock()
        .map_err(|_| anyhow::anyhow!("restart required after core failure"))?;
    f(guard.as_mut().context("open history first")?)
}
impl Store {
    fn native(&mut self, op: &str, q: &Value) -> Result<Value> {
        match op {
            "capture" => self.capture(q, Origin::Local),
            "list" => self.list(q),
            "get" => {
                let mut v = self.full(req(q, "id")?)?;
                match s(q, "mode") {
                    "plain" | "strip" => {
                        if s(q, "mode") == "strip" {
                            v["text"] = json!(policy::strip(s(&v, "text"))?);
                        }
                        v["kind"] = json!("text");
                        v.as_object_mut().context("invalid clip")?.remove("data");
                    }
                    "original" | "" => {}
                    _ => bail!("invalid paste mode"),
                }
                Ok(json!({"item":v}))
            }
            "boards" => {
                let labels=self.db.prepare("SELECT DISTINCT label FROM clips WHERE label!='' ORDER BY label COLLATE NOCASE")?.query_map([],|r|r.get::<_,String>(0))?.collect::<rusqlite::Result<Vec<_>>>()?;
                Ok(json!({"labels":labels}))
            }
            "audit" => {
                let items=self.db.prepare("SELECT created,op,agent,purpose FROM audit ORDER BY rowid DESC LIMIT 100")?.query_map([],|r|Ok(json!({"created":r.get::<_,i64>(0)?,"op":r.get::<_,String>(1)?,"agent":r.get::<_,String>(2)?,"purpose":r.get::<_,String>(3)?})))?.collect::<rusqlite::Result<Vec<_>>>()?;
                Ok(json!({"items":items}))
            }
            "slots" => Ok(self.slots.metadata()),
            "edit" => {
                let id = req(q, "id")?;
                let label = s(q, "label");
                ensure!(
                    label.len() <= 128 && !policy::sensitive(label),
                    "invalid or sensitive label"
                );
                let pinned = q["pinned"].as_bool().context("missing pinned")?;
                let tx = self.db.transaction()?;
                ensure!(tx.execute("UPDATE clips SET pinned=?1,label=?2,grace=CASE WHEN NOT ?1 AND ?2='' AND (pinned OR label!='') THEN ?3 ELSE grace END WHERE id=?4",params![pinned,label,now()+DAY,id])?==1,"clip not found");
                if tx
                    .prepare("SELECT 1 FROM clips WHERE id=? AND syncable")?
                    .exists([id])?
                {
                    queue(&tx, id, "put")?;
                }
                tx.commit()?;
                Ok(json!({}))
            }
            "grant" => {
                let id = req(q, "id")?;
                ensure!(
                    self.db
                        .prepare(
                            "SELECT 1 FROM clips WHERE id=? AND kind NOT IN ('file','png','webp')"
                        )?
                        .exists([id])?,
                    "only text can be shared"
                );
                self.grants.insert(id.into(), now() + 900);
                Ok(json!({}))
            }
            "grantArchive" => {
                self.grants.insert("archive".into(), now() + 900);
                Ok(json!({}))
            }
            "delete" => self.delete(req(q, "id")?, true),
            "maintain" => self.maintain(),
            "paths" => self.paths(q),
            "retention" => {
                if let Some(days) = q["days"].as_i64() {
                    ensure!((0..=36500).contains(&days), "invalid days");
                    self.set_days(days, true)?;
                }
                Ok(json!({"days":self.days()?}))
            }
            "generate" => {
                let length = q["length"].as_u64().unwrap_or(24);
                ensure!((12..=128).contains(&length), "length must be 12–128");
                let chars =
                    b"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!@#$%&*-_+=?";
                let mut pw = String::new();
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
                let stored = self.deposit(
                    &id,
                    now(),
                    "Generator",
                    "password",
                    &json!({"kind":"password","text":pw}),
                );
                pw.zeroize();
                stored?;
                Ok(json!({"id":id}))
            }
            "vault" | "reveal" | "rescue" => self.vault(op, q),
            "forget" => {
                self.db
                    .execute("DELETE FROM vault WHERE id=?", [req(q, "id")?])?;
                Ok(json!({}))
            }
            _ => bail!("unknown operation"),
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
        "open" => {
            let mut guard = STORE
                .lock()
                .map_err(|_| anyhow::anyhow!("core unavailable"))?;
            ensure!(guard.is_none(), "already open");
            *guard = Some(Store::open(q)?);
            Ok(json!({}))
        }
        "bootstrap" | "join" | "sync" | "pair" | "revoke" => sync::run(op, q),
        _ => with_store(|db| db.native(op, q)),
    }
}
fn bridge(input: *const c_char, agent: bool) -> *mut c_char {
    let response = std::panic::catch_unwind(|| -> Result<Value> {
        ensure!(!input.is_null(), "null request");
        // SAFETY: the caller keeps the NUL-terminated UTF-8 buffer alive for the call.
        let bytes = unsafe { CStr::from_ptr(input) }.to_bytes();
        ensure!(
            bytes.len() <= if agent { 1024 * 1024 } else { 48 * 1024 * 1024 },
            "request too large"
        );
        let q: Value =
            serde_json::from_slice(bytes).map_err(|_| anyhow::anyhow!("invalid JSON"))?;
        let mut out = dispatch(&q, agent)?;
        out["ok"] = json!(true);
        Ok(out)
    });
    let out = match response {
        Ok(Ok(value)) => value,
        Ok(Err(e)) => json!({"ok":false,"error":e.to_string()}),
        Err(_) => json!({"ok":false,"error":"core failure, restart required"}),
    };
    CString::new(out.to_string())
        .expect("JSON escapes NUL")
        .into_raw()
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
#[cfg(test)]
fn test_store() -> (tempfile::TempDir, Store) {
    let t = tempfile::tempdir().unwrap();
    let db=Store::open(&json!({"db":t.path().join("db"),"blobs":t.path().join("blobs"),"device":"test","key":b64([42;32]),"publicKey":pair()["publicKey"]})).unwrap();
    (t, db)
}
