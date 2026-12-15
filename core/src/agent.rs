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
/// Replies kept for retries of the same request within [`WINDOW`].
const MAX_REPLIES: usize = 4096;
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
    /// The text may be a secret, so the app never displays it.
    concealed: bool,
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
                    "expires":slot.created+WINDOW,"bytes":slot.text.len(),"concealed":slot.concealed})
            })
            .collect();
        json!({"items":items})
    }

    fn put(&mut self, key: (String, String), purpose: &str, text: &str) -> Result<Value> {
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
                concealed: policy::classify(text) != Class::Ordinary,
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

struct Reply {
    created: i64,
    op: String,
    fingerprint: [u8; 32],
    /// None for a paste: its text is never kept, and it must not be injected twice.
    value: Option<Value>,
}

/// Replies to recent mutating requests, by agent and request ID.
#[derive(Default)]
pub struct Replies(HashMap<(String, String), Reply>);

impl Replies {
    fn prune(&mut self, time: i64) {
        self.0.retain(|_, reply| reply.created + WINDOW > time);
    }

    fn find(
        &self,
        key: &(String, String),
        op: &str,
        fingerprint: &[u8; 32],
    ) -> Result<Option<Value>> {
        let Some(reply) = self.0.get(key) else {
            return Ok(None);
        };
        check(
            reply.op == op && &reply.fingerprint == fingerprint,
            "invalid",
            "requestId was already used for a different request",
        )?;
        reply.value.clone().map(Some).ok_or_else(|| {
            coded(
                "refused",
                "this request was already delivered for pasting; check the destination before pasting again",
            )
        })
    }

    fn record(&mut self, key: (String, String), reply: Reply) {
        if self.0.len() >= MAX_REPLIES
            && let Some(oldest) = self
                .0
                .iter()
                .min_by_key(|(_, reply)| reply.created)
                .map(|(key, _)| key.clone())
        {
            self.0.remove(&oldest);
        }
        self.0.insert(key, reply);
    }
}

/// Identity of a request apart from its delivery fields, so a retry is
/// recognised and a reused ID with different content is not.
fn fingerprint(q: &Value) -> Result<[u8; 32]> {
    let mut fields = q.as_object().context("invalid request")?.clone();
    fields.remove("deadline");
    fields.remove("requestId");
    let mut hasher = blake3::Hasher::new_derive_key("Draupnir agent request v1");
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
    check(
        !policy::signature(&value),
        "refused",
        "purpose looks like a credential",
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
        self.replies.prune(time);
        self.stages.prune(time);
        // Log attempts before disclosure or mutation. Never persist payloads or search terms.
        self.db.execute(
            "INSERT INTO audit(created,op,agent,purpose) VALUES(?,?,?,?)",
            params![time, op, agent, purpose],
        )?;
        let attempt = self.db.last_insert_rowid();
        let result = self.agent_request(op, agent, &purpose, q, time);
        let (item, outcome) = match &result {
            Ok((_, item)) => (item.as_str(), "ok"),
            Err(e) => ("", code_of(e)),
        };
        self.db.execute(
            "UPDATE audit SET item=?,outcome=? WHERE rowid=?",
            params![item, outcome, attempt],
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
    ) -> Result<(Value, String)> {
        let deadline = q["deadline"]
            .as_i64()
            .ok_or_else(|| coded("invalid", "missing deadline"))?;
        let request = uuid::Uuid::parse_str(req(q, "requestId")?)
            .map_err(|_| coded("invalid", "requestId must be a UUID"))?
            .to_string();
        check(
            deadline <= now_ms() + MAX_DEADLINE_MS,
            "invalid",
            "deadline too far ahead",
        )?;
        check(
            now_ms() <= deadline,
            "expired",
            "the request deadline passed before Draupnir could run it",
        )?;
        if !MUTATING.contains(&op) {
            return self.agent_op(op, agent, purpose, q, time);
        }
        let key = (agent.to_owned(), request);
        let fingerprint = fingerprint(q)?;
        if let Some(reply) = self.replies.find(&key, op, &fingerprint)? {
            return Ok((reply, "replayed".into()));
        }
        let (reply, item) = self.agent_op(op, agent, purpose, q, time)?;
        let kept = (op != "paste-once").then(|| reply.clone());
        self.replies.record(
            key,
            Reply {
                created: time,
                op: op.into(),
                fingerprint,
                value: kept,
            },
        );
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
                        "stage accepts ordinary text only; use a slot and paste-once for secrets",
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
                let reply = json!({"inject":true,"text":text.as_str(),"target":target,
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
                    Ok((self.archive_search(&json!({"query":query}))?, String::new()))
                } else {
                    let id = uuid::Uuid::parse_str(req(q, "id")?)
                        .map_err(|_| coded("invalid", "invalid archive ID"))?
                        .to_string();
                    let restored = self.archive_restore(&json!({"id":id}))?;
                    check(
                        restored["class"] == "ordinary",
                        "refused",
                        "the archived item is not ordinary text",
                    )?;
                    let id = req(&restored, "id")?.to_owned();
                    Ok((json!({"id":id}), id))
                }
            }
            _ => unreachable!("operation validated above"),
        }
    }

    fn agent_history(&self, requested: Option<&str>, time: i64) -> Result<(Value, String)> {
        // Bound by recency *before* filtering. Guessing an ID cannot widen this set.
        let mut recent = self.db.prepare(
            "SELECT id FROM (SELECT id,visible FROM clips WHERE created>?1 AND created<=?2
             ORDER BY created DESC,rowid DESC LIMIT ?3) WHERE visible",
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
        // Rich text is read as its plain-text representation.
        let mut read = self.db.prepare(
            "SELECT created,kind,text,private FROM clips WHERE id=?1
             AND length(CAST(text AS BLOB)) BETWEEN 1 AND ?2",
        )?;
        let mut items = Vec::new();
        let mut shown = Vec::new();
        for id in ids {
            if requested.is_some_and(|wanted| wanted != id) {
                continue;
            }
            let Some((created, kind, text, private)) = read
                .query_row(params![id, MAX_HISTORY_TEXT], |r| {
                    Ok((
                        r.get::<_, i64>(0)?,
                        r.get::<_, String>(1)?,
                        Zeroizing::new(r.get::<_, String>(2)?),
                        r.get::<_, bool>(3)?,
                    ))
                })
                .optional()?
            else {
                continue;
            };
            if private
                || !store::READABLE.contains(&kind.as_str())
                || policy::classify(&text) != Class::Ordinary
            {
                continue;
            }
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
        let (kind, text, private): (String, Zeroizing<String>, bool) = store::found(
            self.db.query_row(
                "SELECT kind,text,private FROM clips WHERE id=?",
                [id],
                |r| Ok((r.get(0)?, Zeroizing::new(r.get(1)?), r.get(2)?)),
            ),
            "clip",
        )?;
        check(!private, "refused", "private clips cannot be shared")?;
        check(
            store::READABLE.contains(&kind.as_str()),
            "refused",
            "only text can be shared",
        )?;
        check(
            policy::classify(&text) == Class::Ordinary,
            "refused",
            "this clip may contain a secret and cannot be shared",
        )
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

    pub fn audit_log(&self) -> Result<Value> {
        let items = self
            .db
            .prepare("SELECT created,op,agent,purpose,item,outcome FROM audit ORDER BY rowid DESC LIMIT 100")?
            .query_map([], |r| {
                Ok(json!({"created":r.get::<_,i64>(0)?,"op":r.get::<_,String>(1)?,
                    "agent":r.get::<_,String>(2)?,"purpose":r.get::<_,String>(3)?,
                    "item":r.get::<_,String>(4)?,"outcome":r.get::<_,String>(5)?}))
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
pub(crate) fn request(mut q: Value) -> Value {
    q["deadline"] = json!(now_ms() + 5_000);
    q["requestId"] = json!(uuid::Uuid::new_v4().to_string());
    q
}
