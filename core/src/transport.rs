//! Blocking transport for encrypted envelopes. Run on the sync thread only.
//! Failures carry stable codes. Messages never contain response bodies, URLs
//! or credentials.
use crate::coded;
use anyhow::{Result, ensure};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::sync::Mutex;
use std::time::{Duration, Instant};
use ureq::{Agent, http::Uri};
use zeroize::Zeroizing;

const INLINE: usize = 32 * 1024;
const MAX_BLOB: usize = 48 * 1024 * 1024;
const JSON_LIMIT: usize = 1024 * 1024;
/// Transfers may average this slowly. The relay's upload lease is longer
/// than any request budget derived from it.
const MIN_RATE: u64 = 32 * 1024;
const BASE_BUDGET: u64 = 60;
const STALL: Duration = Duration::from_secs(30);
const DEFAULT_RETRY: u64 = 30;
/// A shell may persist this delay as a deadline, including for revocation.
const MAX_RETRY: u64 = 3600;

/// Whole-request time limit: a fixed allowance plus the transfer at MIN_RATE.
fn budget(bytes: usize) -> Duration {
    Duration::from_secs(BASE_BUDGET + bytes as u64 / MIN_RATE)
}

pub(crate) enum Method {
    Post,
    Put,
}

pub(crate) struct Request<'a> {
    pub method: Method,
    pub url: String,
    pub headers: Vec<(&'static str, &'a str)>,
    pub body: &'a [u8],
    pub limit: usize,
    pub budget: Duration,
}

pub(crate) struct Reply {
    pub status: u16,
    pub retry_after: Option<u64>,
    pub body: Vec<u8>,
}

/// One HTTP exchange. Errors are transport failures only; every status,
/// including errors, arrives as a reply.
pub(crate) trait Http {
    fn send(&self, request: Request<'_>) -> Result<Reply>;
}

pub(crate) struct Ureq(Agent);

/// Paces this process's requests below the relay's limit of 120 a minute per
/// device and per source address: a burst, then a steady rate that leaves
/// room for other devices behind the same address.
struct Pace {
    /// Requests that may start now. Negative while requests wait their turn.
    tokens: f64,
    at: Option<Instant>,
}

static PACE: Mutex<Pace> = Mutex::new(Pace {
    tokens: Pace::BURST,
    at: None,
});

impl Pace {
    const BURST: f64 = 20.0;
    const PER_SECOND: f64 = 1.5;

    /// Reserves the next turn and says how long to wait for it.
    fn reserve(&mut self, now: Instant) -> Duration {
        if let Some(at) = self.at {
            let refill = now.duration_since(at).as_secs_f64() * Self::PER_SECOND;
            self.tokens = (self.tokens + refill).min(Self::BURST);
        }
        self.at = Some(now);
        self.tokens -= 1.0;
        Duration::from_secs_f64((-self.tokens).max(0.0) / Self::PER_SECOND)
    }
}

fn wait_turn() {
    // The lock guards only the pace, which a panic cannot leave invalid.
    let wait = PACE
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .reserve(Instant::now());
    std::thread::sleep(wait);
}

impl Ureq {
    pub fn new() -> Self {
        Self(
            Agent::config_builder()
                .https_only(true)
                .max_redirects(0)
                .http_status_as_error(false)
                .timeout_resolve(Some(Duration::from_secs(10)))
                .timeout_connect(Some(Duration::from_secs(10)))
                .timeout_recv_response(Some(Duration::from_secs(60)))
                .timeout_per_read(Some(STALL))
                .timeout_per_write(Some(STALL))
                .build()
                .into(),
        )
    }
}

fn unreachable(error: ureq::Error) -> anyhow::Error {
    match error {
        ureq::Error::Timeout(_) | ureq::Error::BodyStalled => {
            coded("offline", "The sync relay did not respond in time.")
        }
        ureq::Error::Io(_) | ureq::Error::ConnectionFailed | ureq::Error::HostNotFound => {
            coded("offline", "Could not reach the sync relay.")
        }
        ureq::Error::BodyExceedsLimit(_) => coded("error", "The sync relay sent too much data."),
        _ => coded("error", "The sync connection failed."),
    }
}

impl Http for Ureq {
    fn send(&self, request: Request<'_>) -> Result<Reply> {
        wait_turn();
        let mut builder = match request.method {
            Method::Post => self.0.post(&request.url),
            Method::Put => self.0.put(&request.url),
        };
        for (name, value) in request.headers {
            builder = builder.header(name, value);
        }
        let response = builder
            .config()
            .timeout_global(Some(request.budget))
            .build()
            .send(request.body)
            .map_err(unreachable)?;
        let status = response.status().as_u16();
        let retry_after = response
            .headers()
            .get("Retry-After")
            .and_then(|value| value.to_str().ok())
            .and_then(|value| value.trim().parse().ok());
        let body = response
            .into_body()
            .with_config()
            .limit(request.limit as u64)
            .read_to_vec()
            .map_err(unreachable)?;
        Ok(Reply {
            status,
            retry_after,
            body,
        })
    }
}

/// The relay asked to slow down. Attached under a `rate_limited` failure so
/// sync can stop softly and report the server's delay.
#[derive(Debug)]
pub(crate) struct Throttled(pub u64);

impl std::fmt::Display for Throttled {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "The sync relay asked to retry in {} seconds.", self.0)
    }
}

/// Map a reply that the route did not handle itself.
fn checked(reply: Reply) -> Result<Vec<u8>> {
    match reply.status {
        200..=299 => Ok(reply.body),
        401 | 403 => Err(coded(
            "unauthorized",
            "This device is no longer authorized to sync. It may have been revoked.",
        )),
        429 => Err(
            coded("rate_limited", "The sync relay asked to slow down.").context(Throttled(
                reply
                    .retry_after
                    .unwrap_or(DEFAULT_RETRY)
                    .clamp(1, MAX_RETRY),
            )),
        ),
        500..=599 => Err(coded(
            "offline",
            format!("The sync relay is unavailable (HTTP {}).", reply.status),
        )),
        status => Err(coded(
            "error",
            format!("The sync relay rejected the request (HTTP {status})."),
        )),
    }
}

fn invalid_response() -> anyhow::Error {
    coded("error", "The sync relay sent an invalid response.")
}

/// Accept any UUID spelling and return the canonical lower-case form.
pub(crate) fn check_uuid(value: &str) -> Result<String> {
    uuid::Uuid::parse_str(value)
        .ok()
        .filter(|_| value.len() == 36)
        .map(|id| id.to_string())
        .ok_or_else(|| coded("invalid", "Invalid sync identifier."))
}

/// Standard padded Base64 of exactly 32 bytes.
pub(crate) fn check_key(value: &str) -> Result<()> {
    ensure!(
        value.len() == 44
            && STANDARD
                .decode(value)
                .is_ok_and(|bytes| Zeroizing::new(bytes).len() == 32),
        coded("invalid", "Invalid sync credential.")
    );
    Ok(())
}

fn endpoint(url: &str, upload: bool) -> Result<Uri> {
    let uri: Uri = url
        .parse()
        .map_err(|_| coded("invalid", "Invalid sync URL."))?;
    ensure!(
        uri.scheme_str() == Some("https")
            && uri.authority().is_some_and(|v| !v.as_str().contains('@'))
            && !url.contains(['#', '\\'])
            && if upload {
                uri.host()
                    .is_some_and(|host| host.ends_with(".r2.cloudflarestorage.com"))
                    && uri.port().is_none()
            } else {
                uri.path() == "/" && uri.query().is_none()
            },
        coded(
            "invalid",
            "Expected an HTTPS sync origin or a signed R2 upload URL."
        )
    );
    Ok(uri)
}

pub(crate) struct Page {
    pub changes: Vec<Change>,
    pub cursor: i64,
    /// The newest cursor the relay issued, retired ones included. None from
    /// a relay without newest-first gaps.
    pub head: Option<i64>,
    /// Where a gap continues after this page: the position of its last row.
    pub last: Option<Position>,
    pub reset: bool,
    /// The relay database was restored: rescan and republish what it lost.
    pub restore: bool,
    pub epoch: String,
    pub server_time: i64,
    pub overdue_since: Option<i64>,
    pub policy: Option<Policy>,
    pub keycheck: Option<String>,
}

/// Where a row stands in a gap: its rank, then its cursor, both descending.
/// A live version ranks by its capture day. A live protocol v1 version has
/// none and ranks `UNDATED`, after every dated one. Tombstones and signed
/// deletions rank `ENDED` and come last, in stream order: their position holds
/// the negated cursor, so an expiry precedes that of a replacement made from
/// it. Capture days are never negative, so neither rank is a day.
pub(crate) type Position = (i64, i64);
pub(crate) const UNDATED: i64 = -1;
pub(crate) const ENDED: i64 = -2;

/// Changes a device far behind fills newest capture day first: cursors
/// after its own, up to `top`, positioned below `before`.
#[derive(Serialize, Deserialize, Clone, Copy, PartialEq, Debug)]
pub(crate) struct Gap {
    pub top: i64,
    pub before: Option<Position>,
}

/// The account retention policy as a device set it, with its root-keyed MAC.
/// `at` orders policies, so a relay cannot hand back an older one.
#[derive(Deserialize, Clone, PartialEq, Debug)]
pub(crate) struct Policy {
    pub days: i64,
    pub at: i64,
    pub nonce: String,
    pub mac: String,
}

/// What the relay needs to expire a version under the account policy, bound
/// to the ciphertext. Protocol v1 versions carried a fixed expiry instead.
#[derive(Clone, Copy, PartialEq, Debug, Deserialize, serde::Serialize)]
pub(crate) enum Retention {
    V1 {
        expires: i64,
    },
    /// Pinned or labelled; capture date and end of an unpin grace period,
    /// each rounded up to a day.
    V2 {
        keep: bool,
        anchor: i64,
        grace: i64,
    },
}

pub(crate) struct Change {
    pub cursor: i64,
    pub id: String,
    pub nonce: String,
    pub retention: Retention,
    pub payload: Payload,
    pub metadata: Option<Vec<u8>>,
}

pub(crate) enum Payload {
    Data(Vec<u8>),
    /// An attachment-sized envelope, fetched separately with `blob`.
    Blob(Option<usize>),
    /// The relay expired the item. Unsigned: it only allows local expiry.
    Expired,
    /// A signed manual deletion with its keyed proof.
    Deleted(String),
    /// The relay lost the attachment (or it has the wrong size).
    Lost,
    /// This object's transfer failed after the relay supplied its identity.
    TransferFailed,
    /// The version changed between the page and the attachment download.
    /// The newer version follows later in the stream.
    Superseded,
    /// The relay sent a record that cannot be decoded. Set aside on its own.
    Malformed,
}

pub(crate) enum Body<'a> {
    Full(&'a [u8]),
    Metadata(&'a [u8]),
    Delete(&'a str),
}

pub(crate) enum Push {
    /// Object was lost. Repair it from local storage with the same CAS.
    MissingContent,
    Accepted,
    /// This operation was committed earlier, and the relay's current version
    /// (this nonce) has replaced it since.
    Superseded(String),
    /// The ID is dead on the relay (expired or retired).
    Rejected,
    /// Another version or a signed delete came first. Pull, then retry.
    Conflict,
}

pub(crate) struct Device {
    pub id: String,
    pub label: Option<String>,
    pub created: i64,
    pub last_seen: i64,
}

#[derive(Deserialize)]
struct WirePage {
    changes: Vec<WireChange>,
    cursor: i64,
    reset: bool,
    restore: bool,
    epoch: String,
    #[serde(rename = "serverTime")]
    server_time: i64,
    #[serde(rename = "overdueSince", deserialize_with = "Option::deserialize")]
    overdue_since: Option<i64>,
    policy: Option<Policy>,
    keycheck: Option<String>,
    head: Option<i64>,
}

#[derive(Deserialize)]
struct WireChange {
    cursor: i64,
    id: String,
    nonce: String,
    expires: i64,
    keep: bool,
    anchor: Option<i64>,
    grace: i64,
    deleted: bool,
    expired: bool,
    proof: Option<String>,
    blob: bool,
    cipher: Option<String>,
    metadata: Option<String>,
    size: Option<usize>,
}

impl WireChange {
    fn position(&self) -> Position {
        match self.anchor {
            _ if self.deleted => (ENDED, -self.cursor),
            Some(anchor) => (anchor, self.cursor),
            None => (UNDATED, self.cursor),
        }
    }
}

/// One record. Its identity must be valid to set it aside; anything else
/// wrong with it is a property of that record alone.
fn change(row: WireChange) -> Result<Change> {
    let id = check_uuid(&row.id)?;
    let nonce = check_uuid(&row.nonce)?;
    ensure!(id == row.id && nonce == row.nonce, invalid_response());
    let retention = match row.anchor {
        Some(anchor) => Retention::V2 {
            keep: row.keep,
            anchor,
            grace: row.grace,
        },
        None => Retention::V1 {
            expires: row.expires,
        },
    };
    let metadata = row.metadata.as_ref().and_then(|encoded| {
        (encoded.len() <= 2048 && !row.deleted && row.anchor.is_some())
            .then(|| STANDARD.decode(encoded).ok())
            .flatten()
    });
    let consistent = row.metadata.is_some() == metadata.is_some()
        && row.expires >= 0
        && (!row.expired || row.deleted)
        && row.proof.is_some() == (row.deleted && !row.expired);
    let payload = match (consistent, row.deleted, row.blob, row.cipher) {
        (false, ..) => Payload::Malformed,
        (true, true, false, None) => match row.proof {
            Some(proof) => Payload::Deleted(proof),
            None => Payload::Expired,
        },
        (true, false, true, None) => Payload::Blob(row.size),
        (true, false, false, Some(data)) => match STANDARD.decode(data) {
            Ok(bytes) if (1..=INLINE).contains(&bytes.len()) => Payload::Data(bytes),
            _ => Payload::Malformed,
        },
        _ => Payload::Malformed,
    };
    Ok(Change {
        cursor: row.cursor,
        metadata,
        id,
        nonce,
        retention,
        payload,
    })
}

pub(crate) struct Client {
    http: Box<dyn Http>,
    url: String,
    credential: Option<(Zeroizing<String>, String)>,
}

impl Client {
    pub fn new(url: &str, token: &str, device: &str, http: Box<dyn Http>) -> Result<Self> {
        let mut client = Self::anonymous(url, http)?;
        check_key(token)?;
        client.credential = Some((
            Zeroizing::new(format!("Bearer {token}")),
            check_uuid(device)?,
        ));
        Ok(client)
    }

    /// Only for redeeming a pairing ticket.
    pub fn anonymous(url: &str, http: Box<dyn Http>) -> Result<Self> {
        endpoint(url, false)?;
        Ok(Self {
            http,
            url: url.trim_end_matches('/').into(),
            credential: None,
        })
    }

    fn post(&self, route: &str, body: &Value, limit: usize) -> Result<Reply> {
        let body = serde_json::to_vec(body)?;
        let mut headers = vec![("Content-Type", "application/json")];
        if let Some((auth, device)) = &self.credential {
            headers.push(("Authorization", auth.as_str()));
            headers.push(("X-Device", device.as_str()));
        }
        self.http.send(Request {
            method: Method::Post,
            url: format!("{}/v2/{route}", self.url),
            headers,
            body: &body,
            limit,
            budget: budget(JSON_LIMIT.max(limit)),
        })
    }

    fn json<T: serde::de::DeserializeOwned>(&self, route: &str, body: Value) -> Result<T> {
        let bytes = checked(self.post(route, &body, JSON_LIMIT)?)?;
        serde_json::from_slice(&bytes).map_err(|_| invalid_response())
    }

    fn empty(&self, route: &str, body: Value) -> Result<()> {
        checked(self.post(route, &body, JSON_LIMIT)?)?;
        Ok(())
    }

    /// Upload a full version, authenticated edit or signed deletion.
    /// `retention` is `(keep, anchor, grace)`; a deletion has none.
    pub fn push(
        &self,
        id: &str,
        nonce: &str,
        body: Body<'_>,
        retention: (bool, i64, i64),
        expected: Option<&str>,
    ) -> Result<Push> {
        let proof = if let Body::Delete(proof) = body {
            Some(proof)
        } else {
            None
        };
        let (keep, anchor, grace) = retention;
        let nonce = check_uuid(nonce)?;
        let mut payload = json!({
            "id":check_uuid(id)?,"nonce":nonce,"keep":keep,"anchor":anchor,"grace":grace,
            "deleted":proof.is_some(),"proof":proof,
            "expected":expected.map(check_uuid).transpose()?,
        });
        if let Body::Metadata(bytes) = body {
            let metadata = STANDARD.encode(bytes);
            ensure!(
                metadata.len() <= 2048,
                coded("too_large", "Encrypted metadata exceeds the relay limit.")
            );
            payload["metadata"] = json!(metadata);
        }
        if let Body::Full(bytes) = body {
            ensure!(
                (1..=MAX_BLOB).contains(&bytes.len()),
                coded("too_large", "The encrypted clip is too large to sync.")
            );
            if bytes.len() <= INLINE {
                payload["cipher"] = json!(STANDARD.encode(bytes));
            } else {
                #[derive(Deserialize)]
                struct Upload {
                    url: Option<String>,
                    key: String,
                }
                let upload: Upload =
                    self.json("upload", json!({"nonce":nonce,"size":bytes.len()}))?;
                let key = check_uuid(&upload.key)?;
                let (url, headers) = match &upload.url {
                    Some(url) => {
                        endpoint(url, true)?;
                        (url.clone(), vec![("If-None-Match", "*")])
                    }
                    None => {
                        let (auth, device) = self.credential.as_ref().ok_or_else(|| {
                            coded("unauthorized", "This device has no sync credential.")
                        })?;
                        (
                            format!("{}/v2/stream", self.url),
                            vec![
                                ("Authorization", auth.as_str()),
                                ("X-Device", device.as_str()),
                                ("X-Object", key.as_str()),
                            ],
                        )
                    }
                };
                let reply = self.http.send(Request {
                    method: Method::Put,
                    url,
                    headers,
                    body: bytes,
                    limit: JSON_LIMIT,
                    budget: budget(bytes.len()),
                })?;
                // The lease ran out or the object exists: reserve again later.
                if upload.url.is_none() && reply.status == 409 {
                    return Ok(Push::Conflict);
                }
                checked(reply)?;
                payload["key"] = json!(key);
            }
        }
        let reply = self.post("push", &payload, JSON_LIMIT)?;
        if reply.status == 410 && matches!(body, Body::Metadata(_)) {
            return Ok(Push::MissingContent);
        }
        if reply.status == 409 {
            return Ok(Push::Conflict);
        }
        #[derive(Deserialize)]
        struct Outcome {
            accepted: bool,
            current: Option<String>,
        }
        let outcome: Outcome =
            serde_json::from_slice(&checked(reply)?).map_err(|_| invalid_response())?;
        Ok(match outcome.current {
            _ if !outcome.accepted => Push::Rejected,
            Some(current) if current != nonce => Push::Superseded(check_uuid(&current)?),
            _ => Push::Accepted,
        })
    }

    /// One page of the stream after `cursor`, or of the gap below it.
    pub fn pull(&self, cursor: i64, gap: Option<&Gap>) -> Result<Page> {
        let mut body = json!({"cursor":cursor});
        if let Some(gap) = gap {
            body["top"] = json!(gap.top);
            body["before"] = json!(gap.before);
        }
        let reply = self.post("pull", &body, JSON_LIMIT)?;
        // A Worker without protocol v2 has no such route.
        ensure!(
            reply.status != 404,
            coded(
                "worker_outdated",
                "The sync Worker must be updated before this version of Draupnir can sync.",
            )
        );
        let wire: WirePage =
            serde_json::from_slice(&checked(reply)?).map_err(|_| invalid_response())?;
        ensure!(
            wire.changes.len() <= 16
                && (!wire.reset || (wire.changes.is_empty() && wire.cursor == 0)),
            invalid_response()
        );
        let floor = cursor.saturating_abs();
        let mut last = None;
        match gap {
            // A relay without gaps ignored the gap and answered with the
            // stream after `cursor`.
            Some(gap) if wire.head.is_some() => {
                ensure!(wire.reset || wire.cursor == cursor, invalid_response());
                let mut previous = gap.before.unwrap_or((i64::MAX, i64::MAX));
                for row in &wire.changes {
                    let position = row.position();
                    ensure!(
                        row.cursor > floor && row.cursor <= gap.top && position < previous,
                        invalid_response()
                    );
                    previous = position;
                    last = Some(position);
                }
            }
            _ => {
                let mut previous = floor;
                for row in &wire.changes {
                    ensure!(row.cursor > previous, invalid_response());
                    previous = row.cursor;
                }
                ensure!(
                    wire.reset
                        || if wire.changes.is_empty() {
                            wire.cursor >= previous
                        } else {
                            wire.cursor.saturating_abs() == previous
                        },
                    invalid_response()
                );
            }
        }
        Ok(Page {
            changes: wire
                .changes
                .into_iter()
                .map(change)
                .collect::<Result<_>>()?,
            cursor: wire.cursor,
            head: wire.head,
            last,
            reset: wire.reset,
            restore: wire.restore,
            epoch: wire.epoch,
            server_time: wire.server_time,
            overdue_since: wire.overdue_since,
            policy: wire.policy,
            keycheck: wire.keycheck,
        })
    }

    /// Fetch one version again while it is still current.
    pub fn record(&self, id: &str, nonce: &str) -> Result<Option<Change>> {
        #[derive(Deserialize)]
        struct Record {
            change: Option<WireChange>,
        }
        let record: Record = self.json("record", json!({"id":id,"nonce":nonce}))?;
        record
            .change
            .filter(|row| row.id == id && row.nonce == nonce)
            .map(change)
            .transpose()
    }

    /// Download the attachment-sized envelope of one version.
    pub fn blob(&self, id: &str, nonce: &str, size: Option<usize>) -> Result<Payload> {
        let expected = size.unwrap_or(MAX_BLOB);
        if !(INLINE + 1..=MAX_BLOB).contains(&expected) {
            return Ok(Payload::TransferFailed);
        }
        // Only defer errors from this bounded object transfer. HTTP status
        // failures, including revoked access, throttling and service outages,
        // are classified below and still stop the pass.
        let reply = match self.post("blob", &json!({"id":id,"nonce":nonce}), expected) {
            Ok(reply) => reply,
            Err(error)
                if matches!(
                    error.downcast_ref::<crate::Coded>().map(|c| c.code),
                    Some("offline" | "error")
                ) =>
            {
                return Ok(Payload::TransferFailed);
            }
            Err(error) => return Err(error),
        };
        Ok(match reply.status {
            409 => Payload::Superseded,
            410 => Payload::Lost,
            _ => {
                let bytes = checked(reply)?;
                if bytes.len() <= INLINE || size.is_some_and(|size| size != bytes.len()) {
                    Payload::Lost
                } else {
                    Payload::Data(bytes)
                }
            }
        })
    }

    pub fn receipts(&self, items: &[(String, String)]) -> Result<()> {
        let items = items
            .iter()
            .map(|(id, nonce)| json!({"id":id,"nonce":nonce}))
            .collect::<Vec<_>>();
        self.empty("receipt", json!({"items":items}))
    }

    pub fn policy(&self, policy: &Policy) -> Result<Option<Policy>> {
        let reply = self.post(
            "policy",
            &json!({"days":policy.days,"at":policy.at,"nonce":policy.nonce,"mac":policy.mac}),
            JSON_LIMIT,
        )?;
        if reply.status == 409 {
            return serde_json::from_slice(&reply.body)
                .map(Some)
                .map_err(|_| invalid_response());
        }
        checked(reply)?;
        Ok(None)
    }

    /// Store the account key check unless one exists. Returns the stored one.
    pub fn keycheck(&self, check: &str) -> Result<String> {
        #[derive(Deserialize)]
        struct Stored {
            check: String,
        }
        let stored: Stored = self.json("keycheck", json!({"check":check}))?;
        Ok(stored.check)
    }

    pub fn label(&self, label: &str) -> Result<()> {
        self.empty("label", json!({"label":label}))
    }

    pub fn devices(&self) -> Result<Vec<Device>> {
        #[derive(Deserialize)]
        struct Row {
            id: String,
            label: Option<String>,
            created: i64,
            #[serde(rename = "lastSeen")]
            last_seen: i64,
        }
        #[derive(Deserialize)]
        struct Devices {
            devices: Vec<Row>,
        }
        let list: Devices = self.json("devices", json!({}))?;
        list.devices
            .into_iter()
            .map(|row| {
                Ok(Device {
                    id: check_uuid(&row.id)?,
                    label: row.label,
                    created: row.created,
                    last_seen: row.last_seen,
                })
            })
            .collect()
    }

    pub fn revoke(&self, device: &str) -> Result<()> {
        let reply = self.post("revoke", &json!({"device":device}), JSON_LIMIT)?;
        ensure!(
            reply.status != 404,
            coded("not_found", "That device is not registered.")
        );
        checked(reply)?;
        Ok(())
    }

    /// Register a one-time pairing ticket and return its expiry.
    pub fn ticket(&self, digest: &str, check: &str) -> Result<i64> {
        let reply = self.post(
            "ticket",
            &json!({"digest":digest,"check":check}),
            JSON_LIMIT,
        )?;
        ensure!(
            reply.status != 409,
            coded(
                "rate_limited",
                "Too many unused pairing codes. Use one or wait 10 minutes."
            )
        );
        #[derive(Deserialize)]
        struct Ticket {
            expires: i64,
        }
        let ticket: Ticket =
            serde_json::from_slice(&checked(reply)?).map_err(|_| invalid_response())?;
        Ok(ticket.expires)
    }

    pub fn join(
        &self,
        ticket: &str,
        check: &str,
        device: &str,
        digest: &str,
        label: &str,
    ) -> Result<()> {
        let reply = self.post(
            "join",
            &json!({"ticket":ticket,"check":check,"device":device,"digest":digest,"label":label}),
            JSON_LIMIT,
        )?;
        ensure!(
            reply.status != 403,
            coded(
                "invalid_pairing",
                "This pairing code is wrong, expired or already used."
            )
        );
        checked(reply)?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn requests_burst_then_keep_below_the_relay_limit() {
        let mut pace = Pace {
            tokens: Pace::BURST,
            at: None,
        };
        let start = Instant::now();
        for _ in 0..20 {
            assert_eq!(pace.reserve(start), Duration::ZERO);
        }
        // Turns are reserved in order while the burst is spent.
        let waits = (0..3).map(|_| pace.reserve(start)).collect::<Vec<_>>();
        assert!(waits.windows(2).all(|w| w[0] < w[1]) && waits[0] > Duration::ZERO);
        // Over any minute, the burst plus the steady rate stays below 120.
        let mut pace = Pace {
            tokens: Pace::BURST,
            at: None,
        };
        let mut at = Duration::ZERO;
        let mut started = 0;
        while at < Duration::from_secs(60) {
            at += pace.reserve(start + at);
            if at < Duration::from_secs(60) {
                started += 1;
            }
        }
        assert!((100..120).contains(&started), "{started}");
        // Idle time refills the burst, never beyond it.
        assert_eq!(
            pace.reserve(start + Duration::from_secs(3600)),
            Duration::ZERO
        );
        assert_eq!(pace.tokens, Pace::BURST - 1.0);
    }
    #[test]
    fn restrict_destinations_and_device_identity() {
        let token = STANDARD.encode(rand::random::<[u8; 32]>());
        let device = uuid::Uuid::new_v4().to_string();
        let base = "https://sync.example.org";
        let client = |url: &str, token: &str, device: &str| {
            Client::new(url, token, device, Box::new(Ureq::new()))
        };
        assert!(client(base, &token, &device).is_ok());
        assert!(client(base, "", &device).is_err());
        assert!(client(base, &token, "device name").is_err());
        for url in [
            "http://localhost",
            "https://user@example.org",
            "https://example.org/path",
            "https://example.org?x=1",
            "https://example.org#fragment",
        ] {
            assert!(client(url, &token, &device).is_err(), "{url}");
        }
        assert!(endpoint("https://a.r2.cloudflarestorage.com/b/k?q=1", true).is_ok());
        assert!(endpoint("https://a.r2.cloudflarestorage.com.example.org/b", true).is_err());
        assert!(endpoint("https://a.r2.cloudflarestorage.com:8443/b", true).is_err());
    }

    #[test]
    fn identifiers_are_normalised_and_budgets_scale() -> Result<()> {
        let id = uuid::Uuid::new_v4().to_string();
        assert_eq!(check_uuid(&id.to_uppercase())?, id);
        assert!(check_uuid(&id.replace('-', "")).is_err());
        assert!(check_uuid(&format!("{{{id}}}")).is_err());
        assert_eq!(budget(0), Duration::from_secs(60));
        assert_eq!(budget(MAX_BLOB), Duration::from_secs(60 + 1536));
        Ok(())
    }
}
