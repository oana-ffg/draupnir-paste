//! Narrow IPC surface. Only pass explicitly constructed requests to native operations.
use super::*;
use rusqlite::{OptionalExtension, params};
use std::collections::BTreeMap;
use zeroize::Zeroizing;

const WINDOW: i64 = 15 * 60;
const RECENT: i64 = 10;
const MAX_INPUT: usize = 64 * 1024;
// Leave room in the 1 MiB reply for worst-case JSON escaping and the envelope.
const MAX_HISTORY_TEXT: i64 = 128 * 1024;
const MAX_SLOTS: usize = 64;
const PER_AGENT: usize = 8;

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

    fn put(&mut self, key: (String, String), purpose: &str, text: &str) -> Result<Value> {
        if !self.0.contains_key(&key) {
            ensure!(
                self.0.len() < MAX_SLOTS
                    && self.0.keys().filter(|(agent, _)| agent == &key.0).count() < PER_AGENT,
                "slot limit reached"
            );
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
            .context("slot missing or expired")?;
        Ok(&slot.text)
    }
}

fn name<'a>(q: &'a Value, key: &str) -> Result<&'a str> {
    let value = req(q, key)?;
    ensure!(
        (1..=64).contains(&value.len())
            && value
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || b"._-".contains(&c))
            && policy::classify(value) != policy::Class::Secret,
        "invalid agent or slot name"
    );
    Ok(value)
}

fn purpose(q: &Value) -> Result<&str> {
    let value = req(q, "purpose")?.trim();
    ensure!(
        !value.is_empty()
            && value.len() <= 256
            && !value.contains(char::is_control)
            && policy::visible(value) == value
            && policy::classify(value) != policy::Class::Secret,
        "invalid or sensitive purpose"
    );
    Ok(value)
}

fn ordinary(text: &str) -> Result<&str> {
    ensure!(
        !text.is_empty() && text.len() <= MAX_INPUT && !text.contains('\0'),
        "invalid or oversized text"
    );
    ensure!(
        policy::classify(text) != policy::Class::Secret,
        "sensitive content refused"
    );
    Ok(text)
}

impl Store {
    pub fn agent(&mut self, q: &Value) -> Result<Value> {
        let op = req(q, "op")?;
        let agent = name(q, "agent")?;
        let purpose = match op {
            "slot.put" | "slot.delete" | "stage" | "paste-once" | "archive.restore" => purpose(q)?,
            "slot.get" | "history" | "get" | "config" | "archive.search" => "",
            _ => anyhow::bail!("unknown agent operation"),
        };
        let time = now();
        self.slots.prune(time);
        self.grants.retain(|_, until| *until > time);
        // Log attempts before disclosure or mutation. Never persist payloads or search terms.
        self.db.execute(
            "INSERT INTO audit(created,op,agent,purpose) VALUES(?,?,?,?)",
            params![time, op, agent, purpose],
        )?;
        match op {
            "slot.put" => self.slots.put(
                (agent.into(), name(q, "name")?.into()),
                purpose,
                ordinary(req(q, "text")?)?,
            ),
            "slot.get" => {
                Ok(json!({"text":policy::visible(self.slots.read(agent,name(q,"name")?)?)}))
            }
            "slot.delete" => {
                let key = (agent.into(), name(q, "name")?.into());
                Ok(json!({"deleted":self.slots.0.remove(&key).is_some()}))
            }
            "stage" | "paste-once" => {
                let text = if q.get("slot").is_some() {
                    ensure!(q.get("text").is_none(), "choose slot or text");
                    self.slots.read(agent, name(q, "slot")?)?
                } else {
                    ordinary(req(q, "text")?)?
                };
                if op == "stage" {
                    let capture = json!({"kind":"text","text":text,"source":"Draupnir","agent":agent,"purpose":purpose});
                    let result = self.capture(&capture, Origin::Local)?;
                    return Ok(json!({"id":req(&result,"id")?}));
                }
                let target = req(q, "target")?;
                let (app, window) = target
                    .rsplit_once('#')
                    .context("expected application#window")?;
                ensure!(
                    target.len() <= 512
                        && !app.trim().is_empty()
                        && !app.contains(['/', '\\'])
                        && !app.contains(char::is_control)
                        && window.parse::<u64>().is_ok_and(|n| n != 0),
                    "invalid paste target"
                );
                Ok(json!({"inject":true,"text":text,"target":target}))
            }
            "history" => self.agent_history(None, time),
            "get" => self.agent_history(Some(req(q, "id")?), time),
            "config" => Ok(json!({
                "retentionDays": self.days()?,
                "vaultMLKEM768": self.kem.is_some(),
                "recentItems": RECENT,
                "recentSeconds": WINDOW,
                "slotSeconds": WINDOW,
                "slotBytes": MAX_INPUT,
                "slotsPerAgent": PER_AGENT,
            })),
            "archive.search" | "archive.restore" => {
                ensure!(
                    self.grants
                        .get("archive")
                        .is_some_and(|until| *until > now()),
                    "authorize archive access in Draupnir first"
                );
                if op == "archive.search" {
                    let query = ordinary(req(q, "query")?)?.trim();
                    ensure!(
                        !query.is_empty() && query.len() <= 256,
                        "invalid search term"
                    );
                    self.archive_search(&json!({"query":query}))
                } else {
                    let id = uuid::Uuid::parse_str(req(q, "id")?)?.to_string();
                    let restored = self.archive_restore(&json!({"id":id}))?;
                    ensure!(restored["sensitive"] != true, "sensitive content refused");
                    Ok(json!({"id":req(&restored,"id")?}))
                }
            }
            _ => unreachable!("operation validated above"),
        }
    }

    fn agent_history(&self, requested: Option<&str>, time: i64) -> Result<Value> {
        // Bound by recency *before* filtering. Guessing an ID cannot widen this set.
        let mut recent = self.db.prepare(
            "SELECT id FROM (SELECT id,visible,remote,kind FROM clips WHERE created>?1 AND created<=?2
             ORDER BY created DESC,rowid DESC LIMIT ?3)
             WHERE visible=1 AND remote=0 AND kind IN ('text','url','color')",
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
        let mut read = self.db.prepare(
            "SELECT created,text FROM clips WHERE id=?1 AND kind IN ('text','url','color','html','rtf')
             AND length(CAST(text AS BLOB)) BETWEEN 1 AND ?2",
        )?;
        let mut items = Vec::new();
        for id in ids {
            if requested.is_some_and(|wanted| wanted != id) {
                continue;
            }
            let Some((created, text)) = read
                .query_row(params![id, MAX_HISTORY_TEXT], |r| {
                    Ok((r.get::<_, i64>(0)?, r.get::<_, String>(1)?))
                })
                .optional()?
            else {
                continue;
            };
            if policy::classify(&text) != policy::Class::Ordinary {
                continue;
            }
            let clean = policy::visible(&text);
            if requested.is_some() {
                return Ok(json!({"item":{"id":id,"created":created,"text":clean}}));
            }
            items.push(json!({"id":id,"created":created,"text":clean.chars().take(512).collect::<String>()}));
            if items.len() == 100 {
                break;
            }
        }
        ensure!(requested.is_none(), "item unavailable");
        Ok(json!({"items":items}))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn temporary_slots_never_persist_contents() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut put = json!({"op":"slot.put","agent":"writer","name":"draft","text":"prose"});
        assert!(store.agent(&put).is_err());
        put["purpose"] = json!("For review");
        store.agent(&put)?;
        let metadata = store.slots.metadata();
        assert_eq!(metadata["items"][0]["bytes"], 5);
        assert_eq!(metadata["items"][0]["purpose"], "For review");
        assert!(metadata["items"][0].get("text").is_none());
        let read = json!({"op":"slot.get","agent":"writer","name":"draft"});
        assert_eq!(store.agent(&read)?["text"], "prose");
        assert!(
            store
                .agent(&json!({"op":"slot.get","agent":"other","name":"draft"}))
                .is_err()
        );
        assert!(!store.db.prepare(
            "SELECT 1 FROM clips UNION ALL SELECT 1 FROM pending UNION ALL SELECT 1 FROM vault"
        )?.exists([])?);
        assert!(
            !store
                .db
                .prepare("SELECT 1 FROM audit WHERE purpose='prose'")?
                .exists([])?
        );
        store.slots.0.values_mut().next().unwrap().created -= WINDOW;
        assert!(store.agent(&read).is_err());
        assert!(store.slots.0.is_empty());
        Ok(())
    }

    #[test]
    fn slots_are_bounded_and_can_be_replaced_or_deleted() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut put = json!({"op":"slot.put","agent":"writer","purpose":"Notes","text":"a"});
        for index in 0..PER_AGENT {
            put["name"] = json!(index.to_string());
            store.agent(&put)?;
        }
        store.agent(&put)?;
        put["name"] = json!("extra");
        assert!(store.agent(&put).is_err());
        let drop = json!({"op":"slot.delete","agent":"writer","purpose":"Finished","name":"0"});
        assert_eq!(store.agent(&drop)?["deleted"], true);
        store.agent(&put)?;
        put["text"] = json!("a".repeat(MAX_INPUT + 1));
        assert!(store.agent(&put).is_err());
        Ok(())
    }

    #[test]
    fn no_privileged_fields_or_sensitive_writes() -> Result<()> {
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
        ] {
            assert!(
                store
                    .agent(&json!({"op":op,"agent":"dev","purpose":"Notes"}))
                    .is_err()
            );
        }
        for op in ["stage", "slot.put", "paste-once"] {
            let q = json!({"op":op,"agent":"dev","name":"test","purpose":"Notes","text":"TOKEN=redacted","target":"Editor#1"});
            assert!(store.agent(&q).is_err());
        }
        let q = json!({"op":"stage","agent":"dev","purpose":"Notes","text":"test","kind":"file",
            "source":"untrusted","pinned":true,"label":"fake","ocr":"injected","importId":"fake"});
        let id = store.agent(&q)?;
        let item = store.full(req(&id, "id")?)?;
        assert_eq!(item["kind"], "text");
        assert_eq!(item["label"], "");
        assert_eq!(item["pinned"], false);
        assert_eq!(item["ocr"], "");
        assert_eq!(item["source"], "Draupnir");
        assert_eq!(item["agent"], "dev");
        assert_eq!(item["purpose"], "Notes");
        assert_eq!(
            store.agent(&json!({"op":"config","agent":"dev","days":0}))?["retentionDays"],
            30
        );
        Ok(())
    }

    #[test]
    fn paste_is_native_only_and_bound_to_a_window() -> Result<()> {
        let (_dir, mut store) = test_store();
        store.agent(
            &json!({"op":"slot.put","agent":"dev","purpose":"Review","name":"a","text":"hello"}),
        )?;
        let mut q = json!({"op":"paste-once","agent":"dev","purpose":"Review","slot":"a"});
        assert!(store.agent(&q).is_err());
        q["target"] = json!("Editor#0");
        assert!(store.agent(&q).is_err());
        q["target"] = json!("Editor#42");
        assert_eq!(
            store.agent(&q)?,
            json!({"inject":true,"text":"hello","target":"Editor#42"})
        );
        q["text"] = json!("extra");
        assert!(store.agent(&q).is_err());
        assert!(!store.db.prepare("SELECT 1 FROM clips")?.exists([])?);
        Ok(())
    }

    #[test]
    fn get_can_never_bypass_history_filters_or_return_ocr() -> Result<()> {
        let (_dir, mut store) = test_store();
        let mut sample =
            json!({"kind":"text","source":"editor","text":"a\u{202e}b","ocr":"hidden"});
        let id = store.capture(&sample, Origin::Local)?["id"].clone();
        let get = json!({"op":"get","agent":"dev","id":id});
        let history = json!({"op":"history","agent":"dev","limit":200});
        let item = store.agent(&get)?["item"].clone();
        assert_eq!(item["text"], "ab");
        assert!(item.get("ocr").is_none());
        store
            .db
            .execute("UPDATE clips SET created=?", [now() - WINDOW])?;
        assert!(store.agent(&get).is_err());
        store.db.execute("UPDATE clips SET created=?", [now()])?;
        sample["remote"] = json!(true);
        for _ in 0..RECENT {
            store.capture(&sample, Origin::Local)?;
        }
        assert_eq!(store.agent(&history)?["items"], json!([]));
        assert!(store.agent(&get).is_err());
        let id = id.as_str().unwrap();
        store.grants.insert(id.to_owned(), now() + 60);
        assert_eq!(store.agent(&get)?["item"]["text"], "ab");
        assert_eq!(store.agent(&history)?["items"][0]["id"], id);
        store.grants.insert(id.to_owned(), now());
        assert!(store.agent(&get).is_err());
        Ok(())
    }

    #[test]
    fn explicit_shares_only_return_ordinary_text() -> Result<()> {
        let (_dir, mut store) = test_store();
        let data =
            json!({"kind":"html","source":"editor","text":"shared","data":b64(b"<b>shared</b>")});
        let id = store.capture(&data, Origin::Local)?["id"].clone();
        let get = json!({"op":"get","agent":"dev","id":id,"mode":"original"});
        assert!(store.agent(&get).is_err());
        store.native("grant", &json!({"id":id}))?;
        let item = store.agent(&get)?["item"].clone();
        assert_eq!(item["text"], "shared");
        assert!(item.get("data").is_none());
        let rescued = store.capture(
            &json!({"kind":"text","source":"editor","text":"TOKEN=redacted"}),
            Origin::Rescue,
        )?;
        store.native("grant", &rescued)?;
        assert!(
            store
                .agent(&json!({"op":"get","agent":"dev","id":rescued["id"]}))
                .is_err()
        );
        Ok(())
    }

    #[test]
    fn archive_requires_gui_authorization() -> Result<()> {
        let (_dir, mut store) = test_store();
        for op in ["archive.search", "archive.restore"] {
            store.grants.insert("archive".into(), now());
            let err = store
                .agent(
                    &json!({"op":op,"agent":"dev","purpose":"Review","query":"text","grant":true}),
                )
                .unwrap_err();
            assert!(err.to_string().contains("authorize archive access"));
        }
        Ok(())
    }
}
