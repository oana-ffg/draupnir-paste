//! Engine tests. The in-process relay follows `worker/index.js`: admission,
//! paging, tombstones, pruning, tickets and the device registry.
use super::*;
use std::cell::{Cell, RefCell};
use std::collections::{BTreeMap, HashMap};
use std::rc::Rc;
use transport::{Reply, Request};

const ORIGIN: &str = "https://relay.test";
const GRACE: i64 = 14 * DAY;

#[derive(Clone)]
struct Row {
    cursor: i64,
    nonce: String,
    /// Protocol v1 expiry. A v2 row has an anchor instead.
    expires: i64,
    keep: bool,
    anchor: Option<i64>,
    grace: i64,
    cipher: Option<Vec<u8>>,
    metadata: Option<String>,
    object: Option<String>,
    deleted: bool,
    expired: bool,
    proof: Option<String>,
    preserved: bool,
    received: i64,
}

impl Row {
    fn wire(&self, id: &str, size: Option<usize>) -> Value {
        json!({
            "cursor":self.cursor,"id":id,"nonce":self.nonce,"expires":self.expires,
            "keep":self.keep,"anchor":self.anchor,"grace":self.grace,
            "deleted":self.deleted,"expired":self.expired,"proof":self.proof,
            "metadata":self.metadata,"blob":self.object.is_some(),"cipher":self.cipher.as_ref().map(b64),"size":size,
        })
    }
    fn tombstone(cursor: i64, time: i64) -> Self {
        Self {
            cursor,
            nonce: Uuid::new_v4().to_string(),
            expires: 0,
            keep: false,
            anchor: None,
            grace: 0,
            cipher: None,
            metadata: None,
            object: None,
            deleted: true,
            expired: true,
            proof: None,
            preserved: false,
            received: time,
        }
    }
    /// When the row falls due under the account policy, if it can expire.
    fn due(&self, days: Option<i64>) -> Option<i64> {
        let days = days.filter(|days| *days > 0)?;
        if self.deleted {
            return None;
        }
        match self.anchor {
            None => (self.expires > 0).then(|| self.expires.max(self.received)),
            Some(anchor) => {
                (!self.keep).then(|| (anchor + days * DAY).max(self.grace).max(self.received))
            }
        }
    }
}

struct Registered {
    digest: String,
    revoked: bool,
    label: Option<String>,
    created: i64,
    last_seen: i64,
}

struct Ticket {
    issuer: String,
    check: String,
    expires: i64,
    device: Option<String>,
}

#[derive(Default)]
struct State {
    time: i64,
    epoch: String,
    next: i64,
    devices: BTreeMap<String, Registered>,
    history: BTreeMap<String, Row>,
    /// Pruned signed deletions, still part of snapshots.
    deletions: BTreeMap<String, Row>,
    retired: BTreeMap<String, i64>,
    operations: HashMap<String, String>,
    objects: HashMap<String, Vec<u8>>,
    uploads: HashMap<String, (String, usize)>,
    tickets: HashMap<String, Ticket>,
    policy: Option<Value>,
    keycheck: Option<String>,
    routes: Vec<String>,
    throttle: Option<u64>,
    blob_status: Option<u16>,
    /// Answer as a relay that predates newest-first gaps.
    legacy: bool,
}

fn status(code: u16) -> Reply {
    Reply {
        status: code,
        retry_after: None,
        body: b"{\"ok\":false}".to_vec(),
    }
}

fn reply(body: Value) -> Reply {
    Reply {
        status: 200,
        retry_after: None,
        body: body.to_string().into_bytes(),
    }
}

fn header<'a>(request: &'a Request<'_>, name: &str) -> Option<&'a str> {
    request
        .headers
        .iter()
        .find(|(key, _)| *key == name)
        .map(|(_, value)| *value)
}

impl State {
    fn cursor(&mut self) -> i64 {
        self.next += 1;
        self.next
    }

    fn days(&self) -> Option<i64> {
        self.policy.as_ref().and_then(|p| p["days"].as_i64())
    }

    fn handle(&mut self, route: &str, request: &Request<'_>) -> Reply {
        if let Some(seconds) = self.throttle.take() {
            return Reply {
                retry_after: Some(seconds),
                ..status(429)
            };
        }
        if route.starts_with("/v1/") {
            return Reply {
                body: br#"{"ok":false,"error":"update_required"}"#.to_vec(),
                ..status(426)
            };
        }
        if route == "/v2/join" {
            return self.join(&serde_json::from_slice(request.body).unwrap());
        }
        let Some(device) = self.authenticate(request) else {
            return status(401);
        };
        if route == "/v2/stream" {
            let key = header(request, "X-Object").unwrap().to_owned();
            return match self.uploads.get(&key) {
                Some((_, size))
                    if *size == request.body.len() && !self.objects.contains_key(&key) =>
                {
                    self.objects.insert(key, request.body.to_vec());
                    status(204)
                }
                _ => status(409),
            };
        }
        let body: Value = serde_json::from_slice(request.body).unwrap();
        match route {
            "/v2/pull" => self.pull(&body),
            "/v2/push" => self.push(&body),
            "/v2/upload" => {
                let key = Uuid::new_v4().to_string();
                let size = body["size"].as_u64().unwrap() as usize;
                self.uploads
                    .insert(key.clone(), (s(&body, "nonce").to_owned(), size));
                reply(json!({"key":key,"url":null}))
            }
            "/v2/blob" => match self.history.get(s(&body, "id")) {
                Some(row) if row.nonce == s(&body, "nonce") && row.object.is_some() => {
                    match self.objects.get(row.object.as_ref().unwrap()) {
                        Some(bytes) => Reply {
                            status: 200,
                            retry_after: None,
                            body: bytes.clone(),
                        },
                        None => status(410),
                    }
                }
                _ => status(409),
            },
            "/v2/record" => {
                let (id, nonce) = (s(&body, "id"), s(&body, "nonce"));
                let row = self
                    .history
                    .get(id)
                    .or_else(|| self.deletions.get(id))
                    .filter(|row| row.nonce == nonce);
                reply(json!({"change":row.map(|row| row.wire(id, self.size(row)))}))
            }
            "/v2/receipt" => {
                for item in body["items"].as_array().unwrap() {
                    if let Some(row) = self.history.get_mut(s(item, "id"))
                        && row.nonce == s(item, "nonce")
                        && !row.deleted
                    {
                        row.preserved = true;
                    }
                }
                status(204)
            }
            "/v2/policy" => {
                if let Some(current) = &self.policy
                    && current != &body
                    && (current["at"].as_i64(), s(current, "nonce"))
                        >= (body["at"].as_i64(), s(&body, "nonce"))
                {
                    return Reply {
                        status: 409,
                        ..reply(current.clone())
                    };
                }
                self.policy = Some(body);
                status(204)
            }
            "/v2/keycheck" => {
                let check = self
                    .keycheck
                    .get_or_insert_with(|| s(&body, "check").to_owned());
                reply(json!({"check":check}))
            }
            "/v2/label" => {
                self.devices.get_mut(&device).unwrap().label =
                    body["label"].as_str().map(Into::into);
                status(204)
            }
            "/v2/devices" => {
                let devices = self
                    .devices
                    .iter()
                    .filter(|(_, d)| !d.revoked)
                    .map(|(id, d)| {
                        json!({"id":id,"label":d.label,"created":d.created,"lastSeen":d.last_seen})
                    })
                    .collect::<Vec<_>>();
                reply(json!({"devices":devices}))
            }
            "/v2/revoke" => match self.devices.get_mut(s(&body, "device")) {
                Some(target) => {
                    target.revoked = true;
                    let issuer = s(&body, "device").to_owned();
                    self.tickets
                        .retain(|_, t| t.issuer != issuer || t.device.is_some());
                    status(204)
                }
                None => status(404),
            },
            "/v2/ticket" => {
                let open = self
                    .tickets
                    .values()
                    .filter(|t| t.issuer == device && t.device.is_none() && t.expires > self.time)
                    .count();
                if open >= 4 || self.devices[&device].revoked {
                    return status(409);
                }
                let expires = self.time + 600;
                self.tickets.insert(
                    s(&body, "digest").to_owned(),
                    Ticket {
                        issuer: device,
                        check: s(&body, "check").to_owned(),
                        expires,
                        device: None,
                    },
                );
                reply(json!({"expires":expires}))
            }
            _ => status(404),
        }
    }

    fn authenticate(&mut self, request: &Request<'_>) -> Option<String> {
        let device = header(request, "X-Device")?;
        let token = header(request, "Authorization")?.strip_prefix("Bearer ")?;
        let time = self.time;
        let known = self.devices.get_mut(device)?;
        if known.revoked || known.digest != secret_digest(token) {
            return None;
        }
        known.last_seen = time;
        Some(device.to_owned())
    }

    fn size(&self, row: &Row) -> Option<usize> {
        row.object
            .as_ref()
            .and_then(|key| self.uploads.get(key))
            .map(|(_, size)| *size)
    }

    fn head(&self) -> i64 {
        let floor = self.retired.values().copied().max().unwrap_or(0);
        self.history
            .values()
            .map(|r| r.cursor)
            .max()
            .unwrap_or(0)
            .max(floor)
    }

    fn pull(&mut self, body: &Value) -> Reply {
        let cursor = body["cursor"].as_i64().unwrap();
        let from = cursor.abs();
        let top = body["top"].as_i64().filter(|_| !self.legacy);
        let before = body["before"]
            .as_array()
            .map(|p| (p[0].as_i64().unwrap(), p[1].as_i64().unwrap()))
            .unwrap_or((i64::MAX, i64::MAX));
        let floor = self.retired.values().copied().max().unwrap_or(0);
        let restore =
            (cursor != 0 && from > self.head()) || top.is_some_and(|top| top > self.head());
        let reset = restore || (cursor > 0 && cursor < floor);
        let mut rows = self
            .history
            .iter()
            .chain(&self.deletions)
            .filter(|(_, row)| row.cursor > from)
            .collect::<Vec<_>>();
        // A gap reads up to its top, newest capture day first, then what
        // ended in stream order.
        let position = |row: &Row| match row.anchor {
            _ if row.deleted => (transport::ENDED, -row.cursor),
            Some(anchor) => (anchor, row.cursor),
            None => (transport::UNDATED, row.cursor),
        };
        match top {
            Some(top) => {
                rows.retain(|(_, row)| row.cursor <= top && position(row) < before);
                rows.sort_by_key(|(_, row)| std::cmp::Reverse(position(row)));
            }
            None => rows.sort_by_key(|(_, row)| row.cursor),
        }
        let mut changes = Vec::new();
        let mut last = None;
        if !reset {
            for (id, row) in rows.into_iter().take(16) {
                if row.object.is_some() && !changes.is_empty() {
                    break;
                }
                changes.push(row.wire(id, self.size(row)));
                last = Some(row.cursor);
                if row.object.is_some() {
                    break;
                }
            }
        }
        let next = last.unwrap_or(floor.max(from));
        let due = self
            .history
            .values()
            .filter(|r| !r.preserved)
            .filter_map(|r| r.due(self.days()))
            .min();
        let overdue = due.filter(|due| *due <= self.time - 2 * DAY);
        let cursor = if reset {
            0
        } else if top.is_some() {
            cursor
        } else if next < floor {
            -next
        } else {
            next
        };
        let mut page = json!({
            "changes":changes,"reset":reset,"restore":restore,"overdueSince":overdue,
            "policy":self.policy,"keycheck":self.keycheck,
            "epoch":self.epoch,"serverTime":self.time,"head":self.head(),"cursor":cursor,
        });
        if self.legacy {
            page.as_object_mut().unwrap().remove("head");
        }
        reply(page)
    }

    fn push(&mut self, body: &Value) -> Reply {
        let (id, nonce) = (s(body, "id").to_owned(), s(body, "nonce").to_owned());
        let deleted = body["deleted"].as_bool().unwrap();
        let expected = body["expected"].as_str();
        let key = body["key"].as_str();
        let row = self.history.get(&id);
        let metadata = body["metadata"].as_str().map(str::to_owned);
        if metadata.is_some()
            && (deleted || expected.is_none() || key.is_some() || !body["cipher"].is_null())
        {
            return status(400);
        }
        if metadata.is_some()
            && row.is_some_and(|r| {
                Some(r.nonce.as_str()) == expected
                    && r.object.as_ref().is_some_and(|key| {
                        self.objects.get(key).is_none_or(|object| {
                            self.size(r).is_some_and(|size| object.len() != size)
                        })
                    })
            })
        {
            return status(410);
        }
        let admitted = !self.operations.contains_key(&nonce)
            && (deleted
                || (!self.deletions.contains_key(&id)
                    && !self.retired.contains_key(&id)
                    && !row.is_some_and(|r| r.deleted)
                    && expected == row.map(|r| r.nonce.as_str())))
            && key.is_none_or(|key| {
                self.objects.contains_key(key)
                    && self.uploads.get(key).is_some_and(|(n, _)| *n == nonce)
            });
        if admitted {
            let (cipher, object) = if metadata.is_some() {
                let base = row.unwrap();
                (base.cipher.clone(), base.object.clone())
            } else {
                (
                    body["cipher"].as_str().map(|c| decode(c).unwrap()),
                    key.map(Into::into),
                )
            };
            let cursor = self.cursor();
            self.history.insert(
                id.clone(),
                Row {
                    cursor,
                    nonce: nonce.clone(),
                    expires: 0,
                    keep: body["keep"].as_bool().unwrap() && !deleted,
                    anchor: (!deleted).then(|| body["anchor"].as_i64().unwrap()),
                    grace: body["grace"].as_i64().unwrap(),
                    cipher,
                    object,
                    metadata,
                    deleted,
                    expired: false,
                    proof: body["proof"].as_str().map(Into::into),
                    preserved: false,
                    received: self.time,
                },
            );
            self.operations.insert(nonce.clone(), id.clone());
            self.deletions.remove(&id);
        }
        let row = self.history.get(&id);
        let manual =
            row.is_some_and(|r| r.deleted && !r.expired) || self.deletions.contains_key(&id);
        let dead = self.retired.contains_key(&id)
            || self.deletions.contains_key(&id)
            || row.is_some_and(|r| r.deleted);
        let owner = self.operations.get(&nonce);
        if !(deleted || !manual) || !(owner == Some(&id) || (owner.is_none() && dead)) {
            return status(409);
        }
        let current = row
            .or_else(|| self.deletions.get(&id))
            .map(|r| r.nonce.clone());
        reply(json!({"accepted":deleted || !dead,"current":current}))
    }

    fn join(&mut self, body: &Value) -> Reply {
        let id = secret_digest(s(body, "ticket"));
        let device = s(body, "device").to_owned();
        let digest = s(body, "digest").to_owned();
        let time = self.time;
        let registered = self.devices.contains_key(&device);
        if let Some(ticket) = self.tickets.get_mut(&id)
            && ticket.check == s(body, "check")
            && ticket.expires > time
            && ticket.device.is_none()
            && self.devices.get(&ticket.issuer).is_some_and(|d| !d.revoked)
            && !registered
        {
            ticket.device = Some(device.clone());
            self.devices.insert(
                device.clone(),
                Registered {
                    digest: digest.clone(),
                    revoked: false,
                    label: body["label"].as_str().map(Into::into),
                    created: time,
                    last_seen: time,
                },
            );
        }
        let joined = self.tickets.get(&id).is_some_and(|t| {
            t.check == s(body, "check") && t.device.as_deref() == Some(device.as_str())
        }) && self
            .devices
            .get(&device)
            .is_some_and(|d| d.digest == digest && !d.revoked);
        status(if joined { 204 } else { 403 })
    }
}

#[derive(Default)]
struct Relay {
    state: RefCell<State>,
    before_push: RefCell<Option<Box<dyn FnOnce()>>>,
    before_record: RefCell<Option<Box<dyn FnOnce()>>>,
}

impl Relay {
    fn new() -> Rc<Self> {
        let relay = Rc::new(Self::default());
        relay.state.borrow_mut().time = now();
        relay.state.borrow_mut().epoch = Uuid::new_v4().to_string();
        relay
    }
    fn enroll(&self, device: &str, digest: &str) {
        let mut state = self.state.borrow_mut();
        let time = state.time;
        state.devices.insert(
            device.to_owned(),
            Registered {
                digest: digest.to_owned(),
                revoked: false,
                label: None,
                created: time,
                last_seen: 0,
            },
        );
    }
    fn advance(&self, seconds: i64) {
        self.state.borrow_mut().time += seconds;
    }
    /// The scheduled sweep: expire due items under the account policy,
    /// preserved ones first.
    fn sweep(&self) {
        let mut state = self.state.borrow_mut();
        let (time, days) = (state.time, state.days());
        let due = state
            .history
            .iter()
            .filter(|(_, r)| {
                r.due(days)
                    .is_some_and(|at| at + if r.preserved { 0 } else { GRACE } <= time)
            })
            .map(|(id, _)| id.clone())
            .collect::<Vec<_>>();
        for id in due {
            let cursor = state.cursor();
            state.history.insert(id, Row::tombstone(cursor, time));
        }
    }
    /// Drop every tombstone, as after the tombstone lifetime.
    fn prune(&self) {
        let mut state = self.state.borrow_mut();
        let tombstones = state
            .history
            .iter()
            .filter(|(_, r)| r.deleted)
            .map(|(id, r)| (id.clone(), r.clone()))
            .collect::<Vec<_>>();
        for (id, row) in tombstones {
            if !row.expired {
                state.deletions.insert(id.clone(), row.clone());
            }
            state.retired.insert(id.clone(), row.cursor);
            state.history.remove(&id);
        }
    }
    /// A version as protocol v1 wrote it, with a fixed expiry.
    fn insert_v1(&self, id: &str, nonce: &str, expires: i64, cipher: Vec<u8>) {
        let mut state = self.state.borrow_mut();
        let (cursor, time) = (state.cursor(), state.time);
        state.history.insert(
            id.to_owned(),
            Row {
                cursor,
                nonce: nonce.to_owned(),
                expires,
                keep: false,
                anchor: None,
                grace: 0,
                cipher: Some(cipher),
                metadata: None,
                object: None,
                deleted: false,
                expired: false,
                proof: None,
                preserved: false,
                received: time,
            },
        );
    }
    fn row(&self, id: &str) -> Option<Row> {
        self.state.borrow().history.get(id).cloned()
    }
    fn head(&self) -> i64 {
        self.state.borrow().next
    }
    fn routes(&self, route: &str) -> usize {
        self.state
            .borrow()
            .routes
            .iter()
            .filter(|r| *r == route)
            .count()
    }
}

struct Link(Rc<Relay>);

impl Http for Link {
    fn send(&self, request: Request<'_>) -> Result<Reply> {
        let route = request
            .url
            .strip_prefix(ORIGIN)
            .context("unexpected host")?
            .to_owned();
        let hook = match route.as_str() {
            "/v2/push" => self.0.before_push.borrow_mut().take(),
            "/v2/record" => self.0.before_record.borrow_mut().take(),
            _ => None,
        };
        if let Some(hook) = hook {
            hook();
        }
        let mut state = self.0.state.borrow_mut();
        state.routes.push(route.clone());
        if route == "/v2/blob"
            && let Some(code) = state.blob_status.take()
        {
            if code == 0 {
                return Err(coded("offline", "Test timeout."));
            }
            return Ok(status(code));
        }
        Ok(state.handle(&route, &request))
    }
}

/// One device: its own history and stored credentials.
struct Node {
    // Fields drop in declaration order. Windows needs SQLite closed
    // before TempDir can remove the history database.
    store: RefCell<Store>,
    dir: tempfile::TempDir,
    relay: Rc<Relay>,
    config: RefCell<Option<String>>,
    /// One step per sync call unless a test gives it longer.
    budget: Cell<Duration>,
}

impl Host for Node {
    fn store<T>(&self, f: impl FnOnce(&mut Store) -> Result<T>) -> Result<T> {
        f(&mut self.store.borrow_mut())
    }
    fn http(&self) -> Box<dyn Http> {
        Box::new(Link(self.relay.clone()))
    }
    fn budget(&self) -> Duration {
        self.budget.get()
    }
}

impl Node {
    fn new(relay: &Rc<Relay>, name: &str) -> Rc<Self> {
        let (dir, mut store) = test_store();
        store.device = name.into();
        // Real devices hold different history keys, so their join identities differ.
        store.key = Zeroizing::new(OsRng.r#gen());
        Rc::new(Self {
            dir,
            store: RefCell::new(store),
            relay: relay.clone(),
            config: RefCell::new(None),
            budget: Cell::new(Duration::ZERO),
        })
    }
    /// Bootstrap and enroll the first device of a new account.
    fn first(relay: &Rc<Relay>, name: &str) -> Rc<Self> {
        let node = Self::new(relay, name);
        let boot = node.call("bootstrap", json!({"url":ORIGIN})).unwrap();
        relay.enroll(s(&boot, "deviceId"), s(&boot, "digest"));
        *node.config.borrow_mut() = Some(s(&boot, "config").to_owned());
        node.sync().unwrap();
        node
    }
    fn joined(relay: &Rc<Relay>, issuer: &Node, name: &str) -> Rc<Self> {
        let node = Self::new(relay, name);
        let code = issuer.call("pair", json!({})).unwrap();
        node.join(s(&code, "code")).unwrap();
        node.sync().unwrap();
        node
    }
    fn join(&self, code: &str) -> Result<Value> {
        let joined = execute(self, "join", &json!({"config":code}))?;
        *self.config.borrow_mut() = Some(s(&joined, "config").to_owned());
        Ok(joined)
    }
    fn call(&self, op: &str, mut q: Value) -> Result<Value> {
        if let Some(config) = self.config.borrow().as_deref() {
            q["config"] = json!(config);
        }
        execute(self, op, &q)
    }
    fn sync_once(&self) -> Result<Value> {
        self.call("sync", json!({}))
    }
    /// Sync until nothing is waiting. Returns the last reply.
    fn sync(&self) -> Result<Value> {
        for _ in 0..200 {
            let result = self.sync_once()?;
            if result["more"] == false {
                return Ok(result);
            }
        }
        anyhow::bail!("sync did not settle")
    }
    fn root(&self) -> [u8; 32] {
        let config = Config::parse(self.config.borrow().as_deref().unwrap()).unwrap();
        key(&config.root).unwrap()
    }
    fn device_id(&self) -> String {
        Config::parse(self.config.borrow().as_deref().unwrap())
            .unwrap()
            .device
            .clone()
    }
    fn capture(&self, q: Value) -> String {
        let mut store = self.store.borrow_mut();
        let before = ids(&store);
        store.capture(&q, Origin::Native).unwrap();
        ids(&store)
            .into_iter()
            .find(|id| !before.contains(id))
            .expect("captured clip")
    }
    fn native(&self, op: &str, q: Value) -> Result<Value> {
        self.store.borrow_mut().native(op, &q)
    }
    fn has(&self, id: &str) -> bool {
        self.store.borrow().has_clip(id).unwrap()
    }
    fn query<T: rusqlite::types::FromSql>(&self, sql: &str) -> T {
        self.store
            .borrow()
            .db
            .query_row(sql, [], |r| r.get(0))
            .unwrap()
    }
    fn execute_sql(&self, sql: &str, values: impl rusqlite::Params) {
        self.store.borrow().db.execute(sql, values).unwrap();
    }
}

fn ids(store: &Store) -> Vec<String> {
    store
        .db
        .prepare("SELECT id FROM clips")
        .unwrap()
        .query_map([], |r| r.get(0))
        .unwrap()
        .collect::<rusqlite::Result<Vec<_>>>()
        .unwrap()
}

fn codes(reply: &Value) -> Vec<String> {
    reply["problems"]
        .as_array()
        .unwrap()
        .iter()
        .map(|p| s(p, "code").to_owned())
        .collect()
}

fn code_of(error: anyhow::Error) -> &'static str {
    error.downcast_ref::<Coded>().map_or("error", |c| c.code)
}

fn text(body: &str) -> Value {
    json!({"kind":"text","text":body,"source":"editor"})
}

impl Store {
    fn next_upload(&self, root: &[u8; 32]) -> Result<Option<Upload>> {
        match self.prepare_next(root)? {
            Preparation::Ready(upload) => Ok(Some(upload)),
            Preparation::Idle => Ok(None),
            Preparation::Deferred | Preparation::Expired { .. } => {
                anyhow::bail!("unexpected deferred upload")
            }
        }
    }
}

/// An upload as the relay would deliver it, for engine-level tests.
fn next(store: &Store, root: &[u8; 32]) -> Result<Change> {
    let u = store.next_upload(root)?.context("missing upload")?;
    let payload = match u.cipher {
        Some(cipher) => Payload::Data(cipher),
        None => Payload::Deleted(deletion_proof(root, &u.id, &u.nonce)),
    };
    let (keep, anchor, grace) = u.retention;
    Ok(Change {
        cursor: 1,
        metadata: None,
        id: u.id,
        nonce: u.nonce,
        retention: Retention::V2 {
            keep,
            anchor,
            grace,
        },
        payload,
    })
}

fn tombstone(id: &str, payload: Payload) -> Change {
    Change {
        cursor: 2,
        metadata: None,
        id: id.to_owned(),
        nonce: Uuid::new_v4().to_string(),
        retention: Retention::V1 { expires: 0 },
        payload,
    }
}

fn reason_of(store: &Store, id: &str) -> Option<String> {
    store
        .db
        .query_row("SELECT reason FROM unapplied WHERE id=?", [id], |r| {
            r.get(0)
        })
        .optional()
        .unwrap()
}

#[test]
fn encrypted_roundtrip_and_authenticated_deletion() -> Result<()> {
    let (_a, mut a) = test_store();
    let (_b, mut b) = test_store();
    let root = [4; 32];
    a.capture(&text("alpha"), Origin::Local)?;
    let id = ids(&a)[0].clone();
    assert!(!b.receive(&[9; 32], next(&a, &root)?)?);
    assert_eq!(reason_of(&b, &id).as_deref(), Some("undecryptable"));
    assert!(b.receive(&root, next(&a, &root)?)?);
    assert_eq!(reason_of(&b, &id), None);
    assert_eq!(b.list(&json!({"query":"lph"}))?["items"][0]["remote"], true);
    assert_eq!(
        b.agent(&agent::request(json!({"op":"history","agent":"reader"})))?["items"],
        json!([])
    );
    a.delete(&id, true)?;
    let mut forged = next(&a, &root)?;
    forged.payload = Payload::Deleted(deletion_proof(&[5; 32], &id, &forged.nonce));
    assert!(!b.receive(&root, forged)?);
    assert_eq!(reason_of(&b, &id).as_deref(), Some("invalid_proof"));
    // An unsigned expiry never removes a clip that is not yet expirable.
    b.receive(&root, tombstone(&id, Payload::Expired))?;
    assert_eq!(b.list(&json!({}))?["items"][0]["text"], "alpha");
    b.receive(&root, next(&a, &root)?)?;
    assert_eq!(b.list(&json!({}))?["items"], json!([]));
    assert!(b.deleted_manually(&id)?);
    Ok(())
}

#[test]
fn expired_offline_pin_is_rekeyed_once_and_a_signed_delete_purges_the_whole_capture() -> Result<()>
{
    let (tmp, mut db) = test_store();
    let root = [7; 32];
    db.paths(&json!({"blobs":db.blobs,"archive":tmp.path().join("archive")}))?;
    let image = b64(b"encrypted attachment");
    db.capture(
        &json!({"kind":"png","text":"old title","source":"app","data":image,"importId":"item"}),
        Origin::Local,
    )?;
    let id = ids(&db)[0].clone();
    db.archive_one(&id)?;
    db.native("edit", &json!({"id":id,"pinned":true,"label":""}))?;
    let new_id = replacement_id(&root, &id);
    let source = db.blobs.join(&id);
    let hidden = tmp.path().join("disconnected");
    std::fs::rename(&source, &hidden)?;
    // The attachment is unreadable: wait for it instead of failing the page.
    assert!(!db.receive(&root, tombstone(&id, Payload::Expired))?);
    assert_eq!(reason_of(&db, &id).as_deref(), Some(STORAGE));
    assert!(db.has_clip(&id)?);
    std::fs::rename(&hidden, &source)?;
    db.receive(&root, tombstone(&id, Payload::Expired))?;
    db.receive(&root, tombstone(&id, Payload::Expired))?;
    db.maintain(&json!({"syncEnabled":true}))?;
    assert!(!source.exists());
    assert_eq!(
        db.archive_search(&json!({}), archive::Reader::Owner)?["items"][0]["id"],
        id
    );
    assert_eq!(db.full(&new_id)?["data"], image);
    assert!(
        db.db
            .prepare("SELECT 1 FROM imports WHERE origin='item'")?
            .exists([])?
    );
    let recovered = db.next_upload(&root)?.unwrap();
    assert_eq!(recovered.id, new_id);
    assert_eq!(recovered.expected, None);
    assert!(recovered.retention.0, "a pinned clip is kept");
    db.finish_upload(&root, &recovered, true)?;
    assert!(db.next_upload(&root)?.is_none());
    // A signed deletion of the old ID reaches its archived copy and the
    // replacement: both are one capture.
    let nonce = Uuid::new_v4().to_string();
    db.receive(
        &root,
        Change {
            payload: Payload::Deleted(deletion_proof(&root, &id, &nonce)),
            nonce,
            ..tombstone(&id, Payload::Expired)
        },
    )?;
    assert_eq!(
        db.archive_search(&json!({}), archive::Reader::Owner)?["items"],
        json!([])
    );
    assert!(!db.has_clip(&new_id)?);
    assert!(db.deleted_manually(&new_id)?);
    Ok(())
}

#[test]
fn stale_snapshot_and_rejected_push_converge_on_one_replacement() -> Result<()> {
    let (_left, mut left) = test_store();
    let (_right, mut right) = test_store();
    let root = [8; 32];
    left.capture(
        &json!({"kind":"png","text":"same","source":"app","data":b64(b"image")}),
        Origin::Local,
    )?;
    let id = ids(&left)[0].clone();
    right.receive(&root, next(&left, &root)?)?;
    right.db.execute("UPDATE versions SET stale=1", [])?;
    for db in [&mut left, &mut right] {
        db.native("edit", &json!({"id":id,"pinned":false,"label":"Board"}))?;
    }
    let upload = left.next_upload(&root)?.unwrap();
    left.finish_upload(&root, &upload, false)?;
    left.finish_upload(&root, &upload, false)?;
    let elected = next(&left, &root)?;
    let new_id = elected.id.clone();
    let nonce = elected.nonce.clone();
    right.receive(&root, elected)?;
    right.finish_snapshot(&root)?;
    right.finish_snapshot(&root)?;
    let merged = right.next_upload(&root)?.unwrap();
    assert_eq!(merged.expected, Some(nonce));
    assert_eq!(merged.id, new_id);
    assert!(merged.retention.0, "a labelled clip is kept");
    for db in [left, right] {
        assert_eq!(
            db.list(&json!({"label":"Board"}))?["items"]
                .as_array()
                .unwrap()
                .len(),
            1
        );
        assert!(!db.has_clip(&id)?);
        assert_eq!(db.full(&new_id)?["data"], b64(b"image"));
    }
    Ok(())
}

#[test]
fn local_vault_items_never_enter_device_sync() -> Result<()> {
    let (_a, mut a) = test_store();
    let (_b, mut b) = test_store();
    let keys = pair();
    a.public = Some(key(req(&keys, "publicKey")?)?);
    let generated = a.native("generate", &json!({}))?;
    a.capture(&text(TEST_SECRET), Origin::Local)?;
    let local = json!({"privateKey": keys["privateKey"], "id": generated["id"]});
    assert_eq!(
        a.vault("vault", &local)?["items"].as_array().unwrap().len(),
        2
    );
    assert!(a.vault("rescue", &local).is_err());
    assert!(a.next_upload(&[1; 32])?.is_none());
    assert!(b.vault("vault", &local).is_err());
    assert!(!b.db.prepare("SELECT 1 FROM vault")?.exists([])?);
    Ok(())
}

impl Node {
    /// Reclassify a clip as private, as history does after a detector upgrade.
    fn make_private(&self, id: &str) {
        let mut store = self.store.borrow_mut();
        let store = &mut *store;
        let tx = store.db.transaction().unwrap();
        Store::withdraw(&tx, store.archive.as_deref(), id).unwrap();
        tx.commit().unwrap();
    }
}

#[test]
fn a_clip_made_private_before_its_upload_is_never_sent() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let hidden = a.capture(text("made private before the next sync"));
    let shared = a.capture(text("shared"));
    a.make_private(&hidden);
    a.sync()?;
    // Only a signed deletion leaves, in case an earlier attempt arrived.
    let row = relay.row(&hidden).unwrap();
    assert!(row.deleted && row.cipher.is_none());
    assert!(relay.row(&shared).is_some());
    assert!(a.has(&hidden));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM pending"), 0);
    Ok(())
}

#[test]
fn a_clip_made_private_after_it_synced_is_withdrawn_from_peers() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let note = a.capture(text("meant to stay on this device"));
    let image = a.capture(json!({"kind":"png","text":"","source":"editor","data":b64(b"pixels")}));
    a.sync()?;
    b.sync()?;
    assert!(b.has(&note) && b.has(&image));
    for id in [&note, &image] {
        a.make_private(id);
    }
    a.sync()?;
    for id in [&note, &image] {
        let row = relay.row(id).unwrap();
        assert!(row.deleted && !row.expired && row.proof.is_some());
        // The echo of its own deletion leaves this device's copy alone.
        assert!(a.has(id));
    }
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM clips WHERE private"),
        2
    );
    assert_eq!(a.store.borrow().full(&image)?["data"], b64(b"pixels"));
    b.sync()?;
    assert_eq!(b.query::<i64>("SELECT count(*) FROM clips"), 0);
    // A rescan replays the deletion and still leaves it alone.
    a.store.borrow_mut().rescan()?;
    a.sync()?;
    assert!(a.has(&image));
    // Declared not a secret after all, it syncs again under a new ID.
    a.native("declassify", json!({"id":image}))?;
    a.sync()?;
    b.sync()?;
    assert!(!a.has(&image));
    let kept: String = a.query("SELECT id FROM clips WHERE kind='png'");
    assert!(b.has(&kept));
    assert_eq!(b.store.borrow().full(&kept)?["data"], b64(b"pixels"));
    assert_eq!(b.query::<i64>("SELECT count(*) FROM clips"), 1);
    Ok(())
}

#[test]
fn another_devices_deletion_preserves_a_withdrawn_clip() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("private here, deleted there"));
    a.sync()?;
    b.sync()?;
    b.native("delete", json!({"id":id}))?;
    a.make_private(&id);
    b.sync()?;
    a.sync()?;
    assert!(a.has(&id));
    assert_eq!(a.native("privacy", json!({"id":id}))?["private"], true);
    Ok(())
}

#[test]
fn withdrawing_purges_the_archived_copy_even_before_upload() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":a.dir.path().join("archive")})))?;
    let id = a.capture(text("ordinary, then made private"));
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert_eq!(a.query::<i64>("SELECT count(*) FROM archives"), 1);
    a.make_private(&id);
    assert_eq!(a.query::<i64>("SELECT count(*) FROM archives"), 0);
    assert_eq!(
        a.store
            .borrow()
            .archive_search(&json!({}), archive::Reader::Owner)?["items"],
        json!([])
    );
    a.sync()?;
    assert!(relay.row(&id).unwrap().cipher.is_none());
    Ok(())
}

#[test]
fn a_withdrawn_attachment_leaves_the_relay_even_when_its_file_is_missing() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(json!({"kind":"png","text":"","source":"editor","data":b64(b"image")}));
    a.sync()?;
    let path = a.store.borrow().blobs.join(&id);
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&path, &away)?;
    a.make_private(&id);
    let reply = a.sync()?;
    assert_eq!(reply["more"], false);
    assert!(relay.row(&id).unwrap().deleted);
    std::fs::rename(&away, &path)?;
    Ok(())
}

#[test]
fn a_repeated_copy_moves_the_clip_to_the_top_everywhere() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(text("copied again"));
    a.sync()?;
    let b = Node::joined(&relay, &a, "Laptop");
    for node in [&a, &b] {
        node.execute_sql(
            "UPDATE clips SET created=? WHERE id=?",
            params![now() - 7200, id],
        );
    }
    // A restored relay can bring back an ID this device saw expire.
    b.execute_sql("INSERT INTO tombstones VALUES(?,0,?)", params![id, now()]);
    let again = a.native("capture", text("copied again"))?;
    assert_eq!(
        (again["id"].as_str(), again["duplicate"].as_bool()),
        (Some(&*id), Some(true))
    );
    a.execute_sql(
        "UPDATE clips SET created=? WHERE id=?",
        params![now() - 3600, id],
    );
    a.sync()?;
    // The laptop copies it too, later, before hearing of the desk's copy.
    b.native("capture", text("copied again"))?;
    let latest: i64 = b.query("SELECT created FROM clips");
    assert!(latest > now() - 3600);
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert_eq!(node.query::<i64>("SELECT count(*) FROM clips"), 1);
        assert_eq!(node.query::<i64>("SELECT created FROM clips"), latest);
    }
    assert_eq!(b.query::<i64>("SELECT count(*) FROM tombstones"), 0);
    Ok(())
}

#[test]
fn a_repeated_copy_of_an_item_the_relay_expired_is_republished() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("old news"));
    a.execute_sql(
        "UPDATE clips SET created=? WHERE id=?",
        params![now() - 40 * DAY, id],
    );
    a.sync()?;
    b.sync()?;
    relay.advance(GRACE + DAY);
    relay.sweep();
    relay.state.borrow_mut().time = now();
    assert!(relay.row(&id).unwrap().expired);
    // Copied again before the desk heard of the expiry.
    a.native("capture", text("old news"))?;
    a.sync()?;
    b.sync()?;
    let new_id = replacement_id(&a.root(), &id);
    for node in [&a, &b] {
        assert!(!node.has(&id) && node.has(&new_id));
        assert!(node.query::<i64>("SELECT created FROM clips") > now() - DAY);
    }
    Ok(())
}

/// An edit of a clip as a peer would send it.
type Edit = fn(&mut Value);

/// The same change with its clip edited.
fn edited(change: &Change, root: &[u8; 32], edit: Edit) -> Result<Change> {
    let aad = aad(&change.id, &change.nonce, change.retention);
    let Payload::Data(cipher) = &change.payload else {
        anyhow::bail!("not a clip");
    };
    let mut data: Value = serde_json::from_slice(&decrypt(root, cipher, &aad)?)?;
    edit(&mut data);
    Ok(Change {
        cursor: change.cursor,
        metadata: None,
        id: change.id.clone(),
        nonce: change.nonce.clone(),
        retention: change.retention,
        payload: Payload::Data(encrypt(root, &serde_json::to_vec(&data)?, &aad)?),
    })
}

#[test]
fn classification_trusts_current_and_newer_checks_but_rechecks_older_ocr() -> Result<()> {
    let (_a, mut sender) = test_store();
    let root = [4; 32];
    sender.capture(&text("ordinary"), Origin::Native)?;
    let change = next(&sender, &root)?;
    let generations: [(Edit, bool); 3] = [
        (|data| data["detector"] = json!(store::DETECTOR - 1), true),
        (|data| data["detector"] = json!(store::DETECTOR), false),
        (|data| data["detector"] = json!(store::DETECTOR + 1), false),
    ];
    let change = edited(&change, &root, |data| data["ocr"] = json!(TEST_SECRET))?;
    for (generation, private) in generations {
        let (_b, mut receiver) = test_store();
        assert!(receiver.receive(&root, edited(&change, &root, generation)?)?);
        assert_eq!(receiver.full(&change.id)?["private"], private);
        assert!(receiver.next_upload(&root)?.is_none());
    }
    Ok(())
}

#[test]
fn classification_clearance_travels_for_the_owner_but_never_grants_agent_access() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let mut clip = text("Huginn2026!");
    // A native caller cannot forge either sync field.
    clip["declassified"] = json!(true);
    clip["detector"] = json!(store::DETECTOR);
    let id = a.capture(clip);
    assert!(a.query::<bool>("SELECT private FROM clips"));
    a.native("declassify", json!({"id":id}))?;
    let change = next(&a.store.borrow(), &a.root())?;
    edited(&change, &a.root(), |data| {
        assert_eq!(data["detector"], store::DETECTOR);
        assert_eq!(data["declassified"], true);
    })?;
    a.sync()?;
    b.sync()?;
    assert!(!b.query::<bool>("SELECT private FROM clips"));
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    b.sync()?;
    let c = Node::joined(&relay, &b, "Phone");
    let head = relay.head();
    for peer in [&b, &c] {
        // On the next detector bump only the local agent verdict is refreshed.
        peer.execute_sql("UPDATE clips SET checked=0,agent_blocked=0", []);
        peer.store(Store::reclassify)?;
        assert!(!peer.query::<bool>("SELECT private FROM clips"));
        assert_eq!(
            peer.native("list", json!({}))?["items"][0]["grantable"],
            false
        );
        assert_eq!(
            code_of(peer.native("grant", json!({"id":id})).unwrap_err()),
            "refused"
        );
        peer.sync()?;
    }
    a.sync()?;
    a.native("grant", json!({"id":id}))?;
    assert_eq!(relay.head(), head);
    Ok(())
}

#[test]
fn classification_of_older_markup_is_local_and_clearance_converges() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = Uuid::new_v4().to_string();
    let nonce = Uuid::new_v4().to_string();
    let clip = json!({"id":id,"kind":"html","text":"ordinary fallback","device":"old","pinned":false,
        "label":"","source":"app","agent":"","purpose":"","ocr":"","created":now(),"grace":0,
        "data":b64(format!("<b>{TEST_SECRET}</b>"))});
    let cipher = encrypt(
        &a.root(),
        &serde_json::to_vec(&clip)?,
        &aad(&id, &nonce, Retention::V1 { expires: 0 }),
    )?;
    relay.insert_v1(&id, &nonce, 0, cipher);
    for peer in [&a, &b] {
        peer.sync()?;
        assert!(peer.query::<bool>(
            "SELECT private AND NOT syncable AND NOT hoardable AND NOT visible FROM clips"
        ));
        assert_eq!(peer.query::<i64>("SELECT count(*) FROM vault"), 0);
        assert_eq!(peer.query::<i64>("SELECT count(*) FROM pending"), 0);
        assert_eq!(
            code_of(peer.native("grant", json!({"id":id})).unwrap_err()),
            "refused"
        );
    }
    assert_eq!(relay.row(&id).unwrap().nonce, nonce);
    // A private import can sit out another detector upgrade before
    // receiving a clearance. Its old agent verdict is then stale.
    b.execute_sql(
        "UPDATE clips SET text='Huginn2026!',checked=0,agent_blocked=0",
        [],
    );
    b.store(Store::reclassify)?;
    a.native("declassify", json!({"id":id}))?;
    a.sync()?;
    let row = relay.row(&id).unwrap();
    assert!(row.metadata.is_some() && row.proof.is_none());
    b.sync()?;
    assert_eq!(b.native("list", json!({}))?["items"][0]["grantable"], false);
    let c = Node::joined(&relay, &a, "Phone");
    let head = relay.head();
    for peer in [&a, &b, &c] {
        peer.sync()?;
        assert!(peer.query::<bool>(
            "SELECT NOT private AND syncable AND hoardable AND declassified FROM clips"
        ));
        assert!(peer.has(&id));
        assert_eq!(peer.query::<i64>("SELECT count(*) FROM pending"), 0);
    }
    assert_eq!(relay.head(), head);
    Ok(())
}

#[test]
fn classification_clearance_survives_expiry_and_an_unavailable_source() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id =
        a.capture(json!({"kind":"html","text":"old","data":b64(b"<b>old</b>"),"source":"editor"}));
    a.store(|s| {
        std::fs::write(
            s.blobs.join(&id),
            encrypt(&s.key, TEST_SECRET.as_bytes(), &id)?,
        )?;
        Ok(())
    })?;
    a.execute_sql("UPDATE clips SET checked=0", []);
    a.sync()?;
    b.sync()?;
    // The sender upgrades with the drive unplugged. A newer device has
    // the complete data and its user clears the detector's false positive.
    let original = a.store.borrow().blobs.join(&id);
    let away = a.dir.path().join("away");
    std::fs::rename(&original, &away)?;
    a.store(Store::reclassify)?;
    assert_eq!(a.query::<i64>("SELECT checked FROM clips"), -1);
    assert!(b.query::<bool>("SELECT private FROM clips"));
    b.native("declassify", json!({"id":id}))?;
    b.execute_sql("UPDATE clips SET created=0,grace=0", []);
    b.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert!(!b.has(&id));
    b.sync()?;
    a.sync()?;
    assert_eq!(a.query::<i64>("SELECT checked FROM clips"), -1);
    // A restart while still disconnected must neither unmask nor
    // authorize agent access if a new text signature now matches.
    a.execute_sql("UPDATE clips SET text='Huginn2026!'", []);
    a.store(Store::reclassify)?;
    assert_eq!(a.query::<i64>("SELECT checked FROM clips"), -1);
    std::fs::rename(&away, &original)?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    a.sync()?;
    assert!(a.query::<bool>(
        "SELECT NOT private AND declassified AND syncable AND agent_blocked FROM clips"
    ));
    assert!(!relay.row(&id).unwrap().deleted);
    Ok(())
}

/// A relay, two devices and the ID of a shared capture.
type SyncedCapture = (Rc<Relay>, Rc<Node>, Rc<Node>, String);

fn private_import() -> Result<SyncedCapture> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    // Simulate a sender whose detector did not flag this text.
    let id = a.capture(text("older text"));
    a.execute_sql(
        "UPDATE clips SET text='Huginn2026!',checked=0,created=?",
        [now() - 40 * DAY],
    );
    a.sync()?;
    b.sync()?;
    assert!(b.query::<bool>("SELECT private AND NOT syncable FROM clips"));
    Ok((relay, a, b, id))
}

#[test]
fn private_clearance_preserves_an_already_received_pin_label_and_retention() -> Result<()> {
    let (relay, a, b, id) = private_import()?;
    // A repeat, a pin removed and then restored, all before the next pull.
    let repeated = now();
    a.execute_sql("UPDATE clips SET created=?", [repeated]);
    a.store(|s| store::queue_put(&s.db, &id, store::EDIT_DATE))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":"Important"}))?;
    a.sync()?;
    let before = relay.row(&id).unwrap();
    assert!(before.keep && before.grace > 0);
    b.sync()?;
    assert!(
        b.query::<bool>("SELECT private AND pinned AND label='Important' AND grace>0 FROM clips")
    );
    assert_eq!(b.query::<i64>("SELECT created FROM clips"), repeated);
    assert_eq!(relay.row(&id).unwrap().nonce, before.nonce);
    b.native("declassify", json!({"id":id}))?;
    b.sync()?;
    a.sync()?;
    let after = relay.row(&id).unwrap();
    assert!(after.keep);
    assert_eq!((after.anchor, after.grace), (before.anchor, before.grace));
    assert!(a.query::<bool>("SELECT pinned AND label='Important' AND declassified FROM clips"));
    relay.advance(60 * DAY);
    relay.sweep();
    assert!(!relay.row(&id).unwrap().expired);
    Ok(())
}

#[test]
fn private_clearance_merges_only_real_edits_after_a_push_conflict() -> Result<()> {
    let (relay, a, b, id) = private_import()?;
    b.native("declassify", json!({"id":id}))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":"Important"}))?;
    let peer = a.clone();
    *relay.before_push.borrow_mut() = Some(Box::new(move || {
        peer.sync().unwrap();
    }));
    assert_eq!(b.sync_once()?["more"], true);
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(
            node.query::<bool>("SELECT pinned AND label='Important' AND declassified FROM clips")
        );
    }
    Ok(())
}

#[test]
fn private_clearance_after_expiry_keeps_concurrent_peer_protection() -> Result<()> {
    let (relay, a, b, id) = private_import()?;
    b.native("declassify", json!({"id":id}))?;
    b.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert!(!b.has(&id));
    a.native("edit", json!({"id":id,"pinned":true,"label":"Important"}))?;
    a.sync()?;
    b.sync()?;
    a.sync()?;
    assert!(relay.row(&id).unwrap().keep);
    for node in [&a, &b] {
        assert!(
            node.query::<bool>("SELECT pinned AND label='Important' AND declassified FROM clips")
        );
    }
    Ok(())
}

#[test]
fn private_clearance_preserves_only_the_locally_edited_field_and_repeat() -> Result<()> {
    let (relay, a, b, id) = private_import()?;
    let c = Node::joined(&relay, &a, "Phone");
    let repeat = b.native("capture", text("Huginn2026!"))?;
    assert_eq!(repeat["id"], id);
    let date = b.query::<i64>("SELECT created FROM clips");
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.native("edit", json!({"id":id,"pinned":false,"label":"Peer"}))?;
    a.sync()?;
    let head = relay.head();
    b.sync()?;
    c.sync()?;
    assert_eq!(relay.head(), head);
    assert!(b.query::<bool>("SELECT private AND pinned AND label='Peer' FROM clips"));
    b.native("declassify", json!({"id":id}))?;
    assert_eq!(
        b.query::<i64>("SELECT edits FROM pending"),
        store::EDIT_DATE | store::EDIT_PIN | store::EDIT_CLEARED
    );
    b.sync()?;
    for node in [&a, &b, &c] {
        node.sync()?;
        assert!(node.query::<bool>(
            "SELECT NOT private AND pinned AND label='Peer' AND declassified FROM clips"
        ));
        assert_eq!(node.query::<i64>("SELECT created FROM clips"), date);
        assert_eq!(
            node.native("list", json!({}))?["items"][0]["grantable"],
            Rc::ptr_eq(node, &b)
        );
    }
    assert_eq!(relay.head(), head + 1);
    Ok(())
}

#[test]
fn private_clearance_while_detached_keeps_the_peers_pin_and_the_local_label() -> Result<()> {
    let (relay, a, b, id) = private_import()?;
    b.call("forgetAccount", json!({}))?;
    b.native("edit", json!({"id":id,"pinned":false,"label":"Local"}))?;
    b.native("declassify", json!({"id":id}))?;
    assert_eq!(
        b.query::<i64>("SELECT edits FROM parked"),
        store::EDIT_LABEL | store::EDIT_CLEARED
    );
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    b.sync()?;
    a.sync()?;
    assert!(a.query::<bool>("SELECT pinned AND label='Local' AND declassified FROM clips"));
    assert!(relay.row(&id).unwrap().keep);
    Ok(())
}

fn expire_while_private(relay: &Relay, b: &Node, id: &str) -> Result<()> {
    relay.advance(16 * DAY);
    relay.sweep();
    relay.state.borrow_mut().time = now();
    assert!(relay.row(id).unwrap().expired);
    let head = relay.head();
    b.sync()?;
    assert_eq!(relay.head(), head);
    assert!(b.has(id));
    assert_eq!(b.query::<i64>("SELECT count(*) FROM versions"), 0);
    assert_eq!(
        b.query::<i64>("SELECT count(*) FROM tombstones WHERE NOT manual"),
        1
    );
    Ok(())
}

#[test]
fn private_edits_survive_relay_expiry_and_merge_into_the_peers_replacement() -> Result<()> {
    for pin_here in [true, false] {
        let (relay, a, b, id) = private_import()?;
        let pin = json!({"id":id,"pinned":true,"label":""});
        let label = json!({"id":id,"pinned":false,"label":"Keep"});
        let (local, peer) = if pin_here { (pin, label) } else { (label, pin) };
        b.native("edit", local)?;
        expire_while_private(&relay, &b, &id)?;
        a.native("edit", peer)?;
        a.sync()?;
        let replacement = replacement_id(&a.root(), &id);
        b.sync()?;
        assert!(b.has(&replacement) && b.has(&id));
        b.native("declassify", json!({"id":id}))?;
        b.sync()?;
        a.sync()?;
        for node in [&a, &b] {
            assert!(node.has(&replacement) && !node.has(&id));
            assert!(
                node.query::<bool>("SELECT pinned AND label='Keep' AND declassified FROM clips")
            );
            assert_eq!(node.query::<i64>("SELECT count(*) FROM pending"), 0);
        }
    }
    Ok(())
}

#[test]
fn private_edits_end_with_local_removal_after_relay_expiry() -> Result<()> {
    for (manual, detached) in [(true, false), (false, false), (false, true)] {
        let (relay, a, b, id) = private_import()?;
        b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
        if !manual {
            b.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
            // Local retention and grace have both elapsed before the pull.
            b.execute_sql("UPDATE clips SET grace=?", [now() - 1]);
        }
        expire_while_private(&relay, &b, &id)?;
        assert_eq!(
            b.query::<i64>(
                "SELECT count(*) FROM pending WHERE op='put' AND expired_created IS NULL"
            ),
            1
        );
        let head = relay.head();
        if detached {
            b.call("forgetAccount", json!({}))?;
            assert_eq!(b.query::<i64>("SELECT count(*) FROM parked"), 1);
        }
        if manual {
            b.native("delete", json!({"id":id}))?;
        } else {
            b.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
        }
        assert!(!b.has(&id));
        assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 0);
        assert_eq!(b.query::<i64>("SELECT count(*) FROM parked"), 0);
        if detached {
            b.join(s(&a.call("pair", json!({}))?, "code"))?;
        }
        b.sync()?;
        assert_eq!(relay.head(), head);
    }
    Ok(())
}

fn expired_unpin_for_private_reimport() -> Result<SyncedCapture> {
    let (relay, a, b, id) = private_import()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    b.sync()?;
    a.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
    a.execute_sql("UPDATE clips SET grace=?", [now() - 1]);
    a.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert!(!a.has(&id));
    assert!(a.query::<bool>(
        "SELECT expired_created IS NOT NULL AND expired_grace IS NOT NULL FROM pending"
    ));
    a.store(|s| s.rescan())?;
    Ok((relay, a, b, id))
}

#[test]
fn private_reimport_keeps_the_offline_unpin_until_peer_clearance() -> Result<()> {
    let (relay, a, b, id) = expired_unpin_for_private_reimport()?;
    a.sync()?;
    assert!(a.query::<bool>("SELECT private AND NOT pinned FROM clips"));
    assert!(relay.row(&id).unwrap().keep);
    // A peer still has the pin. Its clearance permits the waiting unpin
    // to travel, without erasing the label it added in the meantime.
    b.native("edit", json!({"id":id,"pinned":true,"label":"New"}))?;
    b.native("declassify", json!({"id":id}))?;
    b.sync()?;
    a.sync()?;
    b.sync()?;
    for node in [&a, &b] {
        assert!(node.query::<bool>("SELECT NOT private AND NOT pinned AND label='New' FROM clips"));
    }
    Ok(())
}

#[test]
fn private_reimport_resets_backoff_before_the_next_snapshot() -> Result<()> {
    let (_relay, a, _, id) = expired_unpin_for_private_reimport()?;
    a.execute_sql(
        "UPDATE pending SET conflicts=3,failures=1,retry_at=?",
        [now() + DAY],
    );
    let report = a.sync()?;
    assert!(a.query::<bool>("SELECT private AND NOT syncable FROM clips"));
    assert!(a.query::<bool>("SELECT conflicts=0 AND failures=0 AND retry_at=0 FROM pending"));
    assert!(codes(&report).is_empty());
    a.execute_sql("UPDATE versions SET stale=1", []);
    let root = a.root();
    a.store(|s| s.finish_snapshot(&root))?;
    assert_eq!(a.query::<i64>("SELECT count(*) FROM versions"), 0);
    assert!(a.has(&id));
    Ok(())
}

#[test]
fn private_storage_mask_suspends_retries_until_the_source_verifies() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(
        json!({"kind":"html","text":"fallback","data":b64(b"<b>old</b>"),"source":"editor"}),
    );
    a.sync()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.execute_sql(
        "UPDATE pending SET conflicts=3,failures=1,retry_at=?",
        [now() + DAY],
    );
    let path = a.store.borrow().blobs.join(&id);
    let away = a.dir.path().join("away");
    std::fs::rename(&path, &away)?;
    a.execute_sql("UPDATE clips SET checked=0", []);
    a.store(Store::reclassify)?;
    assert!(a.query::<bool>("SELECT private AND checked<0 FROM clips"));
    assert!(a.query::<bool>("SELECT conflicts=0 AND failures=0 AND retry_at=0 FROM pending"));
    // A missing snapshot version still cannot rekey the masked copy.
    let root = a.root();
    a.execute_sql("UPDATE versions SET stale=1", []);
    a.store(|s| s.finish_snapshot(&root))?;
    assert!(a.query::<bool>("SELECT retry_at=0 AND failures=0 FROM pending"));
    std::fs::rename(away, path)?;
    a.store(Store::reclassify)?;
    a.store(|s| s.finish_snapshot(&root))?;
    assert!(!a.has(&id) && a.has(&replacement_id(&root, &id)));
    Ok(())
}

#[test]
fn private_puts_do_not_report_upload_problems_but_deletions_still_do() -> Result<()> {
    let (_relay, _, b, id) = private_import()?;
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    // Even stale counters must not report a problem for an ineligible put.
    b.execute_sql("UPDATE pending SET conflicts=3,failures=1", []);
    let problems = |s: &mut Store| -> Result<Vec<String>> {
        let mut problems = Vec::new();
        s.sync_problems(&mut problems)?;
        Ok(codes(&json!({"problems":problems})))
    };
    assert!(b.store(problems)?.is_empty());
    b.store(|s| store::queue_delete(&s.db, &id))?;
    b.execute_sql("UPDATE pending SET conflicts=3", []);
    assert_eq!(b.store(problems)?, ["conflict"]);
    Ok(())
}

#[test]
fn classification_keeps_a_private_import_local_until_cleared_after_peer_deletion() -> Result<()> {
    let (relay, a, b, id) = private_import()?;
    b.native("edit", json!({"id":id,"pinned":true,"label":"local"}))?;
    a.native("edit", json!({"id":id,"pinned":false,"label":"peer"}))?;
    a.sync()?;
    b.sync()?;
    assert!(b.query::<bool>("SELECT pinned AND label='local' FROM clips"));
    a.native("delete", json!({"id":id}))?;
    a.sync()?;
    b.sync()?;
    assert!(b.has(&id));
    b.native("declassify", json!({"id":id}))?;
    b.sync()?;
    a.sync()?;
    let fresh = b.query::<String>("SELECT id FROM clips");
    assert_ne!(id, fresh);
    assert!(a.has(&fresh));
    assert!(relay.row(&id).unwrap().deleted);
    Ok(())
}

#[test]
fn classification_keeps_a_clearance_when_a_peer_reissued_the_clip_first() -> Result<()> {
    let (_tmp, mut db) = test_store();
    let root = [8; 32];
    let mut clip = text("Huginn2026!");
    db.capture(&clip, Origin::Native)?;
    let id = ids(&db)[0].clone();
    db.declassify(&id)?;
    // During a rescan the peer's replacement can arrive before expiry
    // of the version we just cleared, under the same deterministic ID.
    let replacement = replacement_id(&root, &id);
    clip["id"] = json!(replacement);
    clip["device"] = json!("Old");
    db.capture(&clip, Origin::Remote)?;
    assert_eq!(db.full(&replacement)?["private"], true);
    db.reissue(&root, &id, false)?;
    assert_eq!(db.full(&replacement)?["private"], false);
    db.native("grant", &json!({"id":replacement}))?;
    assert_eq!(next(&db, &root)?.id, replacement);
    Ok(())
}

#[test]
fn classification_checks_an_older_record_that_returns_after_local_discard() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(
        json!({"kind":"html","text":"fallback","data":b64(b"<b>old</b>"),"source":"editor"}),
    );
    // Simulate content published by a detector predating this signature.
    a.store(|s| {
        std::fs::write(
            s.blobs.join(&id),
            encrypt(&s.key, TEST_SECRET.as_bytes(), &id)?,
        )?;
        Ok(())
    })?;
    a.sync()?;
    b.sync()?;
    assert!(!b.query::<bool>("SELECT private FROM clips"));
    std::fs::rename(
        b.store.borrow().blobs.join(&id),
        b.dir.path().join("missing"),
    )?;
    b.execute_sql("UPDATE clips SET checked=0", []);
    b.store(Store::reclassify)?;
    assert_eq!(b.query::<i64>("SELECT checked FROM clips"), -1);
    b.native("delete", json!({"id":id}))?;
    assert_eq!(
        code_of(b.native("archiveDelete", json!({"id":id})).unwrap_err()),
        "not_found"
    );
    let mut legacy = a.store.borrow().full(&id)?;
    legacy["grace"] = json!(0);
    legacy["pinned"] = json!(true);
    legacy["detector"] = json!(0);
    let nonce = Uuid::new_v4().to_string();
    relay.insert_v1(
        &id,
        &nonce,
        0,
        encrypt(
            &a.root(),
            &serde_json::to_vec(&legacy)?,
            &aad(&id, &nonce, Retention::V1 { expires: 0 }),
        )?,
    );
    b.sync()?;
    assert!(b.query::<bool>("SELECT private AND pinned AND NOT syncable FROM clips"));
    assert_eq!(relay.row(&id).unwrap().nonce, nonce);
    assert!(a.has(&id));
    Ok(())
}

#[test]
fn peers_apply_the_capture_rules_and_never_see_local_fields() -> Result<()> {
    let (_a, mut a) = test_store();
    let (_b, mut b) = test_store();
    let root = [3; 32];
    a.capture(&text("shared rules"), Origin::Native)?;
    let change = next(&a, &root)?;
    edited(&change, &root, |data| {
        for local in LOCAL_FIELDS {
            assert!(data.get(local).is_none(), "{local} was uploaded");
        }
    })?;
    let refused: [(Edit, &str); 7] = [
        (|data| data["detector"] = json!(-1), "invalid"),
        (|data| data["declassified"] = json!(1), "invalid"),
        (|data| data["label"] = json!("x".repeat(129)), "invalid"),
        (
            |data| data["text"] = json!("x".repeat(1024 * 1024 + 1)),
            "invalid",
        ),
        (|data| data["source"] = json!(""), "invalid"),
        (|data| data["kind"] = json!("file"), "invalid"),
        (|data| data["kind"] = json!("svg"), "unsupported"),
    ];
    for (edit, reason) in refused {
        assert!(!b.receive(&root, edited(&change, &root, edit)?)?);
        assert_eq!(reason_of(&b, &change.id).as_deref(), Some(reason));
        assert!(!b.has_clip(&change.id)?);
    }
    let jpeg = edited(&change, &root, |data| {
        data["kind"] = json!("jpeg");
        data["data"] = json!(b64(b"jpeg bytes"));
    })?;
    assert!(b.receive(&root, jpeg)?);
    assert_eq!(b.full(&change.id)?["data"], b64(b"jpeg bytes"));
    Ok(())
}

#[test]
fn malformed_requests_are_invalid() {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    assert_eq!(
        code_of(execute(&*a, "sync", &json!({})).unwrap_err()),
        "invalid"
    );
    assert_eq!(code_of(a.call("revoke", json!({})).unwrap_err()), "invalid");
    assert_eq!(code_of(a.call("rename", json!({})).unwrap_err()), "invalid");
    assert_eq!(
        code_of(execute(&*a, "bootstrap", &json!({})).unwrap_err()),
        "invalid"
    );
    for days in [-1, 36501] {
        let error = a.native("retention", json!({"days":days})).unwrap_err();
        assert_eq!(code_of(error), "invalid");
    }
    assert_eq!(a.native("retention", json!({"days":7})).unwrap()["days"], 7);
}

#[test]
fn rescued_ciphertext_is_idempotent_and_invalid_metadata_is_set_aside() -> Result<()> {
    let (_a, mut a) = test_store();
    let (_b, mut b) = test_store();
    let root = [9; 32];
    let keys = pair();
    a.public = Some(key(req(&keys, "publicKey")?)?);
    a.capture(&text(TEST_SECRET), Origin::Local)?;
    let flagged: String = a.db.query_row("SELECT id FROM vault", [], |r| r.get(0))?;
    let rescued = a.vault(
        "rescue",
        &json!({"id":flagged,"privateKey":keys["privateKey"]}),
    )?;
    let mut malformed = next(&a, &root)?;
    let mut data = a.full(&malformed.id)?;
    data["grace"] = json!(0);
    data["importId"] = json!("foreign");
    malformed.payload = Payload::Data(encrypt(
        &root,
        &serde_json::to_vec(&data)?,
        &aad(&malformed.id, &malformed.nonce, malformed.retention),
    )?);
    let id = malformed.id.clone();
    assert!(!b.receive(&root, malformed)?);
    assert_eq!(reason_of(&b, &id).as_deref(), Some("invalid"));
    assert!(!b.has_clip(&id)?);
    b.receive(&root, next(&a, &root)?)?;
    b.receive(&root, next(&a, &root)?)?;
    assert_eq!(reason_of(&b, &id), None);
    assert_eq!(b.full(req(&rescued, "id")?)?["text"], TEST_SECRET);
    assert_eq!(b.list(&json!({}))?["items"].as_array().unwrap().len(), 1);
    assert!(!b.db.prepare("SELECT 1 FROM vault")?.exists([])?);
    assert_eq!(
        b.agent(&agent::request(json!({"op":"history","agent":"reader"})))?["items"],
        json!([])
    );
    Ok(())
}

#[test]
fn a_policy_change_uploads_no_clip_and_cannot_unpin_an_offline_edit() -> Result<()> {
    let (_a, mut a) = test_store();
    let (_b, mut b) = test_store();
    let root = [6; 32];
    a.capture(&text("retain me"), Origin::Local)?;
    let id = ids(&a)[0].clone();
    b.receive(&root, next(&a, &root)?)?;
    b.set_days(10, true)?;
    assert!(b.next_upload(&root)?.is_none());
    a.native("edit", &json!({"id":id,"pinned":true,"label":"Board"}))?;
    b.receive(&root, next(&a, &root)?)?;
    assert!(b.next_upload(&root)?.is_none());
    assert_eq!(
        b.list(&json!({"label":"Board"}))?["items"][0]["pinned"],
        true
    );
    Ok(())
}

#[test]
fn retention_sent_to_the_relay_is_rounded_to_a_day() -> Result<()> {
    let (_a, mut a) = test_store();
    a.capture(&text("rounded"), Origin::Local)?;
    let created: i64 =
        a.db.query_row("SELECT created FROM clips", [], |r| r.get(0))?;
    let (keep, anchor, grace) = a.next_upload(&[1; 32])?.unwrap().retention;
    assert!(!keep);
    assert_eq!(anchor % DAY, 0);
    assert!((created..created + DAY).contains(&anchor));
    assert_eq!(grace, 0);
    Ok(())
}

#[test]
fn repeated_conflicts_rescan_once_then_wait_per_upload() -> Result<()> {
    let (_a, mut a) = test_store();
    a.db.execute("UPDATE settings SET v='9' WHERE k='cursor'", [])?;
    a.db.execute("INSERT INTO versions(id,nonce) VALUES('x','y')", [])?;
    a.db.execute_batch("INSERT INTO pending(id,op,nonce) VALUES('x','put','n'),('z','put','m')")?;
    assert_eq!(a.conflict("x", "n")?, Conflict::First);
    // Another upload's conflicts never reset this one's.
    assert_eq!(a.conflict("z", "m")?, Conflict::First);
    assert_eq!(a.conflict("x", "n")?, Conflict::Rescan);
    assert_eq!(a.cursor()?, 0);
    assert!(
        a.db.prepare("SELECT 1 FROM versions WHERE stale")?
            .exists([])?
    );
    assert_eq!(a.conflict("x", "n")?, Conflict::Stuck);
    assert_eq!(a.conflict("z", "m")?, Conflict::Rescan);
    Ok(())
}

#[test]
fn restore_clears_conflict_backoff_but_keeps_attachment_retries() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let stuck = a.capture(text("waiting after conflicts"));
    let unavailable = a.capture(photo("waiting for its attachment"));
    let nonce = a.query::<String>("SELECT nonce FROM pending ORDER BY rowid LIMIT 1");
    a.store(|s| {
        for _ in 0..3 {
            s.conflict(&stuck, &nonce)?;
        }
        s.defer_upload(&unavailable)?;
        assert!(s.next_pending()?.is_none());
        s.begin_restore("replacement-epoch")?;
        assert_eq!(
            s.next_pending()?
                .context("conflict delay survived restore")?
                .id,
            stuck
        );
        Ok(())
    })?;
    assert_eq!(a.query::<i64>("SELECT sum(conflicts) FROM pending"), 0);
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM pending WHERE failures=1 AND retry_at>0"),
        1
    );
    Ok(())
}

#[test]
fn uploads_that_keep_conflicting_never_starve_the_rest() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let first = a.capture(text("first"));
    let second = a.capture(text("second"));
    let third = a.capture(text("last"));
    // The relay holds the first two nonces for other IDs: every push of them
    // conflicts, and pulling cannot help.
    for id in [&first, &second] {
        let nonce: String = a.query(&format!("SELECT nonce FROM pending WHERE id='{id}'"));
        relay
            .state
            .borrow_mut()
            .operations
            .insert(nonce, Uuid::new_v4().to_string());
    }
    let mut last = json!({});
    for _ in 0..12 {
        last = a.sync_once()?;
        if last["more"] == false {
            break;
        }
    }
    assert_eq!(last["more"], false);
    assert!(relay.row(&third).is_some());
    assert_eq!(
        codes(&last)
            .iter()
            .filter(|code| *code == "conflict")
            .count(),
        1
    );
    Ok(())
}

#[test]
fn local_retention_applies_whenever_sync_is_off() -> Result<()> {
    let (_t, mut db) = test_store();
    let old = now() - 31 * DAY;
    for body in ["waiting", "abandoned", "tombstoned"] {
        db.capture(&text(body), Origin::Local)?;
    }
    db.db.execute("UPDATE clips SET created=?", [old])?;
    let id = |db: &Store, body: &str| -> String {
        db.db
            .query_row("SELECT id FROM clips WHERE text=?", [body], |r| r.get(0))
            .unwrap()
    };
    let abandoned = id(&db, "abandoned");
    let tombstoned = id(&db, "tombstoned");
    // Uploaded long ago, but the relay never sent a tombstone.
    db.db.execute(
        "UPDATE clips SET created=? WHERE id=?",
        params![old - RELAY_HOLD, abandoned],
    )?;
    db.db
        .execute("DELETE FROM pending WHERE id!=?", [id(&db, "waiting")])?;
    db.db
        .execute("INSERT INTO tombstones VALUES(?,0,0)", [&tombstoned])?;
    assert_eq!(
        db.maintain(&json!({})).map_err(code_of).unwrap_err(),
        "invalid"
    );
    db.maintain(&json!({"syncEnabled":true}))?;
    assert_eq!(
        db.list(&json!({}))?["items"]
            .as_array()
            .unwrap()
            .iter()
            .map(|item| s(item, "text").to_owned())
            .collect::<Vec<_>>(),
        ["waiting"]
    );
    assert!(!db.db.prepare("SELECT 1 FROM tombstones")?.exists([])?);
    // Turning sync off expires by the local setting alone.
    db.maintain(&json!({"syncEnabled":false}))?;
    assert_eq!(db.list(&json!({}))?["items"], json!([]));
    assert!(!db.db.prepare("SELECT 1 FROM pending")?.exists([])?);
    Ok(())
}

#[test]
fn snapshot_after_pruning_delivers_manual_deletes_and_expiries() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let kept = a.capture(json!({"kind":"text","text":"keep me","source":"editor","label":"Board"}));
    let old = a.capture(text("old"));
    a.execute_sql(
        "UPDATE clips SET created=? WHERE id=?",
        params![now() - 31 * DAY, old],
    );
    a.sync()?;
    b.sync()?;
    assert!(b.has(&kept) && b.has(&old));
    // While the laptop is away: a manual delete, an expiry, then pruning.
    a.native("delete", json!({"id":kept}))?;
    a.sync()?;
    relay.advance(GRACE + 2 * DAY);
    relay.sweep();
    relay.prune();
    // Age the relay fixtures, not the clock reported to the device.
    relay.state.borrow_mut().time = now();
    b.native("edit", json!({"id":kept,"pinned":true,"label":"Board"}))?;
    b.sync()?;
    assert!(!b.has(&kept) && !b.has(&old));
    assert!(!b.has(&replacement_id(&b.root(), &kept)));
    assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 0);
    assert!(b.store.borrow().deleted_manually(&kept)?);
    assert!(relay.row(&kept).is_none());
    a.sync()?;
    assert!(!a.has(&kept) && !a.has(&replacement_id(&a.root(), &kept)));
    Ok(())
}

/// Clips captured `days` ago, oldest first, one per entry.
fn captured(node: &Node, days: &[i64]) -> Vec<String> {
    captured_at(node, now(), days)
}

fn captured_at(node: &Node, base: i64, days: &[i64]) -> Vec<String> {
    days.iter()
        .enumerate()
        .map(|(i, back)| {
            node.capture(
                json!({"kind":"text","text":format!("clip {i} {}", Uuid::new_v4()),"source":"app",
                "created":base - back * DAY}),
            )
        })
        .collect()
}

/// The order in which `node` received clips, as its history rowids show.
fn arrival(node: &Node) -> Vec<String> {
    let store = node.store.borrow();
    let mut statement = store
        .db
        .prepare("SELECT id FROM clips ORDER BY rowid")
        .unwrap();
    statement
        .query_map([], |r| r.get(0))
        .unwrap()
        .collect::<rusqlite::Result<_>>()
        .unwrap()
}

#[test]
fn gap_a_device_far_behind_receives_the_newest_capture_days_first() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    // Five days, eight clips a day, captured oldest first.
    let days = (0..40).map(|i| 4 - i / 8).collect::<Vec<_>>();
    // Keep every capture and the loading cutoff relative to the same UTC
    // noon, safely in the past even when the test straddles midnight.
    let yesterday_noon = now().div_euclid(DAY) * DAY - DAY / 2;
    let ids = captured_at(&a, yesterday_noon, &days);
    a.sync()?;
    let b = Node::new(&relay, "Laptop");
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    // The first page finds more waiting and opens the gap.
    let opened = b.sync_once()?;
    assert_eq!(
        (opened["more"].clone(), opened["loading"].clone()),
        (json!(true), json!({}))
    );
    assert!(arrival(&b).is_empty());
    let first = b.sync_once()?;
    let newest = &ids[24..];
    assert_eq!(arrival(&b).len(), 16);
    assert!(arrival(&b).iter().all(|id| newest.contains(id)));
    // Everything from the newest two days is here, so the row sits below
    // the second newest day.
    let anchor = round_up_to_day(yesterday_noon - DAY);
    assert_eq!(first["loading"], json!({"until": anchor - DAY}));
    // A clip edited during the gap leaves it and follows above the top.
    let edited = &ids[0];
    a.native("edit", json!({"id":edited,"pinned":true,"label":""}))?;
    let late = a.capture(text("captured during the gap"));
    a.sync()?;
    let reply = b.sync()?;
    assert!(reply.get("loading").is_none());
    assert_eq!(b.store.borrow().gap()?, None);
    assert_eq!(b.store.borrow().cursor()?, relay.head());
    let order = arrival(&b);
    assert_eq!(order.len(), 41);
    assert_eq!(&order[39..], &[edited.clone(), late.clone()]);
    // Apart from the edit, capture days arrive newest first.
    let day_of = |id: &String| days[ids.iter().position(|i| i == id).unwrap()];
    let received = order[..39].iter().map(day_of).collect::<Vec<_>>();
    assert!(received.windows(2).all(|w| w[0] <= w[1]), "{received:?}");
    assert_eq!(
        b.query::<i64>(&format!("SELECT pinned FROM clips WHERE id='{edited}'")),
        1
    );
    Ok(())
}

#[test]
fn gap_catch_up_applies_deletions_after_the_clips_and_stops_loading_first() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let kept = captured(&a, &[9, 9, 9]);
    a.sync()?;
    b.sync()?;
    let cursor = b.store.borrow().cursor()?;
    a.native("delete", json!({"id":kept[0]}))?;
    let fresh = captured(&a, &[0; 20]);
    a.sync()?;
    let mut loading = Vec::new();
    loop {
        let reply = b.sync_once()?;
        loading.push(reply.get("loading").cloned());
        if reply["more"] == false {
            break;
        }
    }
    // The gap covered only what b had not seen.
    assert!(fresh.iter().all(|id| b.has(id)) && !b.has(&kept[0]) && b.has(&kept[1]));
    assert!(b.store.borrow().cursor()? > cursor);
    // The deletion ranks below every clip. Once only it remains, nothing
    // is missing any more: the loading row goes before the gap closes.
    let deletion = loading.iter().position(|l| l.is_none()).unwrap();
    assert!(deletion > 0 && loading[..deletion].iter().all(Option::is_some));
    Ok(())
}

#[test]
fn gap_snapshot_reads_past_pruned_tombstones_without_a_reset() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let gone = captured(&a, &[3; 18]);
    let removed = captured(&a, &[2]);
    a.sync()?;
    a.native("delete", json!({"id":removed[0]}))?;
    for id in &gone[..2] {
        a.native("delete", json!({"id":id}))?;
    }
    a.sync()?;
    relay.prune();
    let live = captured(&a, &[1; 20]);
    a.sync()?;
    let c = Node::joined(&relay, &a, "Phone");
    assert!(live.iter().chain(&gone[2..]).all(|id| c.has(id)));
    assert!(!c.has(&removed[0]) && !c.has(&gone[0]));
    assert_eq!(c.store.borrow().cursor()?, relay.head());
    // Deletions pruned from history still reach a snapshot.
    for id in gone[..2].iter().chain(&removed) {
        assert_eq!(
            c.query::<i64>(&format!("SELECT count(*) FROM tombstones WHERE id='{id}'")),
            1
        );
    }
    let pulls = relay.routes("/v2/pull");
    c.sync()?;
    assert_eq!(relay.routes("/v2/pull"), pulls + 1);
    Ok(())
}

#[test]
fn gap_a_restore_during_the_gap_rescans_and_republishes_what_the_relay_lost() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let ours = b.capture(text("only the relay copy is lost"));
    b.sync()?;
    captured(&a, &[1; 40]);
    a.sync()?;
    b.sync_once()?;
    b.sync_once()?;
    assert!(b.store.borrow().gap()?.is_some());
    {
        let mut state = relay.state.borrow_mut();
        state.epoch = Uuid::new_v4().to_string();
        state.history.remove(&ours);
    }
    b.sync_once()?;
    assert_eq!(b.store.borrow().gap()?, None);
    assert_eq!(b.store.borrow().cursor()?, 0);
    b.sync()?;
    assert!(relay.row(&ours).is_some_and(|row| !row.deleted));
    assert_eq!(
        b.query::<i64>("SELECT count(*) FROM settings WHERE k='restore'"),
        0
    );
    assert_eq!(b.query::<i64>("SELECT count(*) FROM clips"), 41);
    Ok(())
}

#[test]
fn gap_without_relay_support_the_stream_is_read_in_order() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let ids = captured(&a, &[2; 20]);
    a.sync()?;
    let b = Node::new(&relay, "Laptop");
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    b.sync_once()?;
    assert!(b.store.borrow().gap()?.is_some());
    // The relay was rolled back while the gap was open. Its answer is the
    // stream, which applies as it is, so alternating relays still progress.
    relay.state.borrow_mut().legacy = true;
    b.sync_once()?;
    assert_eq!(b.store.borrow().gap()?, None);
    assert_eq!(arrival(&b), ids[..16]);
    relay.state.borrow_mut().legacy = false;
    b.sync()?;
    assert_eq!(arrival(&b), ids);
    Ok(())
}

#[test]
fn gap_one_call_takes_steps_until_its_budget_ends() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let ids = captured(&a, &[1; 40]);
    a.sync()?;
    let b = Node::new(&relay, "Laptop");
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    b.budget.set(Duration::from_secs(60));
    let reply = b.sync_once()?;
    assert_eq!(reply["more"], false);
    assert!(reply.get("loading").is_none());
    assert!(ids.iter().all(|id| b.has(id)));
    Ok(())
}

#[test]
fn gap_undated_v1_clips_follow_the_dated_ones_with_the_row_after_every_clip() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let dated = captured(&a, &[0; 20]);
    let undated = captured(&a, &[1; 20]);
    a.sync()?;
    // Rewrite the second batch as protocol v1 did, with no capture day.
    for id in &undated {
        let mut legacy = a.store.borrow().full(id)?;
        legacy["grace"] = json!(0);
        legacy["detector"] = json!(0);
        let nonce = Uuid::new_v4().to_string();
        let aad = aad(id, &nonce, Retention::V1 { expires: 0 });
        relay.insert_v1(
            id,
            &nonce,
            0,
            encrypt(&a.root(), &serde_json::to_vec(&legacy)?, &aad)?,
        );
    }
    let b = Node::new(&relay, "Laptop");
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    let mut loading = Vec::new();
    loop {
        let reply = b.sync_once()?;
        loading.push(reply.get("loading").cloned());
        if reply["more"] == false {
            break;
        }
    }
    let order = arrival(&b);
    assert_eq!(order.len(), 40);
    assert!(order[..20].iter().all(|id| dated.contains(id)));
    assert!(order[20..].iter().all(|id| undated.contains(id)));
    // Open, 16 dated, 4 dated and 12 undated, 8 undated, then closed.
    let undated_phase = Some(json!({"until": 0}));
    assert_eq!(loading[2..4], [undated_phase.clone(), undated_phase]);
    assert!(loading[4..].iter().all(Option::is_none));
    Ok(())
}

#[test]
fn gap_an_expiry_pruned_while_the_gap_is_open_still_reaches_the_device() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    a.native("retention", json!({"days":30}))?;
    let old = a.capture(json!({"kind":"text","text":"old","created":now()-40*DAY,"source":"app"}));
    let fresh = captured(&a, &[0; 20]);
    a.sync()?;
    let b = Node::new(&relay, "Laptop");
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    // The snapshot opens its gap and receives every clip, the old one last.
    while !b.has(&old) {
        b.sync_once()?;
    }
    assert!(b.store.borrow().gap()?.is_some());
    // Suspended before the gap closes, long enough for the relay to expire
    // the old clip and forget its tombstone.
    relay.advance(16 * DAY);
    relay.sweep();
    relay.prune();
    relay.state.borrow_mut().time = now();
    b.sync()?;
    assert!(!b.has(&old));
    assert!(fresh.iter().all(|id| b.has(id)));
    assert_eq!(b.store.borrow().gap()?, None);
    assert_eq!(b.store.borrow().cursor()?, relay.head());
    Ok(())
}

#[test]
fn gap_a_legacy_answer_during_a_snapshot_still_finds_a_pruned_expiry() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    a.native("retention", json!({"days":30}))?;
    let old = a.capture(json!({"kind":"text","text":"old","created":now()-40*DAY,"source":"app"}));
    let fresh = captured(&a, &[0; 20]);
    a.sync()?;
    let b = Node::new(&relay, "Laptop");
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    while !b.has(&old) {
        b.sync_once()?;
    }
    relay.advance(16 * DAY);
    relay.sweep();
    relay.prune();
    relay.state.borrow_mut().time = now();
    // One answer from a relay without gaps, then the current one again.
    relay.state.borrow_mut().legacy = true;
    b.sync_once()?;
    relay.state.borrow_mut().legacy = false;
    b.sync()?;
    assert!(!b.has(&old));
    assert!(fresh.iter().all(|id| b.has(id)));
    assert_eq!(b.store.borrow().cursor()?, relay.head());
    Ok(())
}

#[test]
fn a_call_past_its_budget_starts_one_operation_and_the_phases_take_turns() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    a.sync()?;
    // More retries than calls, each of which spends the whole budget.
    for cursor in 1..=8 {
        a.execute_sql(
            "INSERT INTO unapplied(id,nonce,cursor,reason,version,at) VALUES(?,?,?,'invalid','0.0.0',0)",
            params![Uuid::new_v4().to_string(), Uuid::new_v4().to_string(), cursor],
        );
    }
    let ids = captured(&a, &[0]);
    let operations = || relay.routes("/v2/record") + relay.routes("/v2/push");
    for _ in 0..4 {
        let before = operations();
        assert_eq!(a.sync_once()?["more"], true);
        assert!(operations() <= before + 1);
    }
    // The upload had its turn while retries were still waiting.
    assert!(relay.row(&ids[0]).is_some());
    assert!(a.query::<i64>("SELECT count(*) FROM unapplied") > 0);
    Ok(())
}

/// Fill `node`'s gap, asserting it never holds both `id` and its
/// `replacement`. Returns whether the replacement waited for the expiry.
fn fill_gap_without_two_copies(node: &Node, id: &str, replacement: &str) -> Result<bool> {
    let mut waited = false;
    while node.store.borrow().gap()?.is_some() {
        node.sync_once()?;
        assert!(!(node.has(id) && node.has(replacement)));
        waited |= node.query::<bool>(&format!(
            "SELECT EXISTS(SELECT 1 FROM unapplied WHERE id='{replacement}' AND reason='{AWAITING_ORIGINAL}')"
        ));
    }
    Ok(waited)
}

#[test]
fn gap_a_replacement_waits_for_the_expiry_of_the_capture_it_replaces() -> Result<()> {
    let (_relay, a, b, id) = expired_capture()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    // The replacement fills a page with the news. The expiry of the
    // original ranks below every clip and comes on the next page.
    captured(&a, &[0; 15]);
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    b.sync_once()?;
    assert!(b.store.borrow().gap()?.is_some());
    // The device keeps editing the only copy it has.
    b.native("edit", json!({"id":id,"pinned":false,"label":"Mine"}))?;
    assert!(fill_gap_without_two_copies(&b, &id, &replacement)?);
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(!node.has(&id));
        assert!(node.query::<bool>(&format!(
            "SELECT pinned AND label='Mine' FROM clips WHERE id='{replacement}'"
        )));
        assert_eq!(node.query::<i64>("SELECT count(*) FROM unapplied"), 0);
    }
    Ok(())
}

#[test]
fn joining_again_a_replacement_waits_for_the_capture_edited_before_forgetting() -> Result<()> {
    let (relay, a, b, id) = expired_capture()?;
    b.native("edit", json!({"id":id,"pinned":false,"label":"Mine"}))?;
    b.call("forgetAccount", json!({}))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    captured(&a, &[0; 15]);
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    b.join(s(&a.call("pair", json!({}))?, "code"))?;
    b.sync_once()?;
    assert!(fill_gap_without_two_copies(&b, &id, &replacement)?);
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(!node.has(&id));
        assert!(node.query::<bool>(&format!(
            "SELECT pinned AND label='Mine' FROM clips WHERE id='{replacement}'"
        )));
    }
    assert!(relay.row(&replacement).is_some_and(|row| row.keep));
    Ok(())
}

#[test]
fn gap_a_replacement_of_a_replacement_waits_for_both_expiries() -> Result<()> {
    let (relay, a, b, x) = expired_capture()?;
    b.native("edit", json!({"id":x,"pinned":false,"label":"Offline"}))?;
    // A republishes X as Y, Y expires too, and A republishes Y as Z.
    a.native("edit", json!({"id":x,"pinned":false,"label":"First"}))?;
    a.sync()?;
    let y = replacement_id(&a.root(), &x);
    a.native("edit", json!({"id":y,"pinned":false,"label":""}))?;
    a.sync()?;
    relay.advance(16 * DAY);
    relay.sweep();
    assert!(relay.row(&y).unwrap().expired);
    a.native("edit", json!({"id":y,"pinned":false,"label":"Second"}))?;
    a.sync()?;
    let z = replacement_id(&a.root(), &y);
    assert!(a.has(&z) && relay.row(&z).is_some());
    captured(&a, &[0; 15]);
    a.sync()?;
    b.sync_once()?;
    assert!(b.store.borrow().gap()?.is_some());
    // B never holds a copy of X next to a later one, during the gap or
    // while it applies what the gap set aside.
    while b.sync_once()?["more"] == true {
        assert!([&x, &y, &z].iter().filter(|id| b.has(id)).count() <= 1);
    }
    a.sync()?;
    for node in [&a, &b] {
        assert!(!node.has(&x) && !node.has(&y));
        assert_eq!(
            node.query::<String>(&format!("SELECT label FROM clips WHERE id='{z}'")),
            "Offline"
        );
    }
    Ok(())
}

#[test]
fn gap_replacements_wait_for_expiries_the_relay_pruned() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    a.native("retention", json!({"days":30}))?;
    let ids = captured(&a, &[40, 40]);
    a.sync()?;
    b.sync()?;
    relay.advance(16 * DAY);
    relay.sweep();
    for id in &ids {
        b.native("edit", json!({"id":id,"pinned":false,"label":"Offline"}))?;
        a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    }
    a.sync()?;
    relay.prune();
    captured(&a, &[0; 16]);
    a.sync()?;
    while b.sync_once()?["more"] == true {
        for id in &ids {
            assert!(!(b.has(id) && b.has(&replacement_id(&a.root(), id))));
        }
    }
    a.sync()?;
    for node in [&a, &b] {
        assert_eq!(
            node.query::<i64>("SELECT count(*) FROM clips WHERE pinned AND label='Offline'"),
            2
        );
    }
    Ok(())
}

#[test]
fn gap_loading_lasts_until_the_waiting_replacements_are_here() -> Result<()> {
    let (relay, a, _b, id) = expired_capture()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    let created = a.query::<i64>(&format!(
        "SELECT created FROM clips WHERE id='{replacement}'"
    ));
    captured(&a, &[0; 16]);
    a.sync()?;
    let c = Node::new(&relay, "Phone");
    c.join(s(&a.call("pair", json!({}))?, "code"))?;
    let mut filled = false;
    loop {
        let reply = c.sync_once()?;
        let loading = reply.get("loading");
        assert_eq!(loading.is_none(), c.has(&replacement), "{reply}");
        // The gap is over, and the row stands where the replacement goes.
        if let Some(loading) = loading
            && c.store.borrow().waiting_until()?.is_some()
        {
            assert!(loading["until"].as_i64() >= Some(created));
            filled = true;
        }
        if reply["more"] == false {
            break;
        }
    }
    assert!(filled);
    Ok(())
}

/// What a peer does to a waiting replacement just before it is fetched.
enum Meanwhile {
    Edits,
    Deletes,
    /// The relay forgets it without leaving a tombstone.
    Loses,
}

#[test]
fn gap_a_waiting_replacement_a_peer_changes_keeps_loading_until_it_is_settled() -> Result<()> {
    for meanwhile in [Meanwhile::Edits, Meanwhile::Deletes, Meanwhile::Loses] {
        let (relay, a, b, id) = expired_capture()?;
        a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
        a.sync()?;
        let replacement = replacement_id(&a.root(), &id);
        captured(&a, &[0; 16]);
        a.sync()?;
        let (peer, server, target) = (a.clone(), relay.clone(), replacement.clone());
        let stays = matches!(meanwhile, Meanwhile::Edits);
        *relay.before_record.borrow_mut() = Some(Box::new(move || match meanwhile {
            Meanwhile::Edits => {
                let edit = json!({"id":target,"pinned":true,"label":"Newer"});
                peer.native("edit", edit).unwrap();
                peer.sync().unwrap();
            }
            Meanwhile::Deletes => {
                peer.native("delete", json!({"id":target})).unwrap();
                peer.sync().unwrap();
            }
            Meanwhile::Loses => {
                server.state.borrow_mut().history.remove(&target);
            }
        }));
        let mut calls = 0;
        loop {
            let waiting = relay.before_record.borrow().is_some();
            let reply = b.sync_once()?;
            // The call that missed it goes on, with the row still shown.
            if waiting && relay.before_record.borrow().is_none() {
                assert_eq!(reply["more"], true);
                assert!(reply.get("loading").is_some());
            }
            calls += 1;
            assert!(calls < 30, "the wait never ends");
            if reply["more"] == false {
                assert!(reply.get("loading").is_none());
                break;
            }
        }
        assert!(relay.before_record.borrow().is_none());
        assert_eq!(b.has(&replacement), stays);
        assert_eq!(b.query::<i64>("SELECT count(*) FROM unapplied"), 0);
        if stays {
            assert!(b.query::<bool>(&format!(
                "SELECT label='Newer' FROM clips WHERE id='{replacement}'"
            )));
        }
    }
    Ok(())
}

#[test]
fn loading_follows_the_gap_and_what_it_set_aside() {
    let at = |before| Some(Gap { top: 9, before });
    assert_eq!(loading(None, None), None);
    assert_eq!(loading(at(None), Some(5)), Some(json!({})));
    assert_eq!(
        loading(at(Some((3 * DAY, 7))), None),
        Some(json!({"until": 2 * DAY}))
    );
    // A capture day at the Unix epoch is a day like any other.
    assert_eq!(loading(at(Some((0, 7))), None), Some(json!({"until": 0})));
    assert_eq!(
        loading(at(Some((transport::UNDATED, 7))), None),
        Some(json!({"until": 0}))
    );
    assert_eq!(loading(at(Some((transport::ENDED, -7))), None), None);
    assert_eq!(
        loading(at(Some((transport::ENDED, -7))), Some(5)),
        Some(json!({"until": 5}))
    );
    assert_eq!(
        loading(at(Some((3 * DAY, 7))), Some(4 * DAY)),
        Some(json!({"until": 4 * DAY}))
    );
    assert_eq!(loading(None, Some(5)), Some(json!({"until": 5})));
}

#[test]
fn a_restore_reads_in_stream_order_and_protects_a_replacement() -> Result<()> {
    let (relay, a, b, x) = expired_capture()?;
    a.native("edit", json!({"id":x,"pinned":false,"label":"Kept"}))?;
    a.sync()?;
    b.sync()?;
    let y = replacement_id(&a.root(), &x);
    let old = relay.row(&y).unwrap();
    b.native("edit", json!({"id":y,"pinned":true,"label":"Kept"}))?;
    b.sync()?;
    a.sync()?;
    // Enough clips that any other rescan would open a gap.
    captured(&a, &[0; 16]);
    a.sync()?;
    b.sync()?;
    restore_relay(&relay, &y, old);
    b.sync_once()?;
    while b.query::<i64>("SELECT count(*) FROM settings WHERE k='restore'") > 0 {
        b.sync_once()?;
        assert!(b.store.borrow().gap()?.is_none());
    }
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(node.query::<bool>(&format!("SELECT pinned FROM clips WHERE id='{y}'")));
    }
    assert!(relay.row(&y).unwrap().keep);
    Ok(())
}

#[test]
fn a_call_past_its_budget_starts_no_further_upload() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    a.sync()?;
    captured(&a, &[0; 3]);
    let pushes = relay.routes("/v2/push");
    // The test budget is already spent when the first upload ends.
    assert_eq!(a.sync_once()?["more"], true);
    assert_eq!(relay.routes("/v2/push"), pushes + 1);
    a.budget.set(Duration::from_secs(60));
    assert_eq!(a.sync_once()?["more"], false);
    assert_eq!(relay.routes("/v2/push"), pushes + 3);
    Ok(())
}

#[test]
fn bad_records_are_set_aside_and_the_stream_continues() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let before = a.capture(text("before"));
    a.sync()?;
    relay.insert_v1(
        &Uuid::new_v4().to_string(),
        &Uuid::new_v4().to_string(),
        0,
        b"not an envelope at all, longer than forty bytes".to_vec(),
    );
    let future = Uuid::new_v4().to_string();
    let nonce = Uuid::new_v4().to_string();
    let clip = json!({"id":future,"kind":"hologram","text":"","ocr":"","purpose":"","agent":"",
        "source":"app","device":"Desk","created":now(),"grace":0,"label":"","pinned":true});
    relay.insert_v1(
        &future,
        &nonce,
        0,
        encrypt(
            &a.root(),
            &serde_json::to_vec(&clip)?,
            &aad(&future, &nonce, Retention::V1 { expires: 0 }),
        )?,
    );
    let image = a.capture(json!({"kind":"png","text":"large","source":"app",
        "data":b64((0..40_000).map(|i| (i % 251) as u8).collect::<Vec<_>>())}));
    let after = a.capture(text("after"));
    a.sync()?;
    let object = relay.row(&image).unwrap().object.unwrap();
    relay.state.borrow_mut().objects.remove(&object);
    let result = b.sync()?;
    assert!(b.has(&before) && b.has(&after) && !b.has(&image));
    assert_eq!(result["quarantined"], 3);
    assert!(codes(&result).contains(&"quarantined".to_owned()));
    assert_eq!(
        b.query::<String>("SELECT v FROM settings WHERE k='cursor'"),
        relay.head().to_string()
    );
    assert_eq!(
        reason_of(&b.store.borrow(), &future).as_deref(),
        Some("unsupported")
    );
    assert_eq!(
        reason_of(&b.store.borrow(), &image).as_deref(),
        Some("missing_blob")
    );
    // A different core version retries quarantined changes once.
    b.execute_sql("UPDATE unapplied SET version='0.0.0' WHERE id=?", [&future]);
    let records = relay.routes("/v2/record");
    b.sync()?;
    assert_eq!(relay.routes("/v2/record"), records + 1);
    assert_eq!(
        b.query::<String>(&format!(
            "SELECT version FROM unapplied WHERE id='{future}'"
        )),
        env!("CARGO_PKG_VERSION")
    );
    // A newer version replaces the one that was set aside.
    a.native("edit", json!({"id":image,"pinned":true,"label":""}))?;
    a.sync()?;
    let result = b.sync()?;
    assert!(b.has(&image));
    assert_eq!(result["quarantined"], 2);
    Ok(())
}

#[test]
fn spool_receives_attachments_and_maintenance_alone_reports_storage() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let blobs = b.store.borrow().blobs.clone();
    let away = b.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    let image =
        a.capture(json!({"kind":"png","text":"photo","source":"app","data":b64(b"pixels")}));
    let note = a.capture(text("note"));
    a.sync()?;
    let result = b.sync()?;
    assert!(b.has(&note) && b.has(&image));
    assert_eq!(b.store.borrow().full(&image)?["data"], b64(b"pixels"));
    assert!(!codes(&result).contains(&STORAGE.to_owned()));
    let maintenance = b.store(|db| db.maintain(&json!({"syncEnabled":true})))?;
    assert!(codes(&maintenance).contains(&STORAGE.to_owned()));
    assert_eq!(result["quarantined"], 0);
    assert_eq!(
        b.query::<String>("SELECT v FROM settings WHERE k='cursor'"),
        relay.head().to_string()
    );
    std::fs::rename(&away, &blobs)?;
    let result = b.sync()?;
    assert!(b.has(&image));
    assert!(codes(&result).is_empty());
    assert_eq!(b.query::<i64>("SELECT count(*) FROM unapplied"), 0);
    Ok(())
}

#[test]
fn a_restored_relay_is_rescanned_and_gets_lost_items_back() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let first = a.capture(text("first"));
    let second = a.capture(text("second"));
    a.sync()?;
    b.sync()?;
    {
        let mut state = relay.state.borrow_mut();
        state.epoch = Uuid::new_v4().to_string();
        state.history.remove(&second);
    }
    b.sync()?;
    assert!(relay.row(&second).is_some_and(|row| !row.deleted));
    assert_eq!(
        b.query::<String>("SELECT v FROM settings WHERE k='epoch'"),
        relay.state.borrow().epoch
    );
    assert_eq!(
        b.query::<i64>("SELECT count(*) FROM settings WHERE k='restore'"),
        0
    );
    a.sync()?;
    for node in [&a, &b] {
        assert!(node.has(&first) && node.has(&second));
        assert_eq!(node.query::<i64>("SELECT count(*) FROM pending"), 0);
    }
    Ok(())
}

/// AR-S7: a relay restored from an older copy.
fn restore_relay(relay: &Relay, id: &str, row: Row) {
    let mut state = relay.state.borrow_mut();
    state.epoch = Uuid::new_v4().to_string();
    state.history.insert(id.to_owned(), row);
}

#[test]
fn a_restored_relay_never_resurrects_a_manual_deletion() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("deleted before the backup was restored"));
    a.sync()?;
    b.sync()?;
    let old = relay.row(&id).unwrap();
    a.native("delete", json!({"id":id}))?;
    a.sync()?;
    b.sync()?;
    restore_relay(&relay, &id, old);
    a.sync()?;
    b.sync()?;
    let c = Node::joined(&relay, &a, "Phone");
    assert!(!a.has(&id) && !b.has(&id) && !c.has(&id));
    assert!(
        relay
            .row(&id)
            .is_some_and(|row| row.deleted && !row.expired)
    );
    Ok(())
}

#[test]
fn restore_on_a_private_import_keeps_protection_without_claiming_peer_edits() -> Result<()> {
    for repeat in [false, true] {
        let (relay, a, b, id) = private_import()?;
        let backup = relay.row(&id).unwrap();
        a.native("edit", json!({"id":id,"pinned":true,"label":"Old"}))?;
        a.sync()?;
        if repeat {
            b.native("capture", text("Huginn2026!"))?;
        }
        b.sync()?;
        let before = b.query::<i64>("SELECT coalesce(sum(edits),0) FROM pending");
        assert_eq!(before, if repeat { store::EDIT_DATE } else { 0 });
        restore_relay(&relay, &id, backup);
        b.sync()?;
        assert!(b.query::<bool>("SELECT private AND pinned AND label='Old' FROM clips"));
        assert!(!relay.row(&id).unwrap().keep);
        assert_eq!(
            b.query::<i64>("SELECT count(*) FROM pending"),
            i64::from(repeat)
        );
        assert_eq!(
            b.query::<i64>("SELECT coalesce(sum(edits),0) FROM pending"),
            before
        );
        // The publishing peer recovers its own protection, then changes it.
        a.sync()?;
        a.native("edit", json!({"id":id,"pinned":false,"label":"New"}))?;
        a.sync()?;
        b.sync()?;
        assert!(b.query::<bool>("SELECT private AND NOT pinned AND label='New' FROM clips"));
        b.native("declassify", json!({"id":id}))?;
        b.sync()?;
        a.sync()?;
        for node in [&a, &b] {
            assert!(
                node.query::<bool>("SELECT declassified AND NOT pinned AND label='New' FROM clips")
            );
        }
    }
    Ok(())
}

#[test]
fn restore_uses_the_same_repair_when_a_peer_clears_a_private_copy() -> Result<()> {
    for (was_private, lost_protection) in [(false, true), (true, false), (true, true)] {
        let (relay, a, b, id) = private_import()?;
        let c = Node::joined(&relay, &a, "Tablet");
        let backup = relay.row(&id).unwrap();
        if lost_protection {
            a.native("edit", json!({"id":id,"pinned":true,"label":"Keep"}))?;
            a.sync()?;
            b.sync()?;
        }
        // Only one holder of the newer state participates in recovery.
        // Compare the original publisher with the detector-flagged peer.
        let survivor = if was_private { b } else { a };
        assert_eq!(
            survivor.query::<bool>("SELECT private FROM clips"),
            was_private
        );
        assert_eq!(survivor.query::<i64>("SELECT count(*) FROM pending"), 0);
        restore_relay(&relay, &id, backup);
        c.sync()?;
        c.native("declassify", json!({"id":id}))?;
        c.sync()?;
        assert!(!relay.row(&id).unwrap().keep);
        let pushes = relay.routes("/v2/push");

        // Inspect intent after the epoch change and pull, before upload.
        assert_eq!(survivor.sync_once()?["more"], true);
        assert_eq!(survivor.sync_once()?["more"], true);
        assert!(
            survivor.query::<bool>("SELECT syncable AND NOT private AND declassified FROM clips")
        );
        let edits = survivor.query::<Option<i64>>("SELECT (SELECT edits FROM pending)");
        assert_eq!(
            edits,
            lost_protection.then_some(store::EDIT_PIN | store::EDIT_LABEL)
        );
        survivor.sync()?;
        c.sync()?;
        survivor.sync()?;
        assert_eq!(
            relay.routes("/v2/push") - pushes,
            usize::from(lost_protection)
        );
        assert_eq!(relay.row(&id).unwrap().keep, lost_protection);
        for node in [&survivor, &c] {
            assert_eq!(
                node.query::<bool>("SELECT pinned FROM clips"),
                lost_protection
            );
            assert_eq!(
                node.query::<String>("SELECT label FROM clips"),
                if lost_protection { "Keep" } else { "" }
            );
        }
    }
    Ok(())
}

#[test]
fn restore_republishes_clearance_from_either_device_without_other_edits() -> Result<()> {
    for cleared_here in [true, false] {
        let (relay, a, b, id) = private_import()?;
        let old = relay.row(&id).unwrap();
        b.native("declassify", json!({"id":id}))?;
        b.sync()?;
        a.sync()?;
        restore_relay(&relay, &id, old);
        let restoring = if cleared_here { &b } else { &a };
        let before = relay.head();
        restoring.sync()?;
        assert!(relay.row(&id).unwrap().metadata.is_some());
        let c = Node::joined(&relay, restoring, "Phone");
        let repaired = relay.head();
        assert!(repaired > before);
        for node in [&a, &b, &c] {
            node.sync()?;
            assert!(node.query::<bool>(
                "SELECT NOT private AND declassified AND NOT pinned AND label='' FROM clips"
            ));
            assert_eq!(
                node.native("list", json!({}))?["items"][0]["grantable"],
                Rc::ptr_eq(node, &b)
            );
        }
        assert_eq!(relay.head(), repaired);
    }
    Ok(())
}

#[test]
fn restore_republishes_later_capture_and_grace_without_pin_changes() -> Result<()> {
    let (relay, a, _, id) = private_import()?;
    let old = relay.row(&id).unwrap();
    let repeated = now();
    a.execute_sql("UPDATE clips SET created=?", [repeated]);
    a.store(|s| store::queue_put(&s.db, &id, store::EDIT_DATE))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
    a.sync()?;
    let target = relay.row(&id).unwrap();
    assert!(target.grace > 0);
    restore_relay(&relay, &id, old);
    a.sync()?;
    let repaired = relay.row(&id).unwrap();
    assert_eq!(
        (repaired.anchor, repaired.grace),
        (target.anchor, target.grace)
    );
    Ok(())
}

#[test]
fn restore_during_a_pending_clearance_keeps_later_protection() -> Result<()> {
    let (relay, a, b, id) = private_import()?;
    let old = relay.row(&id).unwrap();
    a.native("edit", json!({"id":id,"pinned":true,"label":"Important"}))?;
    a.sync()?;
    b.sync()?;
    b.native("declassify", json!({"id":id}))?;
    restore_relay(&relay, &id, old);
    b.sync()?;
    assert!(relay.row(&id).unwrap().keep);
    let c = Node::joined(&relay, &b, "Phone");
    assert!(c.query::<bool>("SELECT pinned AND label='Important' AND declassified FROM clips"));
    Ok(())
}

#[test]
fn a_restored_relay_never_drops_a_pin() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("pinned after the backup"));
    a.sync()?;
    b.sync()?;
    let old = relay.row(&id).unwrap();
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    b.sync()?;
    restore_relay(&relay, &id, old);
    a.sync()?;
    b.sync()?;
    let c = Node::joined(&relay, &a, "Phone");
    for node in [&a, &b, &c] {
        assert!(node.query::<bool>("SELECT pinned FROM clips"));
    }
    assert!(relay.row(&id).unwrap().keep);
    Ok(())
}

#[test]
fn a_relay_reset_under_the_same_epoch_is_a_restore() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(text("recent row"));
    a.sync()?;
    // The second sync reads the upload back.
    a.sync()?;
    assert!(a.store.borrow().cursor()? > 0);
    {
        let mut state = relay.state.borrow_mut();
        state.history.clear();
        state.operations.clear();
    }
    a.sync()?;
    assert!(a.has(&id));
    assert!(relay.row(&id).is_some_and(|row| !row.deleted));
    let c = Node::joined(&relay, &a, "Phone");
    assert!(c.has(&id));
    Ok(())
}

#[test]
fn a_policy_change_applies_to_clips_its_device_never_saw() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = b.capture(text("captured on the laptop"));
    b.sync()?;
    a.native("retention", json!({"days":0}))?;
    a.sync()?;
    b.sync()?;
    assert_eq!(b.store.borrow().days()?, 0);
    relay.advance(46 * DAY);
    relay.sweep();
    a.sync()?;
    b.sync()?;
    let c = Node::joined(&relay, &a, "Phone");
    assert!(a.has(&id) && b.has(&id) && c.has(&id));
    assert_eq!(c.store.borrow().days()?, 0);
    // A shorter policy expires the same clips on the relay, again without
    // uploading any of them.
    b.native("retention", json!({"days":30}))?;
    let pushes = relay.routes("/v2/push");
    b.sync()?;
    assert_eq!(relay.routes("/v2/push"), pushes);
    relay.sweep();
    assert!(relay.row(&id).unwrap().expired);
    Ok(())
}

#[test]
fn only_an_authenticated_newer_policy_is_adopted() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    a.native("retention", json!({"days":7}))?;
    a.sync()?;
    let adopted = relay.state.borrow().policy.clone().unwrap();
    b.sync()?;
    assert_eq!(b.store.borrow().days()?, 7);
    // A relay cannot set a policy without the account key...
    let mut forged = adopted.clone();
    forged["days"] = json!(1);
    relay.state.borrow_mut().policy = Some(forged);
    b.sync()?;
    assert_eq!(b.store.borrow().days()?, 7);
    // Observe the authenticated repair before editing it. Without this
    // pull the two writes are concurrent and the nonce breaks their tie.
    a.sync()?;
    // ...nor hand back an older one a device of the account set.
    a.native("retention", json!({"days":90}))?;
    a.sync()?;
    b.sync()?;
    assert_eq!(b.store.borrow().days()?, 90);
    relay.state.borrow_mut().policy = Some(adopted);
    b.sync()?;
    assert_eq!(b.store.borrow().days()?, 90);
    assert_eq!(relay.state.borrow().days(), Some(90));
    Ok(())
}

#[test]
fn a_new_policy_never_overwrites_a_version_this_device_could_not_read() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(json!({"kind":"png","text":"","source":"app","data":b64(vec![1; 50_000])}));
    a.sync()?;
    b.sync()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    // A cached authenticated base needs no second R2 fetch. Damage the
    // encrypted metadata itself to make this version unreadable.
    relay
        .state
        .borrow_mut()
        .history
        .get_mut(&id)
        .unwrap()
        .metadata = Some(b64([1; 64]));
    assert_eq!(b.sync()?["quarantined"], 1);
    b.native("retention", json!({"days":2}))?;
    b.sync()?;
    a.sync()?;
    assert!(a.query::<bool>("SELECT pinned FROM clips"));
    assert!(relay.row(&id).unwrap().keep);
    Ok(())
}

#[test]
fn an_edit_waits_while_the_current_version_is_unread() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("clip"));
    a.sync()?;
    b.sync()?;
    let nonce = Uuid::new_v4().to_string();
    relay.insert_v1(&id, &nonce, 0, vec![4; 68]);
    assert_eq!(b.sync()?["quarantined"], 1);
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    b.sync()?;
    assert_eq!(b.sync()?["quarantined"], 1);
    assert_eq!(relay.row(&id).unwrap().nonce, nonce);
    assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 1);
    assert_eq!(a.sync()?["quarantined"], 1);
    // A deletion is still sent: it needs no version to build on.
    b.native("delete", json!({"id":id}))?;
    b.sync()?;
    a.sync()?;
    assert!(!a.has(&id) && !b.has(&id));
    Ok(())
}

#[test]
fn a_lost_push_response_reapplies_the_version_that_replaced_it() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("normal"));
    a.sync()?;
    b.sync()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    let item = a.store.borrow().next_upload(&a.root())?.unwrap();
    let session = Session::open(&*a, Config::parse(a.config.borrow().as_ref().unwrap())?)?;
    let pushed = session.client.push(
        &id,
        &item.nonce,
        item.body(None),
        item.retention,
        item.expected.as_deref(),
    )?;
    assert!(matches!(pushed, Push::Accepted));
    // The reply was lost: no `finish_upload`.
    b.sync()?;
    assert!(b.query::<bool>("SELECT pinned FROM clips"));
    b.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
    b.sync()?;
    a.sync()?;
    b.sync()?;
    for node in [&a, &b] {
        assert!(!node.query::<bool>("SELECT pinned FROM clips"));
    }
    assert_eq!(a.query::<i64>("SELECT count(*) FROM pending"), 0);
    assert_eq!(a.query::<i64>("SELECT count(*) FROM unapplied"), 0);
    assert_eq!(
        a.query::<String>("SELECT nonce FROM versions"),
        relay.row(&id).unwrap().nonce
    );
    Ok(())
}

#[test]
fn a_forged_deletion_proof_changes_nothing_and_a_genuine_one_still_wins() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("normal"));
    a.sync()?;
    b.sync()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    let session = Session::open(&*b, Config::parse(b.config.borrow().as_ref().unwrap())?)?;
    let forged = session.client.push(
        &id,
        &Uuid::new_v4().to_string(),
        transport::Body::Delete(&b64([2; 32])),
        (false, 0, 0),
        None,
    )?;
    assert!(matches!(forged, Push::Accepted));
    assert_eq!(a.sync()?["quarantined"], 1);
    assert!(a.has(&id));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM pending"), 1);
    // A genuine deletion replaces the forged one on the relay.
    b.sync()?;
    b.native("delete", json!({"id":id}))?;
    b.sync()?;
    a.sync()?;
    assert!(!a.has(&id) && !b.has(&id));
    assert!(a.store.borrow().deleted_manually(&id)?);
    Ok(())
}

#[test]
fn a_wrong_account_key_cannot_join_even_when_the_first_record_is_an_attachment() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(json!({"kind":"png","text":"","source":"app","data":b64(vec![1; 50_000])}));
    a.sync()?;
    assert!(relay.row(&id).unwrap().object.is_some());
    let b = Node::new(&relay, "Laptop");
    let mut config = Config::parse(a.config.borrow().as_ref().unwrap())?;
    config.root = b64([123; 32]);
    let wrong = serde_json::to_string(&config)?;
    assert_eq!(code_of(b.join(&wrong).unwrap_err()), "invalid_pairing");
    assert_eq!(
        b.query::<i64>("SELECT count(*) FROM settings WHERE k='account'"),
        0
    );
    Ok(())
}

#[test]
fn an_account_without_a_key_check_gets_one_only_from_a_trusted_device() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let check = relay.state.borrow().keycheck.clone();
    assert_eq!(check, Some(key_check(&a.root())));
    // An account from before the check: only a device bound to it vouches.
    relay.state.borrow_mut().keycheck = None;
    let config = a.config.borrow().clone().unwrap();
    let b = Node::new(&relay, "Laptop");
    assert_eq!(code_of(b.join(&config).unwrap_err()), "account_unverified");
    a.sync()?;
    assert_eq!(relay.state.borrow().keycheck, check);
    b.join(&config)?;
    b.sync()?;
    Ok(())
}

#[test]
fn a_failed_first_contact_keeps_the_earlier_binding() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let legacy = legacy_account_id(&a.root(), ORIGIN);
    a.execute_sql("UPDATE settings SET v=? WHERE k='account'", [&legacy]);
    relay
        .state
        .borrow_mut()
        .devices
        .get_mut(&a.device_id())
        .unwrap()
        .revoked = true;
    assert!(a.sync().is_err());
    assert_eq!(
        a.query::<String>("SELECT v FROM settings WHERE k='account'"),
        legacy
    );
    Ok(())
}

#[test]
fn explicit_edits_override_only_the_changed_field_of_a_legacy_put() -> Result<()> {
    for unpin in [true, false] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        let b = Node::joined(&relay, &a, "Laptop");
        let id = a.capture(text("legacy edit"));
        a.sync()?;
        b.sync()?;
        // The v1 device added both protections offline. Only one is
        // explicitly removed after upgrading. The peer set just that one.
        b.native("edit", json!({"id":id,"pinned":true,"label":"Board"}))?;
        b.execute_sql("UPDATE pending SET edits=NULL", []);
        b.native(
            "edit",
            json!({"id":id,"pinned":!unpin,"label":if unpin {"Board"} else {""}}),
        )?;
        a.native(
            "edit",
            json!({"id":id,"pinned":unpin,"label":if unpin {""} else {"Peer"}}),
        )?;
        a.sync()?;
        b.sync()?;
        a.sync()?;
        for node in [&a, &b] {
            assert_eq!(node.query::<bool>("SELECT pinned FROM clips"), !unpin);
            assert_eq!(
                node.query::<String>("SELECT label FROM clips"),
                if unpin { "Board" } else { "" }
            );
        }
    }
    Ok(())
}

#[test]
fn explicit_edits_survive_a_parked_legacy_put_and_local_expiry() -> Result<()> {
    for unpin in [true, false] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        let b = Node::joined(&relay, &a, "Laptop");
        let id = a.capture(text("parked legacy edit"));
        a.sync()?;
        b.sync()?;
        b.native(
            "edit",
            json!({"id":id,"pinned":unpin,"label":if unpin {""} else {"Board"}}),
        )?;
        b.execute_sql("UPDATE pending SET edits=NULL", []);
        b.call("forgetAccount", json!({}))?;
        b.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
        b.execute_sql("UPDATE clips SET created=0,grace=0", []);
        b.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
        assert!(!b.has(&id));
        a.native("edit", json!({"id":id,"pinned":true,"label":"Peer"}))?;
        a.sync()?;
        b.join(s(&a.call("pair", json!({}))?, "code"))?;
        b.sync()?;
        a.sync()?;
        for node in [&a, &b] {
            assert_eq!(node.query::<bool>("SELECT pinned FROM clips"), !unpin);
            assert_eq!(
                node.query::<String>("SELECT label FROM clips"),
                if unpin { "Peer" } else { "" }
            );
        }
    }
    Ok(())
}

#[test]
fn an_upload_queued_before_intents_never_drops_an_incoming_pin() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(json!({"kind":"text","text":"old","created":now()-DAY,"source":"app"}));
    a.sync()?;
    b.sync()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":"Board"}))?;
    a.sync()?;
    // A repeated copy queued by the earlier version, without its intent.
    b.native("capture", text("old"))?;
    b.execute_sql("UPDATE pending SET edits=NULL", []);
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(node.query::<bool>("SELECT pinned FROM clips"));
        assert_eq!(node.query::<String>("SELECT label FROM clips"), "Board");
    }
    assert!(relay.row(&id).unwrap().keep);
    Ok(())
}

#[test]
fn a_repeated_copy_merges_only_its_date_into_a_peers_pin() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(json!({"kind":"text","text":"old","created":now()-DAY,"source":"app"}));
    a.sync()?;
    b.sync()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    b.native("capture", text("old"))?;
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(node.query::<bool>("SELECT pinned FROM clips"));
        assert!(node.query::<i64>("SELECT created FROM clips") > now() - 60);
    }
    Ok(())
}

#[test]
fn a_reissued_repeat_never_unpins_a_peers_reissued_pin() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    a.native("retention", json!({"days":30}))?;
    let id = a.capture(json!({"kind":"text","text":"old","created":now()-40*DAY,"source":"app"}));
    a.sync()?;
    b.sync()?;
    relay.advance(16 * DAY);
    relay.sweep();
    assert!(relay.row(&id).unwrap().expired);
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    b.native("capture", text("old"))?;
    b.sync()?;
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    for node in [&a, &b] {
        assert!(node.query::<bool>("SELECT pinned FROM clips"));
        assert_eq!(node.query::<String>("SELECT id FROM clips"), replacement);
    }
    assert!(relay.row(&replacement).unwrap().keep);
    Ok(())
}

fn expired_capture() -> Result<SyncedCapture> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    a.native("retention", json!({"days":30}))?;
    let id = a.capture(json!({"kind":"text","text":"old","created":now()-40*DAY,"source":"app"}));
    a.sync()?;
    b.sync()?;
    relay.advance(16 * DAY);
    relay.sweep();
    assert!(relay.row(&id).unwrap().expired);
    Ok((relay, a, b, id))
}

#[test]
fn deleting_a_capture_while_a_peer_republishes_it_deletes_the_replacement() -> Result<()> {
    let (relay, a, b, id) = expired_capture()?;
    b.native("delete", json!({"id":id}))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    b.sync()?;
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    assert!(relay.row(&id).unwrap().proof.is_some());
    assert!(
        relay
            .row(&replacement)
            .is_some_and(|row| row.deleted && !row.expired)
    );
    for node in [&a, &b] {
        assert!(!node.has(&id) && !node.has(&replacement));
    }
    Ok(())
}

#[test]
fn deleting_a_replacement_purges_the_archived_original() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    {
        let mut store = a.store.borrow_mut();
        let blobs = store.blobs.clone();
        store.paths(&json!({"blobs":blobs,"archive":a.dir.path().join("archive")}))?;
    }
    let id = b.capture(json!({"kind":"text","text":"old","created":now()-31*DAY,"source":"app"}));
    b.sync()?;
    a.sync()?;
    a.store
        .borrow_mut()
        .maintain(&json!({"syncEnabled":true}))?;
    a.sync()?;
    assert!(relay.row(&id).unwrap().preserved);
    relay.sweep();
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    b.sync()?;
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    assert!(a.has(&replacement));
    b.native("delete", json!({"id":replacement}))?;
    b.sync()?;
    a.sync()?;
    assert!(!a.has(&replacement));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM archives"), 0);
    assert_eq!(
        a.store
            .borrow_mut()
            .archive_search(&json!({}), archive::Reader::Owner)?["items"],
        json!([])
    );
    Ok(())
}

#[test]
fn gap_a_peers_deletion_of_the_replacement_outlasts_a_reissue_of_the_original() -> Result<()> {
    let (relay, a, b, id) = expired_capture()?;
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    a.native("delete", json!({"id":replacement}))?;
    captured(&a, &[0; 20]);
    a.sync()?;
    // The laptop reissues its pinned copy under the same replacement, which
    // the relay already holds deleted.
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(!node.has(&id) && !node.has(&replacement));
    }
    assert!(relay.row(&replacement).unwrap().deleted);
    Ok(())
}

#[test]
fn a_reissue_never_cancels_a_deletion_of_its_replacement() -> Result<()> {
    let (relay, a, b, id) = expired_capture()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    relay.prune();
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    let replacement = replacement_id(&a.root(), &id);
    b.sync_once()?;
    b.sync_once()?;
    assert!(b.has(&replacement) && b.has(&id));
    b.native("delete", json!({"id":replacement}))?;
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        assert!(!node.has(&id) && !node.has(&replacement));
    }
    assert!(relay.row(&replacement).unwrap().deleted);
    Ok(())
}

#[test]
fn concurrent_pin_and_label_merge_after_a_conflict() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("shared"));
    a.sync()?;
    b.sync()?;
    b.native("edit", json!({"id":id,"pinned":false,"label":"Board"}))?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    let peer = a.clone();
    *relay.before_push.borrow_mut() = Some(Box::new(move || {
        peer.sync().unwrap();
    }));
    let first = b.sync_once()?;
    assert_eq!(first["more"], true);
    assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 1);
    b.sync()?;
    a.sync()?;
    for node in [&a, &b] {
        let item = node.store.borrow().full(&id)?;
        assert_eq!(
            (item["pinned"].clone(), s(&item, "label")),
            (json!(true), "Board")
        );
    }
    Ok(())
}

#[test]
fn a_wrong_base_version_heals_by_rescanning() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(text("drifted"));
    a.sync()?;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.execute_sql(
        "UPDATE versions SET nonce=? WHERE id=?",
        params![Uuid::new_v4().to_string(), id],
    );
    let result = a.sync()?;
    assert!(codes(&result).is_empty());
    assert_eq!(a.query::<i64>("SELECT count(*) FROM pending"), 0);
    assert_eq!(relay.row(&id).unwrap().expires, 0);
    Ok(())
}

#[test]
fn pairing_tickets_are_single_use_expire_and_check_the_account_key() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let code = a.call("pair", json!({}))?;
    let pairing: Value = serde_json::from_str(s(&code, "code"))?;
    assert_eq!(
        pairing.as_object().unwrap().keys().collect::<Vec<_>>(),
        ["root", "ticket", "url"]
    );
    // The relay holds only the ticket's digest until it is redeemed.
    assert!(
        relay
            .state
            .borrow()
            .tickets
            .contains_key(&secret_digest(s(&pairing, "ticket")))
    );
    let b = Node::new(&relay, "Laptop");
    let joined = b.join(s(&code, "code"))?;
    assert_eq!(b.join(s(&code, "code"))?["deviceId"], joined["deviceId"]);
    b.sync()?;
    let c = Node::new(&relay, "Phone");
    assert_eq!(
        code_of(c.join(s(&code, "code")).unwrap_err()),
        "invalid_pairing"
    );
    let late = a.call("pair", json!({}))?;
    relay.advance(601);
    assert_eq!(
        code_of(c.join(s(&late, "code")).unwrap_err()),
        "invalid_pairing"
    );
    let fresh = a.call("pair", json!({}))?;
    let mut forged: Value = serde_json::from_str(s(&fresh, "code"))?;
    forged["root"] = json!(b64([3; 32]));
    assert_eq!(
        code_of(c.join(&forged.to_string()).unwrap_err()),
        "invalid_pairing"
    );
    c.join(s(&fresh, "code"))?;
    let devices = a.call("devices", json!({}))?;
    let mut listed = devices["items"]
        .as_array()
        .unwrap()
        .iter()
        .map(|d| {
            (
                s(d, "label").to_owned(),
                d["current"] == true,
                d["lastSeen"].is_i64(),
            )
        })
        .collect::<Vec<_>>();
    listed.sort();
    assert_eq!(
        listed,
        [
            ("Desk".to_owned(), true, true),
            ("Laptop".to_owned(), false, true),
            ("Phone".to_owned(), false, true),
        ]
    );
    // Revoke by an upper-case ID, then revoke this device itself.
    a.call("revoke", json!({"deviceId":c.device_id().to_uppercase()}))?;
    assert_eq!(code_of(c.sync_once().unwrap_err()), "unauthorized");
    b.call("revoke", json!({"deviceId":b.device_id()}))?;
    assert_eq!(
        b.query::<i64>("SELECT count(*) FROM settings WHERE k='account'"),
        0
    );
    assert_eq!(code_of(b.sync_once().unwrap_err()), "unauthorized");
    assert_eq!(
        code_of(
            a.call("revoke", json!({"deviceId":Uuid::new_v4().to_string()}))
                .unwrap_err()
        ),
        "not_found"
    );
    Ok(())
}

#[test]
fn forgetting_the_account_keeps_history_and_unsent_changes() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let synced = a.capture(text("synced"));
    a.sync()?;
    let unsent = a.capture(text("unsent"));
    assert_eq!(
        code_of(a.call("bootstrap", json!({"url":ORIGIN})).unwrap_err()),
        "account_mismatch"
    );
    let busy = SYNC.lock().unwrap();
    assert_eq!(
        code_of(run("forgetAccount", &json!({})).unwrap_err()),
        "busy"
    );
    drop(busy);
    a.call("forgetAccount", json!({}))?;
    assert!(a.has(&synced) && a.has(&unsent));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM versions"), 0);
    assert_eq!(
        a.query::<String>("SELECT v FROM settings WHERE k='cursor'"),
        "0"
    );
    assert_eq!(
        a.query::<String>(&format!("SELECT op FROM parked WHERE id='{unsent}'")),
        "put"
    );
    // Joining the same account again uploads what was waiting.
    a.sync()?;
    assert!(relay.row(&unsent).is_some());
    assert_eq!(a.query::<i64>("SELECT count(*) FROM detached"), 0);
    assert!(a.call("bootstrap", json!({"url":ORIGIN})).is_err());
    a.call("forgetAccount", json!({}))?;
    a.call("bootstrap", json!({"url":ORIGIN}))?;
    Ok(())
}

#[test]
fn another_account_never_receives_a_forgotten_accounts_history() -> Result<()> {
    let first = Relay::new();
    let a = Node::first(&first, "Desk");
    let b = Node::joined(&first, &a, "Laptop");
    let synced = a.capture(text("first account"));
    a.sync()?;
    b.sync()?;
    let withdrawn = b.capture(text("withdrawn from the first account"));
    b.sync()?;
    b.make_private(&withdrawn);
    b.sync()?;
    assert!(first.row(&withdrawn).unwrap().deleted);
    let unsent = b.capture(text("queued for the first account"));
    b.call("forgetAccount", json!({}))?;
    let fresh = b.capture(text("captured while unpaired"));
    let second = Relay::new();
    let c = Node::first(&second, "Phone");
    let mut b = Rc::try_unwrap(b).ok().unwrap();
    b.relay = second.clone();
    b.join(s(&c.call("pair", json!({}))?, "code"))?;
    b.sync()?;
    // Edits and deletions of the old history stay local too.
    b.native("edit", json!({"id":synced,"pinned":true,"label":""}))?;
    b.native("delete", json!({"id":unsent}))?;
    b.native("declassify", json!({"id":withdrawn}))?;
    b.native("retention", json!({"days":10}))?;
    b.sync()?;
    c.sync()?;
    assert!(c.has(&fresh));
    assert!(!c.has(&synced) && second.row(&synced).is_none());
    assert!(second.row(&unsent).is_none());
    assert_eq!(c.query::<i64>("SELECT count(*) FROM clips"), 1);
    assert!(b.has(&withdrawn));
    assert!(b.has(&synced));
    // Back on the first account, everything waiting goes there.
    b.call("forgetAccount", json!({}))?;
    b.relay = first.clone();
    b.join(a.config.borrow().as_deref().unwrap())?;
    b.sync()?;
    a.sync()?;
    assert!(a.query::<bool>(&format!("SELECT pinned FROM clips WHERE id='{synced}'")));
    assert!(!a.has(&unsent));
    assert!(!a.has(&fresh));
    assert!(!b.has(&withdrawn));
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM clips WHERE text='withdrawn from the first account'"),
        1
    );
    Ok(())
}

#[test]
fn earlier_credentials_and_account_binding_still_work() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    a.capture(text("readable"));
    a.sync()?;
    let root = a.root();
    a.execute_sql(
        "UPDATE settings SET v=? WHERE k='account'",
        [legacy_account_id(&root, ORIGIN)],
    );
    a.sync()?;
    assert_eq!(
        a.query::<String>("SELECT v FROM settings WHERE k='account'"),
        account_id(&root)
    );
    // A full configuration, as issued by the earlier pairing flow.
    let old = |root: &str| {
        let config = Config {
            url: ORIGIN.into(),
            root: root.into(),
            token: b64([11; 32]),
            device: Uuid::new_v4().to_string(),
        };
        relay.enroll(&config.device, &secret_digest(&config.token));
        serde_json::to_string(&config).unwrap()
    };
    let d = Node::new(&relay, "Old");
    assert_eq!(
        code_of(d.join(&old(&b64([12; 32]))).unwrap_err()),
        "invalid_pairing"
    );
    d.join(&old(&b64(root)))?;
    d.sync()?;
    assert_eq!(d.query::<i64>("SELECT count(*) FROM clips"), 1);
    Ok(())
}

#[test]
fn throttling_waits_between_one_second_and_an_hour() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    for (delay, expected) in [
        (0, 1),
        (1, 1),
        (7, 7),
        (3600, 3600),
        (3601, 3600),
        (u64::MAX, 3600),
    ] {
        relay.state.borrow_mut().throttle = Some(delay);
        assert_eq!(a.sync_once()?["retryAfter"], expected);
    }
    Ok(())
}

#[test]
fn throttling_and_clock_skew_are_reported_without_failing() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    relay.state.borrow_mut().throttle = Some(7);
    let throttled = a.sync_once()?;
    assert_eq!(
        (throttled["more"].clone(), throttled["retryAfter"].clone()),
        (json!(true), json!(7))
    );
    relay.advance(2 * 3600);
    let skewed = a.sync()?;
    assert!(codes(&skewed).contains(&"clock_skew".to_owned()));
    assert_eq!(skewed["serverTime"], relay.state.borrow().time);
    Ok(())
}

#[test]
fn archive_receipts_and_a_manual_delete_after_relay_expiry() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let archive = a.dir.path().join("archive");
    {
        let mut store = a.store.borrow_mut();
        let blobs = store.blobs.clone();
        store.paths(&json!({"blobs":blobs,"archive":archive}))?;
    }
    let b = Node::joined(&relay, &a, "Laptop");
    let id = b.capture(text("archived then deleted"));
    b.sync()?;
    a.sync()?;
    // Mirrored early, so the receipt reaches the relay long before expiry.
    a.store
        .borrow_mut()
        .maintain(&json!({"syncEnabled":true}))?;
    let receipts = relay.routes("/v2/receipt");
    a.sync()?;
    assert_eq!(relay.routes("/v2/receipt"), receipts + 1);
    assert!(relay.row(&id).unwrap().preserved);
    a.execute_sql(
        "UPDATE clips SET created=? WHERE id=?",
        params![now() - 31 * DAY, id],
    );
    relay.advance(32 * DAY);
    relay.sweep();
    relay.state.borrow_mut().time = now();
    a.sync()?;
    a.store
        .borrow_mut()
        .maintain(&json!({"syncEnabled":true}))?;
    assert!(!a.has(&id));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM archives"), 1);
    // The laptop deletes it before it learns of the expiry.
    b.native("delete", json!({"id":id}))?;
    b.sync()?;
    assert!(
        relay
            .row(&id)
            .is_some_and(|row| row.deleted && !row.expired)
    );
    a.sync()?;
    assert_eq!(a.query::<i64>("SELECT count(*) FROM archives"), 0);
    assert_eq!(std::fs::read_dir(&archive)?.count(), 0);
    Ok(())
}

#[test]
fn receipts_verify_the_archive_and_repair_it_from_history() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let archive = a.dir.path().join("archive");
    {
        let mut store = a.store.borrow_mut();
        let blobs = store.blobs.clone();
        store.paths(&json!({"blobs":blobs,"archive":archive}))?;
    }
    let damaged = a.capture(text("damaged"));
    let lost = a.capture(text("lost"));
    a.sync()?;
    a.store
        .borrow_mut()
        .maintain(&json!({"syncEnabled":true}))?;
    let corrupt = |id: &str| {
        let file = archive.join(format!("{id}.clip"));
        let mut bytes = std::fs::read(&file).unwrap();
        *bytes.last_mut().unwrap() ^= 1;
        std::fs::write(&file, bytes).unwrap();
    };
    a.execute_sql("UPDATE clips SET created=0 WHERE id=?", [&lost]);
    a.store
        .borrow_mut()
        .maintain(&json!({"syncEnabled":false}))?;
    assert!(!a.has(&lost));
    corrupt(&damaged);
    corrupt(&lost);
    let result = a.sync()?;
    let problems = codes(&result);
    assert!(relay.row(&damaged).unwrap().preserved);
    assert!(!relay.row(&lost).unwrap().preserved);
    assert!(problems.contains(&"archive_corrupt".to_owned()));
    assert_eq!(
        a.query::<i64>(&format!("SELECT received FROM versions WHERE id='{lost}'")),
        -1
    );
    let restored = a
        .store
        .borrow_mut()
        .archive_restore(&damaged, archive::Reader::Owner);
    assert!(restored.is_ok());
    Ok(())
}

#[test]
fn version_three_upgrades_a_populated_version_one_database() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join("db");
    let mut db = rusqlite::Connection::open(&path)?;
    store::apply_key(&db, &[9; 32])?;
    db.execute_batch(include_str!("../schema.sql"))?;
    db.execute_batch(
        "INSERT INTO settings VALUES('account','legacy');
         UPDATE settings SET v='42' WHERE k='cursor';
         INSERT INTO versions(id,nonce,received) VALUES('a','n1',1),('b','n2',0);
         INSERT INTO pending VALUES('c','put','n3');",
    )?;
    migrate::apply(&mut db, &path, &[9; 32])?;
    let versions = db
        .prepare("SELECT id,nonce,received FROM versions ORDER BY id")?
        .query_map([], |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, i64>(2)?,
            ))
        })?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    assert_eq!(
        versions,
        [("a".into(), "n1".into(), 1), ("b".into(), "n2".into(), 0)]
    );
    // An upload queued by protocol v1 has no recorded intent.
    assert_eq!(
        db.query_row("SELECT edits FROM pending WHERE id='c'", [], |r| {
            r.get::<_, Option<i64>>(0)
        })?,
        None
    );
    store::queue_delete(&db, "d")?;
    assert_eq!(
        db.query_row("SELECT count(*) FROM pending", [], |r| r.get::<_, i64>(0))?,
        2
    );
    db.execute(
        "INSERT INTO unapplied(id,nonce,cursor,reason,version,at) VALUES('x','n',1,'invalid','0.1.0',0)",
        [],
    )?;
    db.execute("INSERT INTO tombstones VALUES('y',1,0)", [])?;
    let cursor: String =
        db.query_row("SELECT v FROM settings WHERE k='cursor'", [], |r| r.get(0))?;
    assert_eq!(cursor, "42");
    Ok(())
}

fn photo(name: &str) -> Value {
    json!({"kind":"png","text":name,"source":"app","data":b64(name.as_bytes())})
}

#[test]
fn retry_missing_local_attachment_does_not_block_later_uploads() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(photo("first"));
    let later = a.capture(photo("second"));
    let source = a.store.borrow().blobs.join(&id);
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&source, &away)?;
    let note = a.capture(text("independent"));
    let report = a.sync()?;
    assert!(relay.row(&note).is_some() && relay.row(&later).is_some());
    assert!(relay.row(&id).is_none());
    assert!(codes(&report).contains(&"attachment_unreadable".into()));
    std::fs::rename(&away, &source)?;
    assert!(codes(&a.sync()?).contains(&"attachment_unreadable".into()));
    a.execute_sql("UPDATE pending SET retry_at=0", []);
    assert!(codes(&a.sync()?).is_empty());
    assert!(relay.row(&id).is_some());
    Ok(())
}

#[test]
fn retry_storage_failures_do_not_monopolize_the_window() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let ids = (0..=RETRIES)
        .map(|i| a.capture(photo(&format!("frame {i}"))))
        .collect::<Vec<_>>();
    a.sync()?;
    let blobs = b.store.borrow().blobs.clone();
    let away = b.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    let spool = b.store(|db| store::spool(&db.db))?;
    std::fs::write(&spool, b"occupied")?;
    b.sync()?;
    assert_eq!(
        b.query::<i64>("SELECT count(*) FROM unapplied") as usize,
        ids.len()
    );
    std::fs::rename(&away, &blobs)?;
    for id in &ids[..RETRIES] {
        std::fs::create_dir(blobs.join(id))?;
    }
    b.sync()?;
    assert!(b.has(&ids[RETRIES]));
    assert_eq!(
        b.query::<i64>("SELECT count(*) FROM unapplied") as usize,
        RETRIES
    );
    let attempts = relay.routes("/v2/record");
    b.sync()?;
    assert_eq!(relay.routes("/v2/record"), attempts);
    Ok(())
}

#[test]
fn retry_large_text_needs_no_local_attachment_storage() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text(&"The text is a long article. ".repeat(1700)));
    a.sync()?;
    assert!(relay.row(&id).unwrap().object.is_some());
    std::fs::rename(&b.store.borrow().blobs, b.dir.path().join("unplugged"))?;
    b.sync()?;
    assert!(b.has(&id));
    Ok(())
}

#[test]
fn retry_blob_failure_advances_the_page_but_auth_and_service_failures_stop_sync() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(photo(&"frame ".repeat(7500)));
    a.sync()?;
    let after = a.capture(text("next page"));
    a.sync()?;
    // More than one page waits: the newer text arrives first, then the
    // blob on a page of its own.
    assert_eq!(b.sync_once()?["loading"], json!({}));
    b.sync_once()?;
    assert!(b.has(&after));
    let gap = b.store.borrow().gap()?;
    for (status, code) in [(401, "unauthorized"), (503, "offline")] {
        relay.state.borrow_mut().blob_status = Some(status);
        assert_eq!(code_of(b.sync_once().unwrap_err()), code);
        assert_eq!(b.store.borrow().gap()?, gap);
    }
    relay.state.borrow_mut().blob_status = Some(429);
    assert_eq!(b.sync_once()?["retryAfter"], 30);
    assert_eq!(b.store.borrow().gap()?, gap);
    assert_eq!(b.store.borrow().cursor()?, 0);
    relay.state.borrow_mut().blob_status = Some(0);
    let reply = b.sync()?;
    assert!(b.has(&after) && !b.has(&id));
    assert!(codes(&reply).contains(&"transfer_failed".into()));
    assert_eq!(b.store.borrow().cursor()?, relay.head());
    b.execute_sql("UPDATE unapplied SET retry_at=0", []);
    let key = relay.row(&id).unwrap().object.unwrap();
    let size = relay.state.borrow().uploads[&key].1;
    relay.state.borrow_mut().uploads.get_mut(&key).unwrap().1 = usize::MAX;
    assert!(codes(&b.sync()?).contains(&"transfer_failed".into()));
    relay.state.borrow_mut().uploads.get_mut(&key).unwrap().1 = size;
    b.execute_sql("UPDATE unapplied SET retry_at=0", []);
    assert!(codes(&b.sync()?).is_empty());
    assert!(b.has(&id));
    Ok(())
}

#[test]
fn retry_one_failed_receipt_does_not_hold_up_the_others() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let archive = a.dir.path().join("archive");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":archive})))?;
    a.capture(photo("left"));
    a.capture(photo("right"));
    a.sync()?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    let due = a.store.borrow().receipts_due()?;
    let id = &due[0].0;
    a.execute_sql("UPDATE archives SET receipt_after=1 WHERE id=?", [id]);
    assert_eq!(a.store.borrow().receipts_due()?[0].0, due[1].0);
    std::fs::rename(
        archive.join(format!("{id}.clip")),
        a.dir.path().join("lost"),
    )?;
    std::fs::rename(
        a.store.borrow().blobs.join(id),
        a.dir.path().join("missing"),
    )?;
    let result = a.sync()?;
    assert!(!codes(&result).is_empty());
    assert!(relay.row(&due[1].0).unwrap().preserved);
    assert!(!relay.row(id).unwrap().preserved);
    let start = now();
    a.execute_sql("UPDATE archives SET receipt_after=0", []);
    a.sync()?;
    assert!(a.query::<i64>("SELECT max(receipt_after) FROM archives") >= start + 120);
    Ok(())
}

#[test]
fn health_overdue_survives_throttled_and_incomplete_polls_until_confirmed_clear() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("late"));
    a.sync()?;
    relay.advance(35 * DAY);
    let late = a.sync()?;
    assert!(codes(&late).contains(&"archive_overdue".into()));
    relay.state.borrow_mut().throttle = Some(7);
    let throttled = a.sync_once()?;
    assert_eq!(throttled["overdueSince"], late["overdueSince"]);
    assert!(codes(&throttled).contains(&"archive_overdue".into()));
    relay
        .state
        .borrow_mut()
        .history
        .get_mut(&id)
        .unwrap()
        .preserved = true;
    b.capture(text("another page"));
    b.sync()?;
    let partial = a.sync_once()?;
    assert_eq!(partial["more"], true);
    assert_eq!(partial["overdueSince"], late["overdueSince"]);
    let complete = a.sync()?;
    assert!(!codes(&complete).contains(&"archive_overdue".into()));
    assert!(complete.get("overdueSince").is_none());
    Ok(())
}

#[test]
fn health_damage_survives_relay_expiry() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let archive = a.dir.path().join("archive");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":archive})))?;
    let id = a.capture(json!({"kind":"text","text":"late","created":now()-48*DAY,"source":"app"}));
    a.sync()?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!a.has(&id));
    std::fs::rename(
        archive.join(format!("{id}.clip")),
        a.dir.path().join("missing"),
    )?;
    assert!(codes(&a.sync()?).contains(&"archive_corrupt".into()));
    relay.advance(16 * DAY);
    relay.sweep();
    assert!(codes(&a.sync()?).contains(&"archive_corrupt".into()));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM versions"), 0);
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM archives WHERE damaged"),
        1
    );
    Ok(())
}

#[test]
fn health_skew_pauses_both_maintenance_and_incoming_expiry_until_corrected() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(json!({"kind":"text","text":"old","created":now()-52*DAY,"source":"app"}));
    let local=a.capture(json!({"kind":"text","text":"personal","private":true,"created":now()-52*DAY,"source":"app"}));
    a.sync()?;
    relay.advance(16 * DAY);
    relay.sweep();
    assert!(codes(&a.sync()?).contains(&"clock_skew".into()));
    relay.state.borrow_mut().throttle = Some(7);
    assert!(codes(&a.sync_once()?).contains(&"clock_skew".into()));
    a.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert!(a.has(&id) && a.has(&local));
    relay.state.borrow_mut().time = now();
    assert!(!codes(&a.sync()?).contains(&"clock_skew".into()));
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!a.has(&id) && !a.has(&local));
    Ok(())
}

#[test]
fn intent_offline_unpin_after_local_expiry_without_an_active_copy() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(
        json!({"kind":"text","text":"old","source":"app","pinned":true,"created":now()-52*DAY}),
    );
    a.sync()?;
    b.sync()?;
    b.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
    b.execute_sql("UPDATE clips SET grace=?", [now() - 1]);
    b.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert!(!b.has(&id));
    b.sync()?;
    a.sync()?;
    assert!(!relay.row(&id).unwrap().keep);
    assert!(!a.query::<bool>("SELECT pinned FROM clips"));
    assert!(!b.has(&id));
    assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 0);
    Ok(())
}

#[test]
fn pull_without_local_edits_preserves_a_later_grace() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id =
        a.capture(json!({"kind":"text","source":"editor","text":"past note","importId":"old"}));
    a.sync()?;
    b.sync()?;
    let grace = b.query::<i64>("SELECT grace FROM clips");
    assert!(grace > 0);
    assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 0);
    // Simulate a sender carrying a shorter deadline on a real metadata edit.
    a.execute_sql("UPDATE clips SET grace=0", []);
    a.native("edit", json!({"id":id,"pinned":false,"label":"New"}))?;
    a.sync()?;
    assert_eq!(relay.row(&id).unwrap().grace, 0);
    b.sync()?;
    assert_eq!(
        b.query::<i64>("SELECT grace FROM clips WHERE label='New'"),
        grace
    );
    assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 0);
    Ok(())
}

#[test]
fn intent_fallback_counts_from_grace_and_rescan_restores_the_same_nonce() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let id = a.capture(json!({"kind":"text","text":"old","source":"app","created":now()-52*DAY}));
    a.sync()?;
    a.execute_sql("UPDATE clips SET grace=?", [now() - 1]);
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(a.has(&id));
    a.execute_sql("UPDATE clips SET grace=?", [now() - 17 * DAY]);
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!a.has(&id));
    a.native("retention", json!({"days":90}))?;
    a.store(|s| s.rescan())?;
    a.sync()?;
    assert!(a.has(&id));
    Ok(())
}

#[test]
fn spool_local_capture_reissue_and_cleanup_work_while_offline() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let blobs = a.store.borrow().blobs.clone();
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    let mut image = photo("frame");
    image["created"] = json!(now() - 48 * DAY);
    let id = a.capture(image.clone());
    let size = a.query::<i64>("SELECT spooled FROM clips");
    assert_eq!(size, 45);
    assert_eq!(a.native("capture", image.clone())?["id"], id);
    assert_eq!(a.store.borrow().full(&id)?["data"], image["data"]);
    a.sync()?;
    b.sync()?;
    assert!(b.has(&id));
    relay.advance(16 * DAY);
    relay.sweep();
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    let new_id = replacement_id(&a.root(), &id);
    assert_eq!(a.store.borrow().full(&new_id)?["data"], image["data"]);
    assert!(!blobs.exists());
    std::fs::rename(&away, &blobs)?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(blobs.join(&new_id).is_file());
    assert_eq!(a.query::<i64>("SELECT spooled FROM clips"), 0);
    assert_eq!(a.store.borrow().full(&new_id)?["data"], image["data"]);
    Ok(())
}

#[test]
fn spool_limit_and_drain_failure_preserve_the_only_copy() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let blobs = a.store.borrow().blobs.clone();
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    let id = a.capture(photo("frame"));
    a.execute_sql("UPDATE clips SET spooled=512*1024*1024", []);
    assert_eq!(
        code_of(a.native("capture", photo("overflow")).unwrap_err()),
        STORAGE
    );
    assert_eq!(a.query::<i64>("SELECT count(*) FROM clips"), 1);
    a.execute_sql("UPDATE clips SET spooled=45", []);
    std::fs::rename(&away, &blobs)?;
    // An unexpected existing destination is never overwritten or journalled for deletion.
    std::fs::write(blobs.join(&id), b"other")?;
    let result = a.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert!(codes(&result).contains(&STORAGE.to_string()));
    assert_eq!(std::fs::read(blobs.join(&id))?, b"other");
    assert_eq!(a.store.borrow().full(&id)?["data"], b64(b"frame"));
    a.native("delete", json!({"id":id}))?;
    assert_eq!(a.query::<i64>("SELECT count(*) FROM garbage"), 0);
    assert_eq!(std::fs::read(blobs.join(&id))?, b"other");
    Ok(())
}

#[test]
fn metadata_edits_reuse_the_blob_and_only_new_readers_download_it() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let image = photo(&"frame ".repeat(7500));
    let id = a.capture(image.clone());
    a.sync()?;
    b.sync()?;
    let key = relay.row(&id).unwrap().object.unwrap();
    let puts = relay.routes("/v2/stream");
    let reads = relay.routes("/v2/blob");
    b.native("edit", json!({"id":id,"pinned":true,"label":"Art"}))?;
    b.sync()?;
    a.sync()?;
    assert_eq!(relay.routes("/v2/stream"), puts);
    assert_eq!(relay.routes("/v2/blob"), reads);
    assert_eq!(relay.row(&id).unwrap().object, Some(key.clone()));
    assert_eq!(a.query::<String>("SELECT label FROM clips"), "Art");
    std::fs::rename(&a.store.borrow().blobs, a.dir.path().join("unplugged"))?;
    a.native("edit", json!({"id":id,"pinned":false,"label":"Other"}))?;
    a.sync()?;
    b.sync()?;
    assert_eq!(relay.routes("/v2/stream"), puts);
    assert_eq!(relay.routes("/v2/blob"), reads);
    assert_eq!(b.query::<String>("SELECT label FROM clips"), "Other");
    let c = Node::joined(&relay, &b, "New");
    c.sync()?;
    assert_eq!(relay.routes("/v2/blob"), reads + 1);
    let item = c.store.borrow().full(&id)?;
    assert_eq!(item["data"], image["data"]);
    assert_eq!(item["label"], "Other");
    assert_eq!(item["pinned"], false);
    Ok(())
}

#[test]
fn metadata_is_bound_to_the_base_ciphertext_and_the_new_retention() -> Result<()> {
    for mutate_base in [true, false] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        let b = Node::joined(&relay, &a, "Laptop");
        let id = a.capture(text("original"));
        a.sync()?;
        let original = relay.row(&id).unwrap().cipher.unwrap();
        a.native("edit", json!({"id":id,"pinned":true,"label":"Art"}))?;
        a.sync()?;
        {
            let mut state = relay.state.borrow_mut();
            let row = state.history.get_mut(&id).unwrap();
            assert_eq!(row.cipher.as_ref(), Some(&original));
            assert!(row.metadata.is_some());
            if mutate_base {
                row.cipher.as_mut().unwrap()[0] ^= 1;
            } else {
                row.keep = false;
            }
        }
        assert_eq!(b.sync()?["quarantined"], 1);
        assert!(!b.has(&id));
    }
    Ok(())
}

#[test]
fn probe_repin_resumes_after_the_relay_prunes_the_expiry() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let mut image = photo("old picture");
    image["created"] = json!(now() - 40 * DAY);
    let id = a.capture(image);
    a.sync()?;
    b.sync()?;
    let blobs = b.store.borrow().blobs.clone();
    let away = b.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    relay.advance(16 * DAY);
    relay.sweep();
    relay.state.borrow_mut().time = now();
    b.sync()?;
    assert!(
        codes(&b.store(|db| db.maintain(&json!({"syncEnabled":true})))?).contains(&STORAGE.into())
    );
    relay.prune();
    std::fs::rename(&away, &blobs)?;
    b.sync()?;
    a.sync()?;
    let replacement = replacement_id(&a.root(), &id);
    assert!(a.has(&replacement) && b.has(&replacement) && relay.row(&replacement).unwrap().keep);
    assert_eq!(b.query::<i64>("SELECT count(*) FROM unapplied"), 0);
    Ok(())
}

#[test]
fn probe_unread_version_stops_receipts_until_replaced_then_repeated_copy_refreshes_date()
-> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    b.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":b.dir.path().join("archive")})))?;
    let id = a.capture(json!({"kind":"text","text":"old","created":now()-7*DAY,"source":"app"}));
    a.sync()?;
    b.sync()?;
    b.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    b.sync()?;
    assert!(relay.row(&id).unwrap().preserved);
    let nonce = Uuid::new_v4().to_string();
    relay.insert_v1(&id, &nonce, 0, vec![4; 68]);
    assert_eq!(b.sync()?["quarantined"], 1);
    b.native("capture", text("old"))?;
    assert_eq!(b.sync()?["quarantined"], 1);
    assert_eq!(relay.row(&id).unwrap().nonce, nonce);
    assert!(!relay.row(&id).unwrap().preserved);
    assert!(b.store.borrow().receipts_due()?.is_empty());
    let current = Uuid::new_v4().to_string();
    let mut value = a.store.borrow().full(&id)?;
    value["grace"] = json!(0);
    let cipher = encrypt(
        &a.root(),
        &serde_json::to_vec(&value)?,
        &aad(&id, &current, Retention::V1 { expires: 0 }),
    )?;
    relay.insert_v1(&id, &current, 0, cipher);
    assert_eq!(b.sync()?["quarantined"], 0);
    b.sync()?;
    assert!(relay.row(&id).unwrap().preserved);
    assert_eq!(
        b.query::<i64>("SELECT clips.created-archives.created FROM clips JOIN archives USING(id)"),
        0
    );
    assert!(b.query::<i64>("SELECT created FROM archives") > now() - DAY);
    Ok(())
}

#[test]
fn probe_populated_v1_rescan_then_repeat_keeps_a_concurrent_pin() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let opts = json!({"db":dir.path().join("db"),"blobs":dir.path().join("blobs"),"device":"Laptop","key":b64([42;32])});
    let (db, _) = Store::connect(&opts, rusqlite::OpenFlags::default())?;
    db.execute_batch(include_str!("../schema.sql"))?;
    let id = Uuid::new_v4().to_string();
    let n = Uuid::new_v4().to_string();
    db.execute("INSERT INTO clips(id,kind,text,ocr,created,source,device,remote,visible,syncable,hoardable,blob) VALUES(?,'text','normal','',?,'app','Desk',1,0,1,1,0)",params![id,now()-DAY])?;
    db.execute("INSERT INTO versions VALUES(?,?,1,0)", params![id, n])?;
    drop(db);
    let (mut store, _) = Store::open(&opts)?;
    store.rescan()?;
    let root = [3; 32];
    for (cursor, nonce, pinned) in [(1, n, false), (2, Uuid::new_v4().to_string(), true)] {
        let clip = json!({"id":id,"kind":"text","text":"normal","device":"Desk","pinned":pinned,"label":"","source":"app","agent":"","purpose":"","ocr":"","created":now()-DAY,"grace":0});
        let retention = Retention::V1 { expires: 0 };
        let data = encrypt(
            &root,
            &serde_json::to_vec(&clip)?,
            &aad(&id, &nonce, retention),
        )?;
        assert!(store.receive(
            &root,
            Change {
                cursor,
                id: id.clone(),
                nonce,
                retention,
                metadata: None,
                payload: Payload::Data(data)
            }
        )?);
        if cursor == 1 {
            store.finish_snapshot(&root)?;
            store.native("capture", &text("normal"))?;
        }
    }
    let upload = store.next_upload(&root)?.unwrap();
    assert!(upload.edit && upload.retention.0);
    assert_eq!(store.full(&id)?["pinned"], true);
    Ok(())
}

#[test]
fn private_copies_survive_parallel_withdrawals_and_a_peer_vault_move() -> Result<()> {
    for vault in [false, true] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        let b = Node::joined(&relay, &a, "Laptop");
        let c = Node::joined(&relay, &a, "Other");
        let image = photo("same picture");
        let id = a.capture(image.clone());
        a.sync()?;
        b.sync()?;
        c.sync()?;
        for device in [&a, &b] {
            let mut repeat = image.clone();
            repeat["private"] = json!(true);
            let captured = device.native("capture", repeat)?;
            assert_eq!(captured["class"], "private");
            assert_eq!(captured["id"], id);
        }
        if vault {
            a.native("vaultMove", json!({"id":id}))?;
        }
        a.sync()?;
        b.sync()?;
        a.sync()?;
        c.sync()?;
        relay.prune();
        b.store(|s| s.rescan())?;
        b.sync()?;
        assert!(!c.has(&id));
        assert_eq!(a.has(&id), !vault);
        assert_eq!(a.query::<bool>("SELECT count(*) FROM vault"), vault);
        assert!(b.has(&id));
        assert_eq!(b.store.borrow().full(&id)?["data"], image["data"]);
        assert_eq!(b.native("privacy", json!({"id":id}))?["private"], true);
        b.native("delete", json!({"id":id}))?;
        assert!(!b.has(&id));
    }
    Ok(())
}

#[test]
fn private_reclassification_withdraws_even_a_peer_copy_and_spares_both_devices() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("legacy note"));
    a.sync()?;
    b.sync()?;
    for device in [&a, &b] {
        device.execute_sql("UPDATE clips SET checked=0,ocr='password: Huginn2026!'", []);
        device.store(Store::reclassify)?;
    }
    b.sync()?;
    assert!(relay.row(&id).unwrap().deleted);
    a.sync()?;
    b.sync()?;
    for device in [&a, &b] {
        assert_eq!(device.native("privacy", json!({"id":id}))?["private"], true);
        assert_eq!(device.query::<i64>("SELECT count(*) FROM pending"), 0);
    }
    Ok(())
}

#[test]
fn private_declassification_before_the_withdrawal_syncs_still_uses_a_new_id() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let id = a.capture(text("declared ordinary"));
    a.sync()?;
    b.sync()?;
    b.make_private(&id);
    b.native("declassify", json!({"id":id}))?;
    b.sync()?;
    a.sync()?;
    assert!(relay.row(&id).unwrap().deleted);
    assert!(!a.has(&id) && !b.has(&id));
    let new_id = b.query::<String>("SELECT id FROM clips");
    assert!(a.has(&new_id));
    Ok(())
}

#[test]
fn retry_a_missing_reissue_after_pruning_or_expiry_during_push() -> Result<()> {
    for pruned in [true, false] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        let mut old = photo("old picture");
        old["created"] = json!(now() - 40 * DAY);
        let id = a.capture(old);
        a.sync()?;
        a.sync()?;
        a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
        let source = a.store.borrow().blobs.join(&id);
        let away = a.dir.path().join("unplugged");
        std::fs::rename(&source, &away)?;
        let other = a.capture(photo("later"));
        let expire = {
            let relay = relay.clone();
            move || {
                relay.advance(16 * DAY);
                relay.sweep();
                relay.state.borrow_mut().time = now();
                if pruned {
                    relay.prune();
                }
            }
        };
        if pruned {
            expire();
        } else {
            *relay.before_push.borrow_mut() = Some(Box::new(expire));
        }
        let report = a.sync()?;
        assert!(codes(&report).contains(&"attachment_unreadable".into()));
        assert!(relay.row(&other).is_some());
        assert_eq!(
            a.query::<i64>("SELECT count(*) FROM pending WHERE retry_at>0"),
            1
        );
        let calls = relay.routes("/v2/push");
        a.sync()?;
        assert_eq!(relay.routes("/v2/push"), calls);
        std::fs::rename(&away, &source)?;
        a.execute_sql("UPDATE pending SET retry_at=0", []);
        a.execute_sql("UPDATE unapplied SET retry_at=0", []);
        a.sync()?;
        let new_id = replacement_id(&a.root(), &id);
        assert!(a.has(&new_id) && relay.row(&new_id).unwrap().keep);
    }
    Ok(())
}

#[test]
fn spool_budget_includes_rekeys_before_the_row_moves() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let blobs = a.store.borrow().blobs.clone();
    std::fs::rename(&blobs, a.dir.path().join("unplugged"))?;
    let id = a.capture(photo("frame"));
    let other = a.capture(photo("second"));
    let destination = Uuid::new_v4().to_string();
    let used = || a.store(|s| store::spool_used(&s.db));
    let before = used()?;
    let key = || a.store(|s| s.copy_attachment(&id, &destination));
    a.execute_sql(
        "UPDATE clips SET spooled=? WHERE id=?",
        params![store::SPOOL_LIMIT - 45, &other],
    );
    assert_eq!(code_of(key().unwrap_err()), STORAGE);
    assert_eq!(used()?, store::SPOOL_LIMIT);
    a.execute_sql("UPDATE clips SET spooled=46 WHERE id=?", [&other]);
    key()?;
    // A crash between writing and moving the row leaves a charged file.
    assert_eq!(used()?, before + 45);
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert_eq!(used()?, before);
    assert_eq!(a.store.borrow().full(&id)?["data"], b64(b"frame"));
    Ok(())
}

#[test]
fn private_repeat_with_a_failed_repair_still_withdraws_all_ordinary_copies() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let blobs = a.store.borrow().blobs.clone();
    std::fs::rename(&blobs, a.dir.path().join("unplugged"))?;
    let image = photo("frame");
    let first = a.capture(image.clone());
    let mut pinned = image.clone();
    pinned["pinned"] = json!(true);
    let recent = a.capture(pinned);
    a.sync()?;
    let path = a.store(|s| store::attachment(&s.db, &s.blobs, &recent))?;
    std::fs::write(&path, b"broken")?;
    a.execute_sql(
        "UPDATE clips SET spooled=? WHERE id=?",
        params![store::SPOOL_LIMIT - 45, &first],
    );
    let mut repeat = image.clone();
    repeat["private"] = json!(true);
    repeat["importId"] = json!("picture-1");
    assert_eq!(
        code_of(a.native("capture", repeat.clone()).unwrap_err()),
        STORAGE
    );
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM clips WHERE private AND NOT syncable"),
        2
    );
    assert_eq!(a.query::<i64>("SELECT count(*) FROM imports"), 0);
    a.sync()?;
    assert!(relay.row(&first).unwrap().deleted && relay.row(&recent).unwrap().deleted);
    a.execute_sql("UPDATE clips SET spooled=45", []);
    assert_eq!(a.native("capture", repeat)?["class"], "private");
    assert_eq!(a.store.borrow().full(&recent)?["data"], image["data"]);
    Ok(())
}

#[test]
fn metadata_wrong_size_object_is_replaced_before_the_edit_is_acknowledged() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let image = photo(&"frame ".repeat(7500));
    let id = a.capture(image.clone());
    a.sync()?;
    let key = relay.row(&id).unwrap().object.unwrap();
    relay
        .state
        .borrow_mut()
        .objects
        .get_mut(&key)
        .unwrap()
        .pop();
    a.native("edit", json!({"id":id,"pinned":true,"label":"Art"}))?;
    a.sync()?;
    let repaired = relay.row(&id).unwrap();
    assert_ne!(repaired.object.as_deref(), Some(key.as_str()));
    assert!(repaired.metadata.is_none());
    b.sync()?;
    let item = b.store.borrow().full(&id)?;
    assert_eq!(item["data"], image["data"]);
    assert_eq!(item["label"], "Art");
    Ok(())
}

#[test]
fn a_batch_cannot_remask_or_unhide_a_withdrawn_replacement() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let prior = a.capture(text("first fallback"));
    let replacement = a.capture(json!({"kind":"html","text":"other fallback",
        "source":"app","data":b64(b"<b>ordinary</b>")}));
    a.sync()?;
    // Two members, loaded before the earlier row's OCR triggers a withdrawal.
    a.execute_sql(
        "INSERT INTO lineage VALUES(?,?)",
        params![replacement, prior],
    );
    a.execute_sql("UPDATE clips SET checked=0", []);
    a.execute_sql(
        "UPDATE clips SET ocr=? WHERE id=?",
        params![TEST_SECRET, prior],
    );
    let path = a.store.borrow().blobs.join(&replacement);
    let away = a.dir.path().join("away");
    std::fs::rename(&path, &away)?;
    a.store(Store::reclassify)?;
    assert_eq!(a.query::<i64>("SELECT count(*) FROM withdrawals"), 2);
    assert_eq!(
        a.query::<i64>("SELECT min(checked) FROM clips"),
        store::DETECTOR
    );
    // Reproduce a mask left by an interrupted older pass, then let an
    // ordinary verdict arrive. The withdrawal must still win.
    a.execute_sql("UPDATE clips SET checked=-1 WHERE id=?", [&replacement]);
    std::fs::rename(&away, &path)?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert_eq!(
        a.query::<i64>(
            "SELECT count(*) FROM clips WHERE private AND NOT syncable AND NOT hoardable"
        ),
        2
    );
    assert_eq!(
        a.query::<i64>("SELECT min(checked) FROM clips"),
        store::DETECTOR
    );
    Ok(())
}

#[test]
fn unreadable_markup_waits_locally_without_withdrawing_intact_peer_copies() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let archive = b.dir.path().join("archive");
    b.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":archive})))?;
    let html =
        json!({"kind":"html","text":"important","source":"editor","data":b64(b"<b>important</b>")});
    let id = a.capture(html);
    a.sync()?;
    b.sync()?;
    b.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert_eq!(b.query::<i64>("SELECT count(*) FROM archives"), 1);
    // Simulate v1->v2 upgrade (checked=0) on A while A's external blob drive is unplugged
    // (or A's single attachment file is missing).
    let blobs = a.store.borrow().blobs.clone();
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    a.execute_sql("UPDATE clips SET checked=0 WHERE id=?", [&id]);
    a.store(Store::reclassify)?;
    assert!(a.query::<bool>("SELECT private FROM clips"));
    assert!(a.query::<i64>("SELECT checked FROM clips") < store::DETECTOR);
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM pending WHERE op='delete'"),
        0
    );
    assert_eq!(
        code_of(a.native("grant", json!({"id":id})).unwrap_err()),
        "refused"
    );
    let nonce = relay.row(&id).unwrap().nonce;
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    // A restore interrupted after inserting the active row can leave the
    // pending dates from local expiry alongside a now-masked live clip.
    a.execute_sql(
        "UPDATE pending SET expired_created=1,expired_grace=0 WHERE id=?",
        [&id],
    );
    assert!(a.store.borrow().next_pending()?.is_none());
    a.sync()?;
    b.sync()?;
    assert_eq!(relay.row(&id).unwrap().nonce, nonce);
    assert!(b.has(&id));
    assert_eq!(b.query::<i64>("SELECT count(*) FROM archives"), 1);
    std::fs::rename(&away, &blobs)?;
    let path = blobs.join(&id);
    let sealed = std::fs::read(&path)?;
    std::fs::write(&path, b"damaged")?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    a.sync()?;
    assert_eq!(relay.row(&id).unwrap().nonce, nonce);
    assert!(a.query::<bool>("SELECT private FROM clips"));
    std::fs::write(path, sealed)?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!a.query::<bool>("SELECT private FROM clips"));
    assert_eq!(a.query::<i64>("SELECT checked FROM clips"), store::DETECTOR);
    a.sync()?;
    assert!(relay.row(&id).unwrap().keep);
    Ok(())
}

#[test]
fn open_authenticates_a_masked_replacement_with_local_clearance() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let blobs = dir.path().join("blobs");
    let opts =
        json!({"db":dir.path().join("history"),"blobs":blobs,"device":"Desk","key":b64([7;32])});
    let (mut db, _) = Store::open(&opts)?;
    let root = [9; 32];
    let mut html = json!({"kind":"html","text":"Huginn2026!","source":"app",
                       "data":b64(format!("<b>{TEST_SECRET}</b>"))});
    let id = req(&db.native("capture", &html)?, "id")?.to_owned();
    db.declassify(&id)?;
    let replacement = replacement_id(&root, &id);
    html["id"] = json!(replacement);
    html["device"] = json!("Peer");
    html["detector"] = json!(store::DETECTOR);
    db.capture(&html, Origin::Remote)?;
    // The verified original was cleared here. Its replacement was
    // previously masked and has its own cached text verdict.
    db.db.execute(
        "UPDATE clips SET checked=-1,private=1,hoardable=0 WHERE id=?",
        [&replacement],
    )?;
    db.reissue(&root, &id, true)?;
    let state = |db: &Store| -> rusqlite::Result<(i64, i64, bool, bool)> {
        db.db.query_row(
            "SELECT declassified,checked,private,agent_blocked FROM clips WHERE id=?",
            [&replacement],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
        )
    };
    let masked = (store::CLEARED_HERE, -1, true, true);
    assert_eq!(state(&db)?, masked);
    drop(db);
    let path = blobs.join(&replacement);
    let offline = dir.path().join("offline");
    std::fs::rename(&path, &offline)?;
    let (db, opened) = Store::open(&opts)?;
    assert_eq!(codes(&opened), [STORAGE]);
    assert_eq!(state(&db)?, masked);
    drop(db);
    std::fs::rename(offline, path)?;
    let (db, opened) = Store::open(&opts)?;
    assert_eq!(
        state(&db)?,
        (store::CLEARED_HERE, store::DETECTOR, false, true)
    );
    assert!(opened.get("problems").is_none());
    assert_eq!(db.full(&replacement)?["data"], html["data"]);
    Ok(())
}

#[test]
fn masked_markup_is_reported_at_open_and_repaired_by_a_matching_repeat() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let blobs = dir.path().join("blobs");
    let opts =
        json!({"db":dir.path().join("history"),"blobs":blobs,"device":"Desk","key":b64([7;32])});
    let (mut store, _) = Store::open(&opts)?;
    let html = json!({"kind":"html","text":"note","source":"app","data":b64(b"<b>note</b>")});
    let id = req(&store.native("capture", &html)?, "id")?.to_owned();
    store
        .db
        .execute("UPDATE clips SET checked=0 WHERE digest IS NOT NULL", [])?;
    drop(store);
    std::fs::rename(blobs.join(&id), dir.path().join("missing"))?;
    let (mut store, opened) = Store::open(&opts)?;
    assert_eq!(opened["problems"][0]["code"], STORAGE);
    assert_eq!(codes(&opened), [STORAGE]);
    assert_eq!(store.privacy(&id)?["private"], true);
    assert_eq!(store.native("capture", &html)?["id"], id);
    let maintained = store.maintain(&json!({"syncEnabled":true}))?;
    assert!(codes(&maintained).is_empty());
    assert_eq!(store.privacy(&id)?["private"], false);
    assert_eq!(store.full(&id)?["data"], html["data"]);
    Ok(())
}

#[test]
fn deleting_masked_markup_is_local_even_on_retry_and_after_relay_expiry() -> Result<()> {
    for expired in [true, false] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        let b = Node::joined(&relay, &a, "Laptop");
        for node in [&a, &b] {
            node.store(|s| {
                s.paths(&json!({"blobs":s.blobs,"archive":node.dir.path().join("archive")}))
            })?;
        }
        let html = json!({"kind":"html","text":"note","source":"editor","created":now()-35*DAY,"data":b64(b"<b>note</b>")});
        let id = a.capture(html.clone());
        a.sync()?;
        b.sync()?;
        for node in [&a, &b] {
            node.store(|s| s.archive_one(&id))?;
        }
        std::fs::rename(
            a.store.borrow().blobs.join(&id),
            a.dir.path().join("missing"),
        )?;
        a.execute_sql("UPDATE clips SET checked=0", []);
        a.store(Store::reclassify)?;
        a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
        if expired {
            relay_advance_and_sweep(&relay);
            a.sync()?;
            assert_eq!(
                a.query::<i64>("SELECT count(*) FROM unapplied WHERE reason='storage_unavailable'"),
                1
            );
        }
        assert_eq!(a.store.borrow().waiting_for_storage()?, 1);
        a.native("delete", json!({"id":id}))?;
        assert!(!a.has(&id));
        assert_eq!(
            code_of(a.native("delete", json!({"id":id})).unwrap_err()),
            "not_found"
        );
        assert_eq!(a.query::<i64>("SELECT count(*) FROM pending"), 0);
        assert_eq!(a.query::<i64>("SELECT count(*) FROM archives"), 1);
        a.sync()?;
        b.sync()?;
        assert_eq!(a.store.borrow().waiting_for_storage()?, 0);
        assert!(relay.row(&id).unwrap().proof.is_none());
        assert_eq!(b.store.borrow().full(&id)?["data"], html["data"]);
        assert_eq!(b.query::<i64>("SELECT count(*) FROM archives"), 1);
        let restored = a.store(|s| s.archive_restore(&id, archive::Reader::Owner))?;
        assert_eq!(
            a.store.borrow().full(req(&restored, "id")?)?["data"],
            html["data"]
        );
    }
    Ok(())
}

#[test]
fn unreadable_markup_blocks_local_sharing_but_readable_secrets_still_withdraw() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let archive = a.dir.path().join("archive");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":archive})))?;
    let id =
        a.capture(json!({"kind":"rtf","text":"readable","source":"app","data":b64(b"markup")}));
    a.sync()?;
    a.store(|s| s.archive_one(&id))?;
    let path = a.store.borrow().blobs.join(&id);
    std::fs::rename(path, a.dir.path().join("missing"))?;
    a.execute_sql("UPDATE clips SET checked=0", []);
    a.store(Store::reclassify)?;
    assert_eq!(a.query::<i64>("SELECT count(*) FROM pending"), 0);
    assert!(a.store(|s| s.archive_one(&id)).is_err());
    assert!(a.store(|s| s.receipts_due())?.is_empty());
    assert_eq!(a.native("archiveSearch", json!({}))?["items"], json!([]));
    a.execute_sql("UPDATE clips SET ocr='password: Huginn2026!'", []);
    a.store(Store::reclassify)?;
    assert_eq!(a.query::<String>("SELECT op FROM pending"), "delete");
    a.sync()?;
    assert!(relay.row(&id).unwrap().deleted);
    Ok(())
}

#[test]
fn vault_withdrawal_purges_lineage_even_after_relay_restore() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    let a_archive = a.dir.path().join("archive");
    let b_archive = b.dir.path().join("archive");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":a_archive})))?;
    b.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":b_archive})))?;
    let id = a
        .capture(json!({"kind":"text","text":"bank secret","created":now()-31*DAY,"source":"app"}));
    a.sync()?;
    b.sync()?;
    // Both A and B archive X.
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    b.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    a.sync()?;
    b.sync()?;
    // Snapshot the relay before expiry so we can simulate a restore later.
    let pre_expiry_row = relay.row(&id).unwrap();
    relay.sweep();
    // A offline-pins X -> reissues as Y (lineage(Y, X)) and uploads Y.
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    let y = replacement_id(&a.root(), &id);
    assert!(a.has(&y));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM archives"), 1);
    assert_eq!(b.query::<i64>("SELECT count(*) FROM archives"), 1);
    // Before B pulls Y, A withdraws Y (private repeat) and moves Y to the vault.
    a.make_private(&y);
    a.native("vaultMove", json!({"id":y}))?;
    assert!(!a_archive.join(format!("{id}.clip")).exists());
    a.sync()?;
    b.sync()?;
    for n in [&a, &b] {
        assert_eq!(n.query::<i64>("SELECT count(*) FROM archives"), 0);
        assert!(
            n.store(|s| s.archive_restore(&id, archive::Reader::Owner))
                .is_err()
        );
    }
    {
        let mut state = relay.state.borrow_mut();
        state.epoch = "restored-epoch".into();
        state.history.clear();
        state.deletions.clear();
        state.retired.clear();
        state.operations.clear();
        state.history.insert(id.clone(), pre_expiry_row);
    }
    a.sync()?;
    let c = Node::joined(&relay, &a, "Phone");
    c.sync()?;
    assert!(!c.has(&id));
    Ok(())
}

#[test]
fn vault_withdrawal_reports_unplugged_archive_and_removes_file_on_reconnect() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let archive = a.dir.path().join("archive");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":archive})))?;
    let id = a.capture(text("archived secret"));
    a.sync()?;
    a.store(|s| s.archive_one(&id))?;
    let clip_file = archive.join(format!("{id}.clip"));
    assert!(clip_file.exists());
    // Demote manually like a_synced_clip_moved_to_the_vault_is_withdrawn_everywhere,
    // except unplug the archive drive first.
    a.execute_sql(
        "UPDATE clips SET private=1,visible=0,syncable=0,hoardable=0 WHERE id=?",
        [&id],
    );
    let unplugged = a.dir.path().join("unplugged_archive");
    std::fs::rename(&archive, &unplugged)?;
    let moved = a.native("vaultMove", json!({"id":id}))?;

    assert!(codes(&moved).contains(&STORAGE.to_string()));
    assert_eq!(a.query::<i64>("SELECT count(*) FROM garbage"), 1);
    std::fs::rename(&unplugged, &archive)?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!clip_file.exists());
    Ok(())
}

#[test]
fn forget_detaches_a_relay_expired_copy_still_in_local_history() -> Result<()> {
    let first = Relay::new();
    let a = Node::first(&first, "Desk");
    let b = Node::joined(&first, &a, "Laptop");
    b.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":b.dir.path().join("archive")})))?;
    let id = a.capture(
        json!({"kind":"text","text":"account 1 secret note","created":now()-35*DAY,"source":"app"}),
    );
    a.sync()?;
    b.sync()?;
    b.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    b.sync()?;
    // Relay expires clip on Account 1; B pulls expiry before B's hourly maintain runs.
    relay_advance_and_sweep(&first);
    b.sync()?;
    // B still holds the clip in `clips`, but `retired()` deleted `versions(id)`.
    assert!(b.has(&id));
    assert_eq!(b.query::<i64>("SELECT count(*) FROM versions"), 0);
    // B forgets Account 1 and joins Account 2.
    b.call("forgetAccount", json!({}))?;
    let second = Relay::new();
    let c = Node::first(&second, "Account2Phone");
    let mut b = Rc::try_unwrap(b).ok().unwrap();
    b.relay = second.clone();
    b.join(s(&c.call("pair", json!({}))?, "code"))?;
    b.sync()?;
    // User pins/edits or repeats the clip on B after joining the second account.
    b.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    b.sync()?;
    c.sync()?;

    assert!(!c.has(&id));
    assert!(second.row(&id).is_none());
    assert!(b.has(&id));
    Ok(())
}

fn relay_advance_and_sweep(relay: &Relay) {
    relay.advance(16 * DAY);
    relay.sweep();
    relay.state.borrow_mut().time = now();
}

#[test]
fn detached_edits_do_not_block_expiry_and_merge_on_rejoin() -> Result<()> {
    let first = Relay::new();
    let a = Node::first(&first, "Desk");
    let b = Node::joined(&first, &a, "Laptop");
    let id = a.capture(text("detached pin"));
    a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
    a.sync()?;
    b.sync()?;
    a.call("forgetAccount", json!({}))?;
    let second = Relay::new();
    let c = Node::first(&second, "Phone");
    let mut a = Rc::try_unwrap(a).ok().unwrap();
    a.relay = second.clone();
    a.join(s(&c.call("pair", json!({}))?, "code"))?;
    a.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
    a.execute_sql("UPDATE clips SET created=0,grace=0", []);
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!a.has(&id));
    a.sync()?;
    assert!(second.row(&id).is_none());
    a.call("forgetAccount", json!({}))?;
    a.relay = first.clone();
    a.join(s(&b.call("pair", json!({}))?, "code"))?;
    a.sync()?;
    b.sync()?;
    assert!(!b.query::<bool>("SELECT pinned FROM clips"));
    Ok(())
}

#[test]
fn declassified_history_archives_locally_without_sync_or_when_detached() -> Result<()> {
    // Case A: Local-only (sync off) with archive configured.
    let (root, mut store) = test_store();
    store.paths(&json!({"blobs":store.blobs,"archive":root.path().join("archive")}))?;
    let clip = json!({"kind":"text","text":"important note","source":"editor"});
    let id = req(&store.native("capture", &clip)?, "id")?.to_owned();
    // No account has ever been bound, so a private repeat needs no relay deletion.
    let mut priv_clip = clip.clone();
    priv_clip["private"] = json!(true);
    store.native("capture", &priv_clip)?;
    assert_eq!(
        store
            .db
            .query_row("SELECT count(*) FROM withdrawals", [], |r| r
                .get::<_, i64>(0))?,
        0
    );
    store.native("declassify", &json!({"id":id}))?;
    store.db.execute("UPDATE clips SET created=0", [])?;
    store.maintain(&json!({"syncEnabled":false}))?;

    assert_eq!(
        store
            .db
            .query_row("SELECT count(*) FROM clips", [], |r| r.get::<_, i64>(0))?,
        0
    );
    assert_eq!(
        store
            .db
            .query_row("SELECT count(*) FROM archives", [], |r| r.get::<_, i64>(0))?,
        1
    );

    // Case B: Detached withdrawn clip declassified after forgetAccount & joining Account 2.
    let first = Relay::new();
    let a = Node::first(&first, "Desk");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":a.dir.path().join("archive")})))?;
    let id = a.capture(text("from account 1"));
    a.sync()?;
    a.make_private(&id);
    a.sync()?;
    a.call("forgetAccount", json!({}))?;
    let second = Relay::new();
    let c = Node::first(&second, "Phone");
    let mut a = Rc::try_unwrap(a).ok().unwrap();
    a.relay = second.clone();
    a.join(s(&c.call("pair", json!({}))?, "code"))?;
    a.native("declassify", json!({"id":id}))?;
    a.sync()?;

    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!a.has(&id));
    let archived = a.query::<String>("SELECT id FROM clips");
    assert_ne!(archived, id);
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM pending WHERE op='put'"),
        0
    );
    assert_eq!(
        a.query::<i64>(
            "SELECT count(*) FROM parked JOIN detached USING(id,account) WHERE op='put'"
        ),
        1
    );
    // Detached history follows the local deadline, even during the extra
    // hold that applies to items the current account might still upload.
    a.execute_sql("UPDATE clips SET created=?", [now() - 31 * DAY]);
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    assert!(!a.has(&archived));
    assert_eq!(a.query::<String>("SELECT id FROM archives"), archived);
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM parked WHERE op='put'"),
        0
    );
    a.sync()?;
    assert!(second.row(&archived).is_none());
    a.store(|s| s.archive_restore(&archived, archive::Reader::Owner))?;
    Ok(())
}

#[test]
fn a_peer_deletion_retires_the_live_second_replacement_on_the_relay() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let b = Node::joined(&relay, &a, "Laptop");
    b.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":b.dir.path().join("archive")})))?;
    let x = a.capture(
        json!({"kind":"text","text":"should stay deleted","created":now()-35*DAY,"source":"app"}),
    );
    a.sync()?;
    b.sync()?;
    b.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    b.sync()?;
    // Hop 1: X expires; A reissues as Y (lineage Y -> X).
    relay_advance_and_sweep(&relay);
    a.native("edit", json!({"id":x,"pinned":true,"label":""}))?;
    a.sync()?;
    let y = replacement_id(&a.root(), &x);
    assert!(relay.row(&y).is_some());
    // Hop 2: A unpins Y, Y expires and its tombstone is pruned while B is offline.
    a.native("edit", json!({"id":y,"pinned":false,"label":""}))?;
    a.execute_sql(
        "UPDATE clips SET created=?,grace=0 WHERE id=?",
        params![now() - 35 * DAY, y],
    );
    a.sync()?;
    relay.state.borrow_mut().history.get_mut(&y).unwrap().anchor =
        Some(round_up_to_day(now() - 40 * DAY));
    relay.state.borrow_mut().history.get_mut(&y).unwrap().grace = 0;
    relay_advance_and_sweep(&relay);
    relay.prune();
    // A pins Y offline -> reissues as Z (lineage Z -> Y -> X).
    a.native("edit", json!({"id":y,"pinned":true,"label":""}))?;
    a.sync()?;
    let z = replacement_id(&a.root(), &y);
    assert!(relay.row(&z).is_some());
    // B (which archived X and never saw Y) manually deletes X from archive!
    b.native("archiveDelete", json!({"id":x}))?;
    b.sync()?;
    // A pulls Deleted(X): only A knows the link from X to Z.
    a.sync()?;
    assert!(!a.has(&z));
    assert!(relay.row(&z).unwrap().deleted);
    // B syncs again and new device C joins: neither can recover the deleted clip.
    b.sync()?;
    let c = Node::joined(&relay, &a, "Phone");
    c.sync()?;
    assert!(!b.has(&z));
    assert!(!c.has(&z));
    Ok(())
}

#[test]
fn journal_failure_before_creation_cannot_wedge_staging_or_spool_draining() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let blobs = a.store.borrow().blobs.clone();
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    let id = a.capture(photo("spooled frame"));
    std::fs::rename(&away, &blobs)?;
    a.execute_sql("CREATE TRIGGER stop_claim BEFORE INSERT ON garbage BEGIN SELECT RAISE(ABORT,'journal unavailable'); END",[]);
    assert!(
        a.store(|s| s.maintain(&json!({"syncEnabled":false})))
            .is_err()
    );
    let other = blobs.join(Uuid::new_v4().to_string());
    assert!(
        a.store(|s| archive::stage(&s.db, &other, b"encrypted"))
            .is_err()
    );
    assert!(!blobs.join(&id).exists() && !other.exists());
    a.execute_sql("DROP TRIGGER stop_claim", []);
    // Interrupt immediately after exclusive creation, before ownership is confirmed.
    a.execute_sql("CREATE TRIGGER stop_confirm BEFORE UPDATE OF creating ON garbage BEGIN SELECT RAISE(ABORT,'interrupted'); END",[]);
    assert!(
        a.store(|s| s.maintain(&json!({"syncEnabled":false})))
            .is_err()
    );
    assert_eq!(std::fs::metadata(blobs.join(&id))?.len(), 0);
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM garbage WHERE creating"),
        1
    );
    a.execute_sql("DROP TRIGGER stop_confirm", []);
    // A competing file that appeared after the absence check stays intact.
    std::fs::write(&other, b"other owner")?;
    a.execute_sql(
        "INSERT INTO garbage(path,creating) VALUES(?,1)",
        [archive::path_str(&other)?],
    );
    a.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert_eq!(std::fs::read(other)?, b"other owner");
    assert_eq!(a.query::<i64>("SELECT spooled FROM clips"), 0);
    assert_eq!(
        a.store.borrow().full(&id)?["data"],
        photo("spooled frame")["data"]
    );
    Ok(())
}

#[test]
fn journal_drain_authenticates_the_spool_before_reserving() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let blobs = a.store.borrow().blobs.clone();
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    let id = a.capture(photo("frame"));
    std::fs::rename(&away, &blobs)?;
    let spool = a.store(|s| store::spool(&s.db))?;
    let path = spool.join(&id);
    let mut broken = std::fs::read(&path)?;
    broken[0] ^= 1;
    std::fs::write(path, broken)?;
    a.execute_sql("CREATE TRIGGER unexpected_claim BEFORE INSERT ON garbage BEGIN SELECT RAISE(ABORT,'unauthenticated reservation'); END",[]);
    let status = a.store(|s| s.maintain(&json!({"syncEnabled":false})))?;
    assert!(codes(&status).contains(&STORAGE.into()));
    assert!(!blobs.join(id).exists());
    Ok(())
}

#[test]
fn legacy_pending_unpin_survives_expiry_without_overriding_concurrent_protection() -> Result<()> {
    for concurrent in [false, true] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        let b = Node::joined(&relay, &a, "Laptop");
        let id = a.capture(json!({"kind":"text","text":"old pinned","source":"app","pinned":true,"created":now()-52*DAY}));
        a.sync()?;
        b.sync()?;
        // Simulate a v1-queued unpin (pending.edits IS NULL) before local expiry while sync is off.
        b.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
        b.execute_sql("UPDATE pending SET edits=NULL WHERE id=?", [&id]);
        b.execute_sql(
            "UPDATE clips SET grace=? WHERE id=?",
            params![now() - 1, id],
        );
        b.store(|s| s.maintain(&json!({"syncEnabled":false})))?;

        assert!(!b.has(&id));
        assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 1);
        b.execute_sql("UPDATE versions SET content=NULL", []);
        if concurrent {
            a.native("edit", json!({"id":id,"pinned":true,"label":"New"}))?;
            a.sync()?;
        }
        b.sync()?;
        a.sync()?;
        assert_eq!(relay.row(&id).unwrap().keep, concurrent);
        assert_eq!(a.query::<bool>("SELECT pinned FROM clips"), concurrent);
        assert_eq!(b.query::<i64>("SELECT count(*) FROM pending"), 0);
    }
    Ok(())
}

#[test]
fn stuck_conflicts_back_off_and_allow_overdue_clear() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let ids = (0..UPLOADS)
        .map(|i| a.capture(text(&format!("stuck {i}"))))
        .collect::<Vec<_>>();
    a.sync()?;
    for id in &ids {
        a.native("edit", json!({"id":id,"pinned":true,"label":""}))?;
        // Force permanent version conflict (expected mismatch that never resolves).
        a.execute_sql(
            "UPDATE versions SET nonce=? WHERE id=?",
            params![Uuid::new_v4().to_string(), id],
        );
        a.execute_sql("UPDATE pending SET conflicts=3 WHERE id=?", [id]);
    }
    // Set an old overdueSince while relay currently reports none.
    a.store(|s| s.put_setting("overdueSince", "12345"))?;
    // Every upload of the first call fits its budget.
    a.budget.set(Duration::from_secs(60));
    for attempt in 0..3 {
        let before = relay.routes("/v2/push");
        let res = a.sync_once()?;

        assert_eq!(
            relay.routes("/v2/push") - before,
            if attempt == 0 { UPLOADS } else { 0 }
        );
        assert_eq!(res["more"], false);
        assert!(codes(&res).contains(&"conflict".to_string()));
        assert!(!codes(&res).contains(&"archive_overdue".to_string()));
    }
    Ok(())
}

#[test]
fn lost_object_repairs_only_from_an_already_applied_version() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let image = photo(&"frame ".repeat(7500));
    let id = a.capture(image.clone());
    a.sync()?;
    let key = relay.row(&id).unwrap().object.unwrap();
    // R2 loses the object; suppose A upgraded from v1 (content=NULL) or had a rescan after 410.
    relay.state.borrow_mut().objects.remove(&key);
    a.execute_sql("UPDATE versions SET content=NULL WHERE id=?", [&id]);
    a.store(|s| s.rescan())?;
    a.sync()?;
    assert_eq!(
        a.query::<i64>("SELECT count(*) FROM unapplied WHERE reason='missing_blob'"),
        0
    );
    // A still has the intact local clip and attachment, and edits it to trigger repair.
    a.native("edit", json!({"id":id,"pinned":true,"label":"Keep"}))?;
    a.sync()?;

    assert_eq!(a.query::<i64>("SELECT count(*) FROM pending"), 0);
    assert!(relay.row(&id).unwrap().keep);
    let b = Node::joined(&relay, &a, "Peer");
    b.sync()?;
    assert_eq!(b.store.borrow().full(&id)?["data"], image["data"]);
    // No repair from a different local version, even after another rescan.
    let mut state = relay.state.borrow_mut();
    let row = state.history.get_mut(&id).unwrap();
    row.nonce = Uuid::new_v4().to_string();
    let lost = row.object.clone().unwrap();
    state.objects.remove(&lost);
    drop(state);
    for _ in 0..2 {
        a.store(|s| s.rescan())?;
        assert_eq!(a.sync()?["quarantined"], 1);
    }
    a.native("edit", json!({"id":id,"pinned":false,"label":""}))?;
    a.sync()?;
    assert!(relay.row(&id).unwrap().keep);
    Ok(())
}

#[test]
fn rejected_policy_write_adopts_only_the_authenticated_winner() -> Result<()> {
    for forged in [false, true] {
        let relay = Relay::new();
        let a = Node::first(&relay, "Desk");
        a.sync()?;
        let nonce = Uuid::new_v4().to_string();
        let at = now() + 100;
        let mac = policy_mac(&a.root(), if forged { 1 } else { 0 }, at, &nonce);
        relay.state.borrow_mut().policy = Some(json!({"days":0,"at":at,"nonce":nonce,"mac":mac}));
        a.native("retention", json!({"days":1}))?;
        let result = a.sync_once();
        if forged {
            assert!(result.is_err());
            assert_eq!(a.store.borrow().days()?, 1);
            assert!(a.store.borrow().setting("policyDirty")?.is_some());
        } else {
            result?;
            assert_eq!(a.store.borrow().days()?, 0);
            assert_eq!(relay.state.borrow().days(), Some(0));
            assert!(a.store.borrow().setting("policyDirty")?.is_none());
        }
    }
    Ok(())
}

#[test]
fn receipt_repair_defers_while_storage_is_being_copied() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    let archive = a.dir.path().join("archive");
    a.store(|s| s.paths(&json!({"blobs":s.blobs,"archive":archive})))?;
    let id = a.capture(text("needs repair"));
    a.sync()?;
    a.store(|s| s.maintain(&json!({"syncEnabled":true})))?;
    let file = archive.join(format!("{id}.clip"));
    std::fs::write(&file, b"damaged")?;
    // The move has just copied this version. Until the switch commits,
    // repairing the source would leave the copy and digest out of sync.
    let work = a.store.borrow().file_work.clone();
    let copying = work.lock().unwrap();
    a.sync()?;
    assert!(std::fs::read(&file)? == b"damaged");
    assert!(!relay.row(&id).unwrap().preserved);
    assert_eq!(a.query::<i64>("SELECT receipt_after FROM archives"), 0);
    drop(copying);
    a.sync()?;
    assert!(relay.row(&id).unwrap().preserved);
    assert_ne!(std::fs::read(file)?, b"damaged");
    Ok(())
}

#[test]
fn retry_rekeys_are_bounded_and_back_off_individually() -> Result<()> {
    let relay = Relay::new();
    let a = Node::first(&relay, "Desk");
    a.sync()?;
    for n in 0..=UPLOADS {
        let mut item = photo(&format!("piece {n}"));
        let id = a.capture(item.clone());
        item["private"] = json!(true);
        a.native("capture", item)?;
        a.native("declassify", json!({"id":id}))?;
        std::fs::rename(a.store.borrow().blobs.join(&id), a.dir.path().join(&id))?;
    }
    let (batch, more) = a.store.borrow().reborn(false)?;
    assert!(more);
    assert_eq!(batch.len(), UPLOADS);
    for id in &batch {
        a.store(|s| s.try_rebirth(id))?;
    }
    let (remaining, more) = a.store.borrow().reborn(true)?;
    assert!(!more);
    assert_eq!(remaining.len(), 1);
    assert!(!batch.contains(&remaining[0]));
    let start = now();
    a.execute_sql("UPDATE withdrawals SET retry_at=1", []);
    a.store(|s| s.try_rebirth(&batch[0]))?;
    assert!(a.query::<i64>("SELECT max(retry_at) FROM withdrawals") >= start + 120);
    Ok(())
}

#[test]
fn storage_drain_defers_a_file_larger_than_the_remaining_budget() -> Result<()> {
    let a = Node::first(&Relay::new(), "Desk");
    let blobs = a.store.borrow().blobs.clone();
    let away = a.dir.path().join("unplugged");
    std::fs::rename(&blobs, &away)?;
    let mut ids = Vec::new();
    for size in [1536, 2560] {
        let q = json!({"kind":"png","source":"app"});
        let capture = a.store(|s| s.capture_bytes(&q, Origin::Native, &vec![1; size * 1024]))?;
        ids.push(req(&capture, "id")?.to_owned());
    }
    std::fs::rename(away, &blobs)?;
    let maintain = || a.store(|s| s.maintain(&json!({"syncEnabled":false})));
    assert_eq!(maintain()?["more"], true);
    assert!(blobs.join(&ids[0]).exists() && !blobs.join(&ids[1]).exists());
    maintain()?;
    assert!(blobs.join(&ids[1]).exists());
    Ok(())
}
