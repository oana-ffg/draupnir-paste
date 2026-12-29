//! Narrow IPC surface. Only pass explicitly constructed requests to native operations.
use super::*;
use policy::Class;
use rusqlite::{OptionalExtension, params};
use std::collections::{BTreeMap, HashMap, VecDeque};
use zeroize::Zeroizing;

const WINDOW: i64 = 15 * 60;
const RECENT: i64 = 10;
const MAX_INPUT: usize = 64 * 1024;
// Leave room in the 1 MiB reply for worst-case JSON escaping and the envelope.
const MAX_HISTORY_TEXT: i64 = 128 * 1024;
const MAX_SLOTS: usize = 64;
const PER_AGENT: usize = 8;
/// How far ahead a request deadline may lie. The CLI gives the app five seconds.
const MAX_DEADLINE_MS: i64 = 60_000;
/// Stages per agent, and in total, within [`WINDOW`]. Each stage is synced history.
const STAGES_PER_AGENT: usize = 30;
const STAGES_TOTAL: usize = 120;
/// Receipts kept for retries of the same request within [`WINDOW`]. When
/// they are all unexpired, new mutating requests wait rather than lose one.
const MAX_RECEIPTS: i64 = 4096;
const AUDIT_DAYS: i64 = 90;
const AUDIT_ROWS: i64 = 20_000;
/// Operations that change state. A retry with the same `requestId` gets the
/// first reply instead of running again.
const MUTATING: &[&str] = &[
    "slot.put",
    "slot.delete",
    "stage",
    "paste-once",
    "archive.restore",
];

struct Slot {
    text: Zeroizing<String>,
    purpose: String,
    created: i64,
}

#[derive(Default)]
pub struct Slots(BTreeMap<(String, String), Slot>);

impl Slots {
    pub(crate) fn prune(&mut self, time: i64) {
        self.0
            .retain(|_, slot| slot.created <= time && slot.created + WINDOW > time);
    }

    pub fn metadata(&mut self) -> Value {
        self.prune(now());
        let items: Vec<_> = self
            .0
            .iter()
            .map(|((agent, name), slot)| {
                json!({"agent":agent,"name":name,"purpose":slot.purpose,"created":slot.created,
                    "expires":slot.created+WINDOW,"bytes":slot.text.len()})
            })
            .collect();
        json!({"items":items})
    }

    /// Slots hold ordinary text only. Their names are self-asserted, so any
    /// process of the user can read a slot; a secret goes to `paste-once`.
    fn put(&mut self, key: (String, String), purpose: &str, text: &str) -> Result<Value> {
        check(
            policy::classify(text) == Class::Ordinary,
            "refused",
            "slots accept ordinary text only; pipe a secret straight to paste-once",
        )?;
        if !self.0.contains_key(&key) {
            check(
                self.0.len() < MAX_SLOTS
                    && self.0.keys().filter(|(agent, _)| agent == &key.0).count() < PER_AGENT,
                "rate_limited",
                "slot limit reached",
            )?;
        }
        let created = now();
        self.0.insert(
            key,
            Slot {
                text: Zeroizing::new(text.to_owned()),
                purpose: purpose.into(),
                created,
            },
        );
        Ok(json!({"expires":created+WINDOW}))
    }

    fn read(&self, agent: &str, name: &str) -> Result<&str> {
        let slot = self
            .0
            .get(&(agent.to_owned(), name.to_owned()))
            .ok_or_else(|| coded("not_found", "slot missing or expired"))?;
        Ok(&slot.text)
    }
}

/// Recent stages, for the per-agent and global rate limits.
#[derive(Default)]
pub struct Stages(HashMap<String, VecDeque<i64>>);

impl Stages {
    fn prune(&mut self, time: i64) {
        for times in self.0.values_mut() {
            while times.front().is_some_and(|t| *t <= time - WINDOW) {
                times.pop_front();
            }
        }
        self.0.retain(|_, times| !times.is_empty());
    }

    fn allow(&self, agent: &str) -> Result<()> {
        let mine = self.0.get(agent).map_or(0, VecDeque::len);
        let total: usize = self.0.values().map(VecDeque::len).sum();
        check(
            mine < STAGES_PER_AGENT && total < STAGES_TOTAL,
            "rate_limited",
            "too many staged items recently; try again later",
        )
    }

    fn record(&mut self, agent: &str, time: i64) {
        self.0.entry(agent.into()).or_default().push_back(time);
    }
}

/// The record of a mutating agent request, kept for [`WINDOW`] so a retry
/// with the same `requestId` gets the first reply instead of running again.
/// It holds no payload: a keyed fingerprint of the request, and the reply
/// only when it carries no clip text. A paste's receipt has no reply: it is
/// never injected twice, even after a restart.
#[derive(Clone)]
pub(crate) struct Receipt {
    agent: String,
    request: String,
    op: String,
    fingerprint: [u8; 32],
    created: i64,
}

impl Receipt {
    /// The first reply and audited item for this request, if it ran.
    fn find(&self, db: &rusqlite::Connection) -> Result<Option<(Value, String)>> {
        let Some((op, fingerprint, reply, item)) = db
            .query_row(
                "SELECT op,fingerprint,reply,item FROM receipts
                 WHERE agent=? AND request=? AND created>?",
                params![self.agent, self.request, self.created - WINDOW],
                |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, [u8; 32]>(1)?,
                        r.get::<_, Option<String>>(2)?,
                        r.get::<_, String>(3)?,
                    ))
                },
            )
            .optional()?
        else {
            return Ok(None);
        };
        check(
            op == self.op && fingerprint == self.fingerprint,
            "invalid",
            "requestId was already used for a different request",
        )?;
        let reply = reply.ok_or_else(|| {
            coded(
                "refused",
                "this request was already delivered for pasting; check the destination before pasting again",
            )
        })?;
        Ok(Some((serde_json::from_str(&reply)?, item)))
    }

    /// Record the request inside the transaction that commits its effect.
    pub(crate) fn record(
        &self,
        db: &rusqlite::Connection,
        reply: Option<&Value>,
        item: &str,
    ) -> Result<()> {
        db.execute(
            "INSERT INTO receipts(agent,request,op,fingerprint,created,reply,item)
             VALUES(?,?,?,?,?,?,?)",
            params![
                self.agent,
                self.request,
                self.op,
                self.fingerprint,
                self.created,
                reply.map(Value::to_string),
                item
            ],
        )?;
        Ok(())
    }
}

/// Whether agents may read a clip, with the clip's date and text, or why not.
enum Readable {
    Yes(i64, Zeroizing<String>),
    No(&'static str, &'static str),
}

/// SQLite can get the UTF-8 byte length from the record header. Only agent
/// reads select the full text, and then only under the size limit.
pub(super) fn read_fields() -> String {
    format!(
        "octet_length(text),declassified={} OR (checked={} AND NOT agent_blocked)",
        store::CLEARED_HERE,
        store::DETECTOR
    )
}

pub(super) fn read_rule(
    kind: &str,
    bytes: i64,
    private: bool,
    cleared: bool,
) -> std::result::Result<(), (&'static str, &'static str)> {
    if private {
        Err(("refused", "private clips are never shared with agents"))
    } else if !store::READABLE.contains(&kind) {
        Err(("refused", "only text can be shared"))
    } else if bytes == 0 {
        Err(("refused", "this clip has no text to share"))
    } else if bytes > MAX_HISTORY_TEXT {
        Err(("too_large", "text over 128 KiB cannot be shared"))
    } else if !cleared {
        Err((
            "refused",
            "this clip may contain a secret; mark it not a secret first",
        ))
    } else {
        Ok(())
    }
}

/// Identity of a request apart from its delivery fields, so a retry is
/// recognised and a reused ID with different content is not. Keyed, so a
/// stored fingerprint cannot be tested against guessed text.
fn fingerprint(key: &[u8; 32], q: &Value) -> Result<[u8; 32]> {
    let mut fields = q.as_object().context("invalid request")?.clone();
    fields.remove("deadline");
    fields.remove("requestId");
    let key = Zeroizing::new(blake3::derive_key("Draupnir agent request receipt v1", key));
    let mut hasher = blake3::Hasher::new_keyed(&key);
    serde_json::to_writer(&mut hasher, &fields)?;
    let mut request = Value::Object(fields);
    wipe(&mut request);
    Ok(*hasher.finalize().as_bytes())
}

fn name<'a>(q: &'a Value, key: &str) -> Result<&'a str> {
    let value = req(q, key)?;
    check(
        (1..=64).contains(&value.len())
            && value
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || b"._-".contains(&c)),
        "invalid",
        &format!("{key} must be 1–64 letters, digits, '.', '_' or '-'"),
    )?;
    check(
        !policy::signature(value),
        "refused",
        &format!("{key} looks like a credential"),
    )?;
    Ok(value)
}

/// The stated purpose, without invisible characters that could disguise it.
fn stated_purpose(q: &Value) -> Result<String> {
    let value = policy::visible(req(q, "purpose")?.trim());
    check(
        !value.is_empty() && value.len() <= 256 && !value.contains(char::is_control),
        "invalid",
        "purpose must be 1–256 bytes of printable text on one line",
    )?;
    // Purposes are synced with staged clips and kept in the audit log.
    check(
        policy::classify(&value) == Class::Ordinary,
        "refused",
        "the purpose looks like a secret; describe the task instead",
    )?;
    Ok(value)
}

/// Text from an agent. Control characters other than tab and line breaks
/// could drive a terminal or hide content.
fn agent_text(text: &str) -> Result<&str> {
    check(!text.is_empty(), "invalid", "empty text")?;
    check(
        text.len() <= MAX_INPUT,
        "too_large",
        "agent text is limited to 64 KiB",
    )?;
    check(
        !text
            .chars()
            .any(|c| c.is_control() && !matches!(c, '\t' | '\n' | '\r')),
        "invalid",
        "text contains control characters",
    )?;
    Ok(text)
}

impl Store {
    pub fn agent(&mut self, q: &Value) -> Result<Value> {
        self.agent_with_deadline_clock(q, now_ms)
    }

    fn agent_with_deadline_clock(
        &mut self,
        q: &Value,
        clock_ms: impl Fn() -> i64,
    ) -> Result<Value> {
        let op = req(q, "op")?;
        let explained = match op {
            "slot.put" | "slot.delete" | "stage" | "paste-once" | "archive.restore" => true,
            "slot.get" | "history" | "get" | "config" | "archive.search" => false,
            _ => return Err(coded("invalid", "unknown agent operation")),
        };
        let agent = name(q, "agent")?;
        let purpose = if explained {
            stated_purpose(q)?
        } else {
            String::new()
        };
        let time = now();
        self.slots.prune(time);
        self.grants.retain(|_, until| *until > time);
        self.db
            .execute("DELETE FROM receipts WHERE created<=?", [time - WINDOW])?;
        self.stages.prune(time);
        // Log attempts before disclosure or mutation. Never persist payloads or search terms.
        self.db.execute(
            "INSERT INTO audit(created,op,agent,purpose) VALUES(?,?,?,?)",
            params![time, op, agent, purpose],
        )?;
        let attempt = self.db.last_insert_rowid();
        let result = self.agent_request(op, agent, &purpose, q, time, clock_ms);
        let (item, outcome) = match &result {
            Ok((_, item)) => (item.as_str(), "ok"),
            Err(e) => ("", code_of(e)),
        };
        let paste_id = result
            .as_ref()
            .ok()
            .and_then(|(reply, _)| reply["auditId"].as_str());
        self.db.execute(
            "UPDATE audit SET item=?,outcome=?,paste_id=? WHERE rowid=?",
            params![item, outcome, paste_id, attempt],
        )?;
        result.map(|(reply, _)| reply)
    }

    /// Check delivery fields, replay a repeated request, or run it.
    fn agent_request(
        &mut self,
        op: &str,
        agent: &str,
        purpose: &str,
        q: &Value,
        time: i64,
        clock_ms: impl Fn() -> i64,
    ) -> Result<(Value, String)> {
        let deadline = q["deadline"]
            .as_i64()
            .ok_or_else(|| coded("invalid", "missing deadline"))?;
        let request = uuid::Uuid::parse_str(req(q, "requestId")?)
            .map_err(|_| coded("invalid", "requestId must be a UUID"))?
            .to_string();
        check(
            deadline <= clock_ms() + MAX_DEADLINE_MS,
            "invalid",
            "deadline too far ahead",
        )?;
        check(
            clock_ms() <= deadline,
            "expired",
            "the request deadline passed before Draupnir could run it",
        )?;
        if !MUTATING.contains(&op) {
            return self.agent_op(op, agent, purpose, q, time);
        }
        let receipt = Receipt {
            agent: agent.into(),
            request,
            op: op.into(),
            fingerprint: fingerprint(&self.key, q)?,
            created: time,
        };
        if let Some(replayed) = receipt.find(&self.db)? {
            return Ok(replayed);
        }
        let kept: i64 = self
            .db
            .query_row("SELECT count(*) FROM receipts", [], |r| r.get(0))?;
        check(
            kept < MAX_RECEIPTS,
            "rate_limited",
            "too many agent requests in the last 15 minutes; try again later",
        )?;
        // A clip's receipt commits with the clip, so a crash leaves both or
        // neither.
        let with_clip = matches!(op, "stage" | "archive.restore");
        if with_clip {
            self.receipt = Some(receipt.clone());
        }
        let result = self.agent_op(op, agent, purpose, q, time);
        let unrecorded = self.receipt.take();
        let (reply, item) = result?;
        if with_clip {
            ensure!(unrecorded.is_none(), "the request was not recorded");
        } else {
            // Recorded before the reply leaves: a paste whose outcome is
            // unknown stays refused.
            let kept = (op != "paste-once").then_some(&reply);
            receipt.record(&self.db, kept, &item)?;
        }
        Ok((reply, item))
    }

    /// Run one agent operation. Returns the reply and the audited item.
    fn agent_op(
        &mut self,
        op: &str,
        agent: &str,
        purpose: &str,
        q: &Value,
        time: i64,
    ) -> Result<(Value, String)> {
        match op {
            "slot.put" => {
                let slot = name(q, "name")?;
                let reply = self.slots.put(
                    (agent.into(), slot.into()),
                    purpose,
                    agent_text(req(q, "text")?)?,
                )?;
                Ok((reply, slot.into()))
            }
            "slot.get" => {
                let slot = name(q, "name")?;
                let text = policy::visible(self.slots.read(agent, slot)?);
                Ok((json!({"text":text}), slot.into()))
            }
            "slot.delete" => {
                let slot = name(q, "name")?;
                let deleted = self.slots.0.remove(&(agent.into(), slot.into())).is_some();
                Ok((json!({"deleted":deleted}), slot.into()))
            }
            "stage" | "paste-once" => {
                let (text, slot) = if q.get("slot").is_some() {
                    check(q.get("text").is_none(), "invalid", "choose slot or text")?;
                    let slot = name(q, "slot")?;
                    (self.slots.read(agent, slot)?.to_owned(), slot)
                } else {
                    (agent_text(req(q, "text")?)?.to_owned(), "")
                };
                let text = Zeroizing::new(text);
                let class = policy::classify(&text);
                if op == "stage" {
                    // Staging creates synced history, so it takes ordinary text only.
                    check(
                        class == Class::Ordinary,
                        "refused",
                        "stage accepts ordinary text only; pipe secrets straight to paste-once",
                    )?;
                    self.stages.allow(agent)?;
                    let mut capture = json!({"kind":"text","text":text.as_str(),"source":"Draupnir",
                        "agent":agent,"purpose":purpose});
                    let result = self.capture(&capture, Origin::Local);
                    wipe(&mut capture);
                    let id = req(&result?, "id")?.to_owned();
                    self.stages.record(agent, time);
                    return Ok((json!({"id":id}), id));
                }
                let target = req(q, "target")?;
                let (app, window) = target
                    .rsplit_once('#')
                    .ok_or_else(|| coded("invalid", "expected application#window"))?;
                check(
                    target.len() <= 512
                        && !app.trim().is_empty()
                        && !app.contains(['/', '\\'])
                        && !app.contains(char::is_control)
                        && window.parse::<u64>().is_ok_and(|n| n != 0),
                    "invalid",
                    "invalid paste target",
                )?;
                // The shell must paste concealed text without showing or keeping it.
                let reply = json!({"inject":true,"auditId":uuid::Uuid::new_v4().to_string(),"text":text.as_str(),"target":target,
                    "concealed":class != Class::Ordinary});
                Ok((reply, slot.into()))
            }
            "history" => self.agent_history(None, time),
            "get" => self.agent_history(Some(req(q, "id")?), time),
            "config" => Ok((
                json!({
                    "retentionDays": self.days()?,
                    "vaultMLKEM768": self.kem.is_some(),
                    "recentItems": RECENT,
                    "recentSeconds": WINDOW,
                    "slotSeconds": WINDOW,
                    "slotBytes": MAX_INPUT,
                    "slotsPerAgent": PER_AGENT,
                    "stagesPerAgent": STAGES_PER_AGENT,
                }),
                String::new(),
            )),
            "archive.search" | "archive.restore" => {
                check(
                    self.grants
                        .get("archive")
                        .is_some_and(|until| *until > now()),
                    "refused",
                    "authorize archive access in Draupnir first",
                )?;
                if op == "archive.search" {
                    let query = agent_text(req(q, "query")?)?.trim();
                    check(
                        !query.is_empty() && query.len() <= 256,
                        "invalid",
                        "search terms are limited to 256 bytes",
                    )?;
                    let found =
                        self.archive_search(&json!({"query":query}), archive::Reader::Agent)?;
                    let ids = found["items"]
                        .as_array()
                        .context("invalid archive search reply")?
                        .iter()
                        .map(|item| s(item, "id"))
                        .collect::<Vec<_>>()
                        .join(",");
                    Ok((found, ids))
                } else {
                    let id = uuid::Uuid::parse_str(req(q, "id")?)
                        .map_err(|_| coded("invalid", "invalid archive ID"))?
                        .to_string();
                    let restored = self.archive_restore(&id, archive::Reader::Agent)?;
                    let id = req(&restored, "id")?.to_owned();
                    Ok((json!({"id":id}), id))
                }
            }
            _ => unreachable!("operation validated above"),
        }
    }

    fn agent_history(&self, requested: Option<&str>, time: i64) -> Result<(Value, String)> {
        // Bound by recency *before* filtering. Guessing an ID cannot widen this
        // set. Recency is when this device last saw a local copy, never the
        // synced date a copy on another device moves forward.
        let mut recent = self.db.prepare(
            "SELECT id FROM (SELECT id,visible FROM clips WHERE seen>?1 AND seen<=?2
             ORDER BY seen DESC,ord DESC LIMIT ?3) WHERE visible",
        )?;
        let mut ids = recent
            .query_map(params![time - WINDOW, time, RECENT], |r| {
                r.get::<_, String>(0)
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        for id in self.grants.keys() {
            if id != "archive" && !ids.contains(id) {
                ids.push(id.clone());
            }
        }
        let mut items = Vec::new();
        let mut shown = Vec::new();
        for id in ids {
            if requested.is_some_and(|wanted| wanted != id) {
                continue;
            }
            let Readable::Yes(created, text) = self.readable(&id)? else {
                continue;
            };
            let clean = policy::visible(&text);
            if requested.is_some() {
                return Ok((json!({"item":{"id":id,"created":created,"text":clean}}), id));
            }
            items.push(json!({"id":id,"created":created,"text":clean.chars().take(512).collect::<String>()}));
            shown.push(id);
            if items.len() == 100 {
                break;
            }
        }
        check(requested.is_none(), "not_found", "item unavailable")?;
        Ok((json!({"items":items}), shown.join(",")))
    }

    /// Record an action taken in the app itself. Its agent is empty, which no
    /// agent request can claim.
    fn audit_app(&self, op: &str, item: &str, result: &Result<()>) -> Result<()> {
        let outcome = result.as_ref().err().map_or("ok", code_of);
        self.db.execute(
            "INSERT INTO audit(created,op,agent,purpose,item,outcome) VALUES(?,?,'','',?,?)",
            params![now(), op, item, outcome],
        )?;
        Ok(())
    }

    /// Share one clip with agents for the next 15 minutes.
    pub fn grant(&mut self, id: &str) -> Result<Value> {
        let shareable = self.shareable(id);
        self.audit_app("grant", id, &shareable)?;
        shareable?;
        self.grants.insert(id.into(), now() + WINDOW);
        Ok(json!({}))
    }

    fn shareable(&self, id: &str) -> Result<()> {
        match self.readable(id)? {
            Readable::Yes(..) => Ok(()),
            Readable::No(code, message) => Err(coded(code, message)),
        }
    }

    /// Whether agents may read a clip's text, granted or recent: one rule for
    /// grants and reads. Rich text is read as its plain-text representation.
    /// The user's "Not a secret" overrides the detector; it never widens
    /// recency visibility, so such a clip reaches agents only by a grant.
    fn readable(&self, id: &str) -> Result<Readable> {
        let sql=format!("SELECT created,kind,private,{},CASE WHEN octet_length(text)<=?2 AND NOT private THEN text END
                         FROM clips WHERE id=?1", read_fields());
        let result = self
            .db
            .query_row(&sql, params![id, MAX_HISTORY_TEXT], |row| {
                Ok(
                    match read_rule(
                        row.get_ref(1)?.as_str()?,
                        row.get(3)?,
                        row.get(2)?,
                        row.get(4)?,
                    ) {
                        Ok(()) => Readable::Yes(row.get(0)?, Zeroizing::new(row.get(5)?)),
                        Err((code, message)) => Readable::No(code, message),
                    },
                )
            })
            .optional()?;
        Ok(result.unwrap_or(Readable::No("not_found", "clip not found")))
    }

    pub fn grant_archive(&mut self) -> Result<Value> {
        self.audit_app("grantArchive", "", &Ok(()))?;
        self.grants.insert("archive".into(), now() + WINDOW);
        Ok(json!({}))
    }

    pub fn revoke_grants(&mut self) -> Result<Value> {
        self.grants.clear();
        self.audit_app("revokeGrants", "", &Ok(()))?;
        Ok(json!({}))
    }

    /// The shell, never the agent pipe, reports the result of an approved paste.
    pub fn audit_outcome(&self, q: &Value) -> Result<Value> {
        let id = uuid::Uuid::parse_str(req(q, "auditId")?)
            .map_err(|_| coded("invalid", "invalid audit ID"))?
            .to_string();
        let delivery = req(q, "outcome")?;
        let code = match delivery {
            "delivered" | "not_requested" if q.get("code").is_none() => None,
            "refused" => {
                let code = req(q, "code")?;
                check(
                    code.len() <= 64
                        && code
                            .bytes()
                            .all(|c| c.is_ascii_lowercase() || c == b'_' || c.is_ascii_digit()),
                    "invalid",
                    "invalid refusal code",
                )?;
                Some(code)
            }
            _ => return Err(coded("invalid", "invalid paste outcome")),
        };
        let changed = self.db.execute(
            "UPDATE audit SET delivery=?,refusal=? WHERE paste_id=? AND delivery IS NULL",
            params![delivery, code, id],
        )?;
        if changed == 0 {
            check(
                self.db
                    .prepare("SELECT 1 FROM audit WHERE paste_id=?")?
                    .exists([id])?,
                "not_found",
                "paste approval not found",
            )?;
            return Err(coded("refused", "paste outcome already recorded"));
        }
        Ok(json!({}))
    }

    pub fn audit_log(&self) -> Result<Value> {
        let items = self
            .db
            .prepare("SELECT created,op,agent,purpose,item,outcome,delivery,refusal FROM audit ORDER BY rowid DESC LIMIT 100")?
            .query_map([], |r| {
                let mut item=json!({"created":r.get::<_,i64>(0)?,"op":r.get::<_,String>(1)?,
                    "agent":r.get::<_,String>(2)?,"purpose":r.get::<_,String>(3)?,
                    "item":r.get::<_,String>(4)?,"outcome":r.get::<_,String>(5)?});
                if let Some(delivery)=r.get::<_,Option<String>>(6)? {item["delivery"]=json!(delivery);}
                if let Some(code)=r.get::<_,Option<String>>(7)? {item["code"]=json!(code);}
                Ok(item)
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        Ok(json!({"items":items}))
    }

    /// Drop audit rows older than 90 days, and the oldest beyond a fixed cap
    /// so a flood of requests cannot grow the database without bound.
    pub(crate) fn prune_audit(&self, time: i64) -> Result<()> {
        self.db.execute(
            "DELETE FROM audit WHERE created<?",
            [time - AUDIT_DAYS * DAY],
        )?;
        self.db.execute(
            "DELETE FROM audit WHERE rowid<=(SELECT rowid FROM audit ORDER BY rowid DESC LIMIT 1 OFFSET ?)",
            [AUDIT_ROWS],
        )?;
        Ok(())
    }
}

/// An agent request as the CLI sends it.
#[cfg(test)]
pub(crate) fn request(q: Value) -> Value {
    request_at(q, now_ms())
}

#[cfg(test)]
fn request_at(mut q: Value, time_ms: i64) -> Value {
    q["deadline"] = json!(time_ms + 5_000);
    q["requestId"] = json!(uuid::Uuid::new_v4().to_string());
    q
}

#[cfg(test)]
mod tests {
    use super::*;

    fn call(store: &mut Store, q: Value) -> Result<Value> {
        store.agent(&request(q))
    }
    fn failure(result: Result<Value>) -> &'static str {
        code_of(&result.expect_err("expected a failure"))
    }
    fn audit(store: &Store) -> Value {
        store.audit_log().unwrap()["items"][0].clone()
    }
    /// A name that passes the format check but carries a token signature.
    fn token() -> String {
        format!("ghp_{}", "a1B2c3D4e5".repeat(4).split_at(36).0)
    }

    #[test]
    fn temporary_slots_never_persist_contents() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut put = json!({"op":"slot.put","agent":"writer","name":"draft","text":"prose"});
        assert_eq!(failure(call(&mut store, put.clone())), "invalid");
        put["purpose"] = json!("For review");
        call(&mut store, put)?;
        let metadata = store.slots.metadata();
        assert_eq!(metadata["items"][0]["bytes"], 5);
        assert_eq!(metadata["items"][0]["purpose"], "For review");
        assert!(metadata["items"][0].get("text").is_none());
        let read = json!({"op":"slot.get","agent":"writer","name":"draft"});
        assert_eq!(call(&mut store, read.clone())?["text"], "prose");
        let other = json!({"op":"slot.get","agent":"other","name":"draft"});
        assert_eq!(failure(call(&mut store, other)), "not_found");
        assert!(!store.db.prepare(
            "SELECT 1 FROM clips UNION ALL SELECT 1 FROM pending UNION ALL SELECT 1 FROM vault"
        )?.exists([])?);
        assert!(
            !store
                .db
                .prepare("SELECT 1 FROM audit WHERE purpose='prose' OR item='prose'")?
                .exists([])?
        );
        store.slots.0.values_mut().next().unwrap().created -= WINDOW;
        assert_eq!(failure(call(&mut store, read)), "not_found");
        assert!(store.slots.0.is_empty());
        Ok(())
    }

    #[test]
    fn slots_are_bounded_and_can_be_replaced_or_deleted() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut put = json!({"op":"slot.put","agent":"writer","purpose":"Notes","text":"a"});
        for index in 0..PER_AGENT {
            put["name"] = json!(index.to_string());
            call(&mut store, put.clone())?;
        }
        call(&mut store, put.clone())?;
        put["name"] = json!("extra");
        assert_eq!(failure(call(&mut store, put.clone())), "rate_limited");
        let drop = json!({"op":"slot.delete","agent":"writer","purpose":"Finished","name":"0"});
        assert_eq!(call(&mut store, drop)?["deleted"], true);
        call(&mut store, put.clone())?;
        put["text"] = json!("a".repeat(MAX_INPUT + 1));
        assert_eq!(failure(call(&mut store, put)), "too_large");
        Ok(())
    }

    #[test]
    fn no_privileged_fields_or_secret_history() -> Result<()> {
        let (_dir, mut store) = test_store();
        for op in [
            "edit",
            "delete",
            "retention",
            "grant",
            "capture",
            "paths",
            "open",
            "vault",
            "vaultChallenge",
            "checkVaultEnrollment",
            "reveal",
            "sync",
            "audit",
            "slots",
            "revokeGrants",
        ] {
            let q = json!({"op":op,"agent":"dev","purpose":"Notes"});
            assert_eq!(failure(call(&mut store, q)), "invalid", "{op}");
        }
        let stage = json!({"op":"stage","agent":"dev","purpose":"Notes","text":TEST_SECRET});
        assert_eq!(failure(call(&mut store, stage)), "refused");
        let q = json!({"op":"stage","agent":"dev","purpose":"Notes","text":"test","kind":"file",
            "source":"untrusted","pinned":true,"label":"fake","ocr":"injected","importId":"fake",
            "created":1000,"thumb":"fake"});
        let id = call(&mut store, q)?;
        let item = store.full(req(&id, "id")?)?;
        assert_eq!(item["kind"], "text");
        assert_eq!(item["label"], "");
        assert_eq!(item["pinned"], false);
        assert_eq!(item["ocr"], "");
        assert_eq!(item["source"], "Draupnir");
        assert_eq!(item["agent"], "dev");
        assert_eq!(item["purpose"], "Notes");
        assert_eq!(item["thumb"], false);
        assert!(item["created"].as_i64() > Some(1000));
        let config = call(&mut store, json!({"op":"config","agent":"dev","days":0}))?;
        assert_eq!(config["retentionDays"], 30);
        assert_eq!(config["stagesPerAgent"], STAGES_PER_AGENT);
        Ok(())
    }

    #[test]
    fn slots_refuse_secrets_and_paste_conceals_them() -> Result<()> {
        let (_dir, mut store) = test_store();
        // A slot name is self-asserted, so a slot never holds a secret.
        let put = json!({"op":"slot.put","agent":"dev","purpose":"Deploy","name":"key","text":TEST_SECRET});
        assert_eq!(failure(call(&mut store, put)), "refused");
        assert_eq!(store.slots.metadata()["items"], json!([]));
        let read = json!({"op":"slot.get","agent":"dev","name":"key"});
        assert_eq!(failure(call(&mut store, read)), "not_found");
        // Piped straight to paste-once, a secret is pasted concealed.
        let paste = json!({"op":"paste-once","agent":"dev","purpose":"Deploy","text":TEST_SECRET,"target":"Terminal#7"});
        let mut approved = call(&mut store, paste)?;
        approved.as_object_mut().unwrap().remove("auditId");
        assert_eq!(
            approved,
            json!({"inject":true,"text":TEST_SECRET,"target":"Terminal#7","concealed":true})
        );
        let stage = json!({"op":"stage","agent":"dev","purpose":"Deploy","text":TEST_SECRET});
        assert_eq!(failure(call(&mut store, stage)), "refused");
        assert!(!store.db.prepare("SELECT 1 FROM clips")?.exists([])?);
        Ok(())
    }

    #[test]
    fn paste_is_native_only_and_bound_to_a_window() -> Result<()> {
        let (_dir, mut store) = test_store();
        let put =
            json!({"op":"slot.put","agent":"dev","purpose":"Review","name":"a","text":"hello"});
        call(&mut store, put)?;
        let mut q = json!({"op":"paste-once","agent":"dev","purpose":"Review","slot":"a"});
        assert_eq!(failure(call(&mut store, q.clone())), "invalid");
        q["target"] = json!("Editor#0");
        assert_eq!(failure(call(&mut store, q.clone())), "invalid");
        q["target"] = json!("Editor#42");
        let mut approved = call(&mut store, q.clone())?;
        approved.as_object_mut().unwrap().remove("auditId");
        assert_eq!(
            approved,
            json!({"inject":true,"text":"hello","target":"Editor#42","concealed":false})
        );
        q["text"] = json!("extra");
        assert_eq!(failure(call(&mut store, q)), "invalid");
        assert!(!store.db.prepare("SELECT 1 FROM clips")?.exists([])?);
        Ok(())
    }

    #[test]
    fn agent_text_rejects_control_characters() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut put = json!({"op":"slot.put","agent":"dev","purpose":"Notes","name":"a"});
        for bad in ["\u{1b}[2J", "nul\0", "bell\u{7}", "c1\u{85}", ""] {
            put["text"] = json!(bad);
            assert_eq!(failure(call(&mut store, put.clone())), "invalid", "{bad:?}");
        }
        put["text"] = json!("tab\tline\r\nend");
        call(&mut store, put)?;
        Ok(())
    }

    #[test]
    fn names_and_purposes_are_checked_with_specific_codes() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut q =
            json!({"op":"slot.put","agent":"review.bot_2","purpose":"Notes","name":"a","text":"t"});
        call(&mut store, q.clone())?;
        for (agent, code) in [
            ("has space", "invalid"),
            ("", "invalid"),
            (&"a".repeat(65) as &str, "invalid"),
        ] {
            q["agent"] = json!(agent);
            assert_eq!(failure(call(&mut store, q.clone())), code, "{agent}");
        }
        q["agent"] = json!(token());
        assert_eq!(failure(call(&mut store, q.clone())), "refused");
        q["agent"] = json!("dev");
        // Invisible characters are removed; the visible purpose, including
        // the joiner inside an emoji sequence, is kept.
        q["purpose"] = json!("Fix \u{202e}typo\u{200b} 👩\u{200d}💻");
        call(&mut store, q.clone())?;
        assert_eq!(audit(&store)["purpose"], "Fix typo 👩\u{200d}💻");
        q["purpose"] = json!("two\nlines");
        assert_eq!(failure(call(&mut store, q.clone())), "invalid");
        q["purpose"] = json!(token());
        assert_eq!(failure(call(&mut store, q)), "refused");
        Ok(())
    }

    #[test]
    fn purposes_and_labels_must_be_ordinary_text() -> Result<()> {
        let (_dir, mut store) = test_store();
        // A password the signature check alone let through.
        let password = "Xk9#mPq2vL7nR4sTzW3e!Lp";
        assert!(!policy::signature(password));
        for q in [
            json!({"op":"stage","agent":"dev","purpose":password,"text":"ok"}),
            json!({"op":"slot.put","agent":"dev","purpose":password,"name":"a","text":"ok"}),
            json!({"op":"paste-once","agent":"dev","purpose":password,"text":"ok","target":"Editor#1"}),
        ] {
            assert_eq!(failure(call(&mut store, q.clone())), "refused", "{q}");
        }
        let note = json!({"kind":"text","text":"note","source":"editor","label":password});
        assert_eq!(failure(store.native("capture", &note)), "refused");
        let id = store.native(
            "capture",
            &json!({"kind":"text","text":"note","source":"editor"}),
        )?["id"]
            .clone();
        let edit = json!({"id":id,"label":password,"pinned":false});
        assert_eq!(failure(store.native("edit", &edit)), "refused");
        // Nothing recorded, stored or queued the refused value.
        let leaks: i64 = store.db.query_row(
            "SELECT (SELECT count(*) FROM audit WHERE purpose=?1 OR item=?1)
                  + (SELECT count(*) FROM clips WHERE purpose=?1 OR label=?1)",
            [password],
            |r| r.get(0),
        )?;
        assert_eq!(leaks, 0);
        // Purposes and labels that name credentials stay usable.
        let stage = json!({"op":"stage","agent":"dev","text":"ok",
            "purpose":"Rotate the staging API key and update the runbook"});
        call(&mut store, stage)?;
        store.native("edit", &json!({"id":id,"label":"API keys","pinned":false}))?;
        Ok(())
    }

    /// Cases the review reproduced, through the operations an agent and a
    /// shell use rather than the detector alone.
    #[test]
    fn detector_verdicts_hold_through_capture_stage_and_history() -> Result<()> {
        let (_dir, mut store) = test_store();
        let keys = pair();
        store.public = Some(key(req(&keys, "publicKey")?)?);
        let mut flagged: Vec<String> = [
            "postgres://demo:%24Demo42!@db.example.org/test",
            "https://example.org/login?token=DummY56!&redirect=https://example.org/",
            "otpauth://totp/Demo?secret=JBSWY3DPEHPK3PXP&issuer=example.org",
            "DATABASE=demo\nDB_PASSWORD=Demo.Clip42!\nPORT=8080",
            "{\"password\":\"$Demo42!\"}",
            "Huginn2026!",
        ]
        .map(String::from)
        .into();
        // Passwords from Draupnir's own generator across its whole range.
        for length in [64, 65, 80, 96, 128] {
            for _ in 0..8 {
                let id = store.native("generate", &json!({"length":length}))?["id"].clone();
                let access = json!({"privateKey":keys["privateKey"],"id":id});
                flagged.push(s(&store.native("reveal", &access)?["item"], "text").to_owned());
            }
        }
        for text in &flagged {
            let captured = store.native(
                "capture",
                &json!({"kind":"text","text":text,"source":"editor"}),
            )?;
            assert_ne!(captured["class"], "ordinary", "{text}");
            let stage = json!({"op":"stage","agent":"dev","purpose":"Notes","text":text});
            assert_eq!(failure(call(&mut store, stage)), "refused", "{text}");
        }
        let history = call(&mut store, json!({"op":"history","agent":"dev"}))?;
        assert_eq!(history["items"], json!([]));
        for text in [
            "https://example.org/path?nextPageToken=2",
            "x86_64-pc-windows-msvc",
            "cv-2026.pdf",
        ] {
            let captured = store.native(
                "capture",
                &json!({"kind":"text","text":text,"source":"editor"}),
            )?;
            assert_eq!(captured["class"], "ordinary", "{text}");
            let stage = json!({"op":"stage","agent":"dev","purpose":"Notes","text":text});
            let staged = call(&mut store, stage)?;
            let get = json!({"op":"get","agent":"dev","id":staged["id"]});
            assert_eq!(call(&mut store, get)?["item"]["text"], text);
        }
        Ok(())
    }

    #[test]
    fn deadlines_and_request_ids_make_retries_safe() -> Result<()> {
        let (_dir, mut store) = test_store();
        // Exercise the real validation and audit path without letting scheduling
        // or database latency consume the request's delivery window.
        let start = 1_700_000_000_000_i64;
        let make_request = |q| request_at(q, start);
        let send = |store: &mut Store, q: &Value| store.agent_with_deadline_clock(q, || start);
        let stage = json!({"op":"stage","agent":"dev","purpose":"Notes","text":"draft"});
        assert_eq!(failure(send(&mut store, &stage)), "invalid");
        let mut late = make_request(stage.clone());
        late["deadline"] = json!(start - 1);
        assert_eq!(failure(send(&mut store, &late)), "expired");
        assert!(!store.db.prepare("SELECT 1 FROM clips")?.exists([])?);
        assert_eq!(audit(&store)["outcome"], "expired");
        late["deadline"] = json!(start + MAX_DEADLINE_MS + 1);
        assert_eq!(failure(send(&mut store, &late)), "invalid");
        late["deadline"] = json!(start + 1_000);
        late["requestId"] = json!("not-a-uuid");
        assert_eq!(failure(send(&mut store, &late)), "invalid");
        // A retry gets the first reply; the stage happens once.
        let first = make_request(stage);
        let created = send(&mut store, &first)?;
        let mut retry = first.clone();
        retry["deadline"] = json!(start + 2_000);
        assert_eq!(send(&mut store, &retry)?, created);
        assert_eq!(audit(&store)["item"], created["id"]);
        assert_eq!(
            store
                .db
                .query_row("SELECT count(*) FROM clips", [], |r| r.get::<_, i64>(0))?,
            1
        );
        retry["text"] = json!("other");
        assert_eq!(failure(send(&mut store, &retry)), "invalid");
        // A paste is never injected twice.
        let paste = make_request(
            json!({"op":"paste-once","agent":"dev","purpose":"Notes","text":"hi","target":"Editor#1"}),
        );
        assert_eq!(send(&mut store, &paste)?["inject"], true);
        assert_eq!(failure(send(&mut store, &paste)), "refused");
        // Reads run again.
        let history = make_request(json!({"op":"history","agent":"dev"}));
        send(&mut store, &history)?;
        // Exactly at the deadline a read still runs. One millisecond later it expires.
        store.agent_with_deadline_clock(&history, || start + 5_000)?;
        assert_eq!(
            failure(store.agent_with_deadline_clock(&history, || start + 5_001)),
            "expired"
        );
        Ok(())
    }

    #[test]
    fn retries_stay_safe_across_a_restart() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let options = json!({"db":dir.path().join("db"),"blobs":dir.path().join("blobs"),
            "device":"test","key":b64([42;32])});
        let (mut store, _) = Store::open(&options)?;
        let stage =
            request(json!({"op":"stage","agent":"dev","purpose":"Notes","text":"draft words"}));
        let staged = store.agent(&stage)?;
        let paste = request(json!({"op":"paste-once","agent":"dev","purpose":"Notes",
            "text":"pasted words","target":"Editor#1"}));
        assert_eq!(store.agent(&paste)?["inject"], true);
        let slot = request(
            json!({"op":"slot.put","agent":"dev","purpose":"Notes","name":"s",
            "text":"slot words"}),
        );
        store.agent(&slot)?;
        // Receipts keep no payload.
        let stored: Vec<(Option<String>, String)> = store
            .db
            .prepare("SELECT reply,item FROM receipts")?
            .query_map([], |r| Ok((r.get(0)?, r.get(1)?)))?
            .collect::<rusqlite::Result<_>>()?;
        assert!(!format!("{stored:?}").contains("words"));
        drop(store);
        let (mut store, _) = Store::open(&options)?;
        // The stage replays with its first reply: one clip, one upload.
        assert_eq!(store.agent(&stage)?, staged);
        assert_eq!(audit(&store)["item"], staged["id"]);
        for table in ["clips", "pending"] {
            let rows: i64 =
                store
                    .db
                    .query_row(&format!("SELECT count(*) FROM {table}"), [], |r| r.get(0))?;
            assert_eq!(rows, 1, "{table}");
        }
        // A paste whose outcome is unknown is never injected again.
        assert_eq!(failure(store.agent(&paste)), "refused");
        // The slot is gone with the restart, so its request runs again.
        let get = json!({"op":"slot.get","agent":"dev","name":"s"});
        assert_eq!(failure(call(&mut store, get.clone())), "not_found");
        store.agent(&slot)?;
        assert_eq!(call(&mut store, get)?["text"], "slot words");
        Ok(())
    }

    #[test]
    fn receipts_are_bounded_without_losing_one() -> Result<()> {
        let (_dir, mut store) = test_store();
        let stage = request(json!({"op":"stage","agent":"dev","purpose":"Notes","text":"first"}));
        let staged = store.agent(&stage)?;
        // As if the table were full of unexpired receipts.
        store.db.execute(
            "INSERT INTO receipts SELECT 'other',request||n,op,fingerprint,created,reply,item
             FROM receipts, (WITH RECURSIVE k(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM k WHERE n<?)
             SELECT n FROM k)",
            [MAX_RECEIPTS - 1],
        )?;
        let next = request(json!({"op":"stage","agent":"dev","purpose":"Notes","text":"second"}));
        assert_eq!(failure(store.agent(&next)), "rate_limited");
        // Every kept receipt still answers its retry.
        assert_eq!(store.agent(&stage)?, staged);
        // Expired receipts make room.
        store.db.execute(
            "UPDATE receipts SET created=created-? WHERE agent='other'",
            [WINDOW],
        )?;
        store.agent(&next)?;
        Ok(())
    }

    #[test]
    fn stage_is_rate_limited_per_agent() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut stage = json!({"op":"stage","agent":"busy","purpose":"Notes"});
        for index in 0..STAGES_PER_AGENT {
            stage["text"] = json!(format!("draft {index}"));
            call(&mut store, stage.clone())?;
        }
        stage["text"] = json!("one more");
        assert_eq!(failure(call(&mut store, stage.clone())), "rate_limited");
        assert_eq!(audit(&store)["outcome"], "rate_limited");
        stage["agent"] = json!("other");
        call(&mut store, stage)?;
        for times in store.stages.0.values_mut() {
            times.iter_mut().for_each(|time| *time -= WINDOW);
        }
        let again = json!({"op":"stage","agent":"busy","purpose":"Notes","text":"later"});
        call(&mut store, again)?;
        Ok(())
    }

    #[test]
    fn history_bypasses_no_filter_and_returns_no_ocr() -> Result<()> {
        let (_dir, mut store) = test_store();
        let sample = json!({"kind":"text","source":"editor","text":"a\u{202e}b","ocr":"hidden"});
        let id = store.capture(&sample, Origin::Native)?["id"].clone();
        let get = json!({"op":"get","agent":"dev","id":id});
        let history = json!({"op":"history","agent":"dev","limit":200});
        let item = call(&mut store, get.clone())?["item"].clone();
        assert_eq!(item["text"], "ab");
        assert!(item.get("ocr").is_none());
        assert_eq!(audit(&store)["item"], id);
        store
            .db
            .execute("UPDATE clips SET seen=?", [now() - WINDOW])?;
        assert_eq!(failure(call(&mut store, get.clone())), "not_found");
        store.db.execute("UPDATE clips SET seen=?", [now()])?;
        store.db.execute("UPDATE clips SET seen=seen-1", [])?;
        // Ten newer local copies push it out of the window.
        for index in 0..RECENT {
            let other = json!({"kind":"text","source":"editor","text":format!("newer {index}")});
            store.capture(&other, Origin::Native)?;
        }
        let shown = |reply: Value| -> Vec<Value> {
            reply["items"]
                .as_array()
                .unwrap()
                .iter()
                .map(|i| i["id"].clone())
                .collect()
        };
        let recent = shown(call(&mut store, history.clone())?);
        assert_eq!(recent.len(), RECENT as usize);
        assert!(!recent.contains(&id));
        assert_eq!(failure(call(&mut store, get.clone())), "not_found");
        let id = id.as_str().unwrap();
        store.native("grant", &json!({"id":id}))?;
        assert_eq!(call(&mut store, get.clone())?["item"]["text"], "ab");
        assert!(shown(call(&mut store, history)?).contains(&json!(id)));
        store.native("revokeGrants", &json!({}))?;
        assert_eq!(failure(call(&mut store, get)), "not_found");
        Ok(())
    }

    #[test]
    fn only_a_local_copy_opens_the_agent_read_window() -> Result<()> {
        let (_dir, mut store) = test_store();
        let history = |store: &mut Store| -> Result<Vec<Value>> {
            Ok(call(store, json!({"op":"history","agent":"dev"}))?["items"]
                .as_array()
                .unwrap()
                .iter()
                .map(|item| item["id"].clone())
                .collect())
        };
        let note = json!({"kind":"text","source":"editor","text":"ordinary locally aged"});
        let id = store.native("capture", &note)?["id"].clone();
        store.db.execute(
            "UPDATE clips SET created=created-7200,seen=seen-7200 WHERE id=?",
            [id.as_str()],
        )?;
        assert_eq!(history(&mut store)?, Vec::<Value>::new());
        // A repeated copy on another device moves the synced date forward
        // here, exactly as sync applies it; that is no local copy.
        store.db.execute(
            "UPDATE clips SET created=max(created,?) WHERE id=?",
            params![now(), id.as_str()],
        )?;
        assert_eq!(history(&mut store)?, Vec::<Value>::new());
        // Nor is a copy that arrived through the system from another device.
        let universal =
            json!({"kind":"text","source":"editor","text":"ordinary locally aged","remote":true});
        assert_eq!(store.native("capture", &universal)?["id"], id);
        assert_eq!(history(&mut store)?, Vec::<Value>::new());
        // A copy made here is, also of a clip that came from a peer.
        assert_eq!(store.native("capture", &note)?["id"], id);
        assert_eq!(history(&mut store)?, [id]);
        let synced = json!({"kind":"text","source":"editor","text":"from a peer","created":now(),
            "id":uuid::Uuid::new_v4().to_string(),"device":"pc"});
        let synced = store.capture(&synced, Origin::Remote)?["id"].clone();
        assert!(!history(&mut store)?.contains(&synced));
        let copied = json!({"kind":"text","source":"editor","text":"from a peer"});
        assert_eq!(store.native("capture", &copied)?["id"], synced);
        assert_eq!(history(&mut store)?[0], synced);
        Ok(())
    }

    #[test]
    fn rich_text_is_read_as_plain_text() -> Result<()> {
        let (_dir, mut store) = test_store();
        let data =
            json!({"kind":"html","source":"editor","text":"shared","data":b64(b"<b>shared</b>")});
        let id = store.capture(&data, Origin::Native)?["id"].clone();
        let item = call(
            &mut store,
            json!({"op":"get","agent":"dev","id":id,"mode":"original"}),
        )?;
        assert_eq!(item["item"]["text"], "shared");
        assert!(item["item"].get("data").is_none());
        let image = json!({"kind":"png","source":"screen","text":"caption","data":b64(b"png")});
        let image = store.capture(&image, Origin::Native)?["id"].clone();
        assert_eq!(
            failure(store.native("grant", &json!({"id":image}))),
            "refused"
        );
        assert_eq!(audit(&store)["outcome"], "refused");
        Ok(())
    }

    #[test]
    fn private_and_secret_clips_never_reach_agents() -> Result<()> {
        let (_dir, mut store) = test_store();
        let private = store.capture(
            &json!({"kind":"text","source":"editor","text":format!("{TEST_SECRET}\nmore")}),
            Origin::Native,
        )?;
        assert_eq!(private["class"], "secret");
        store.public = None;
        let private = store.capture(
            &json!({"kind":"text","source":"editor","text":format!("{TEST_SECRET}\nkept")}),
            Origin::Native,
        )?;
        assert_eq!(private["class"], "private");
        let id = req(&private, "id")?;
        assert_eq!(failure(store.native("grant", &private)), "refused");
        // Even a forced grant and visibility flag cannot disclose it.
        store.db.execute("UPDATE clips SET visible=1", [])?;
        store.grants.insert(id.into(), now() + WINDOW);
        assert_eq!(
            call(&mut store, json!({"op":"history","agent":"dev"}))?["items"],
            json!([])
        );
        assert_eq!(
            failure(call(&mut store, json!({"op":"get","agent":"dev","id":id}))),
            "not_found"
        );
        Ok(())
    }

    #[test]
    fn grantability_is_generation_bound_and_uses_utf8_bytes() -> Result<()> {
        let (_dir, mut db) = test_store();
        let bytes = "é ".repeat(44_000);
        let id = db.native(
            "capture",
            &json!({"kind":"text","text":bytes,"source":"app"}),
        )?["id"]
            .clone();
        assert_eq!(db.list(&json!({}))?["items"][0]["grantable"], false);
        assert_eq!(failure(db.native("grant", &json!({"id":id}))), "too_large");
        let safe = db.native(
            "capture",
            &json!({"kind":"text","text":"ordinary","source":"app"}),
        )?["id"]
            .clone();
        db.db.execute("UPDATE clips SET checked=0", [])?;
        assert_eq!(db.list(&json!({}))?["items"][0]["grantable"], false);
        assert_eq!(failure(db.native("grant", &json!({"id":safe}))), "refused");
        db.reclassify()?;
        assert_eq!(db.list(&json!({}))?["items"][0]["grantable"], true);
        let remote = json!({"kind":"text","text":"Huginn2026!","source":"app","device":"peer","id":uuid::Uuid::new_v4().to_string()});
        db.capture(&remote, Origin::Remote)?;
        assert_eq!(db.list(&json!({}))?["items"][0]["grantable"], false);
        assert_eq!(
            failure(db.native("grant", &json!({"id":remote["id"]}))),
            "refused"
        );
        Ok(())
    }

    #[test]
    fn contract_list_grantability_agrees_with_grant_on_full_text() -> Result<()> {
        let (_dir, mut db) = test_store();
        for q in [
            json!({"kind":"text","text":"read me","source":"editor"}),
            json!({"kind":"png","data":b64(b"pixels"),"text":"caption","source":"app"}),
            json!({"kind":"text","text":"long note ".repeat(14000),"source":"editor"}),
            json!({"kind":"text","text":"Huginn2026!","source":"app"}),
        ] {
            db.native("capture", &q)?;
        }
        let private = db.native("list", &json!({"board":"private"}))?["items"][0]["id"].clone();
        for declassify in [false, true] {
            if declassify {
                db.native("declassify", &json!({"id":private}))?;
            }
            let rows = db.native("list", &json!({}))?;
            assert_eq!(rows["items"].as_array().unwrap().len(), 4);
            for item in rows["items"].as_array().unwrap() {
                let allowed = db.native("grant", &json!({"id":item["id"]})).is_ok();
                assert_eq!(item["grantable"], allowed);
                if item["id"] == private {
                    assert_eq!(allowed, declassify);
                }
            }
        }
        Ok(())
    }

    #[test]
    fn contract_paste_audits_approval_and_exactly_one_native_outcome() -> Result<()> {
        let (_dir, mut db) = test_store();
        let mut paste = request(
            json!({"op":"paste-once","agent":"alpha","purpose":"Test","target":"Window#42","text":"clipboard body"}),
        );
        for (agent, delivery) in [
            ("alpha", "delivered"),
            ("beta", "not_requested"),
            ("gamma", "refused"),
        ] {
            paste["agent"] = json!(agent);
            let approval = db.agent(&paste)?;
            let id = req(&approval, "auditId")?;
            assert_eq!(audit(&db)["outcome"], "ok");
            assert!(audit(&db).get("delivery").is_none());
            let mut q = json!({"op":"auditOutcome","auditId":id,"outcome":delivery});
            assert_eq!(failure(db.agent(&q)), "invalid");
            if delivery == "refused" {
                assert_eq!(failure(db.native("auditOutcome", &q)), "invalid");
                q["code"] = json!("clipboard body");
                assert_eq!(failure(db.native("auditOutcome", &q)), "invalid");
                q["code"] = json!("target_changed");
            }
            assert_eq!(db.native("auditOutcome", &q)?, json!({}));
            assert_eq!(
                failure(db.native("auditOutcome", &json!({"auditId":id,"outcome":"delivered"}))),
                "refused"
            );
            let row = audit(&db);
            assert_eq!(row["delivery"], delivery);
            assert_eq!(row["code"], q["code"]);
            assert_eq!(row["outcome"], "ok");
            assert!(
                !row.to_string().contains("clipboard body") && !row.to_string().contains("Window")
            );
        }
        assert_eq!(
            failure(db.native(
                "auditOutcome",
                &json!({"auditId":uuid::Uuid::new_v4().to_string(),"outcome":"delivered"})
            )),
            "not_found"
        );
        Ok(())
    }

    #[test]
    fn grants_and_reads_share_one_rule_and_honour_not_a_secret() -> Result<()> {
        let (_dir, mut store) = test_store();
        let get =
            |store: &mut Store, id: &Value| call(store, json!({"op":"get","agent":"dev","id":id}));
        // Text agents cannot receive cannot be granted either.
        let large = json!({"kind":"text","source":"editor","remote":true,
            "text":"normal text ".repeat(12_000)});
        let large = store.native("capture", &large)?["id"].clone();
        assert_eq!(
            failure(store.native("grant", &json!({"id":large}))),
            "too_large"
        );
        assert_eq!(audit(&store)["outcome"], "too_large");
        assert_eq!(failure(get(&mut store, &large)), "not_found");
        // "Not a secret" lets the user share a password-shaped clip by a
        // grant, never through recency.
        let shaped = json!({"kind":"text","source":"editor","text":"Huginn2026!"});
        let shaped = store.native("capture", &shaped)?;
        assert_eq!(shaped["class"], "private");
        let id = shaped["id"].clone();
        assert_eq!(failure(store.native("grant", &json!({"id":id}))), "refused");
        store.native("declassify", &json!({"id":id}))?;
        assert_eq!(failure(get(&mut store, &id)), "not_found");
        store.native("grant", &json!({"id":id}))?;
        assert_eq!(get(&mut store, &id)?["item"]["text"], "Huginn2026!");
        // A rescue from the vault is the same declaration.
        let keys = pair();
        store.public = Some(key(req(&keys, "publicKey")?)?);
        let vaulted = json!({"kind":"text","source":"editor","text":TEST_SECRET});
        let vaulted = store.native("capture", &vaulted)?;
        let rescued = store.native(
            "rescue",
            &json!({"privateKey":keys["privateKey"],"id":vaulted["id"]}),
        )?;
        assert_eq!(failure(get(&mut store, &rescued["id"])), "not_found");
        store.native("grant", &json!({"id":rescued["id"]}))?;
        assert_eq!(
            get(&mut store, &rescued["id"])?["item"]["text"],
            TEST_SECRET
        );
        Ok(())
    }

    #[test]
    fn archive_search_audits_the_ids_it_returns() -> Result<()> {
        let (root, mut store) = test_store();
        store.paths(&json!({"blobs":store.blobs,"archive":root.path().join("archive")}))?;
        let mut ids = Vec::new();
        for text in ["archived alpha note", "archived beta note"] {
            let clip = store.native(
                "capture",
                &json!({"kind":"text","source":"editor","text":text}),
            )?;
            store.archive_one(req(&clip, "id")?)?;
            ids.push(s(&clip, "id").to_owned());
        }
        store.native("grantArchive", &json!({}))?;
        let search = json!({"op":"archive.search","agent":"dev","query":"archived"});
        let found = call(&mut store, search)?;
        let returned: Vec<_> = found["items"]
            .as_array()
            .unwrap()
            .iter()
            .map(|item| s(item, "id"))
            .collect();
        assert_eq!(returned.len(), 2);
        assert_eq!(audit(&store)["item"], returned.join(","));
        Ok(())
    }

    #[test]
    fn archive_requires_gui_authorization() -> Result<()> {
        let (_dir, mut store) = test_store();
        for op in ["archive.search", "archive.restore"] {
            store.grants.insert("archive".into(), now());
            let q = json!({"op":op,"agent":"dev","purpose":"Review","query":"text","grant":true});
            assert_eq!(failure(call(&mut store, q)), "refused");
        }
        Ok(())
    }

    #[test]
    fn the_audit_log_records_app_actions_and_is_pruned() -> Result<()> {
        let (_dir, mut store) = test_store();
        store.native("grantArchive", &json!({}))?;
        assert_eq!(audit(&store)["op"], "grantArchive");
        assert_eq!(audit(&store)["agent"], "");
        assert_eq!(
            failure(store.native("grant", &json!({"id":"missing"}))),
            "not_found"
        );
        assert_eq!(audit(&store)["outcome"], "not_found");
        store.native("revokeGrants", &json!({}))?;
        assert_eq!(audit(&store)["op"], "revokeGrants");
        assert!(store.grants.is_empty());
        let time = now();
        store.db.execute(
            "INSERT INTO audit(created,op,agent,purpose) VALUES(?,'history','old','')",
            [time - AUDIT_DAYS * DAY - 1],
        )?;
        store.prune_audit(time)?;
        assert!(
            !store
                .db
                .prepare("SELECT 1 FROM audit WHERE agent='old'")?
                .exists([])?
        );
        store.db.execute_batch(&format!(
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<{})
             INSERT INTO audit(created,op,agent,purpose) SELECT {time},'history','flood','' FROM n",
            AUDIT_ROWS + 10
        ))?;
        store.prune_audit(time)?;
        let rows: i64 = store
            .db
            .query_row("SELECT count(*) FROM audit", [], |r| r.get(0))?;
        assert_eq!(rows, AUDIT_ROWS);
        Ok(())
    }
}
