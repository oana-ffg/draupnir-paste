//! Blocking transport for encrypted envelopes. Run on the sync thread only.
use anyhow::{Result, anyhow, ensure};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde::Deserialize;
use serde_json::{Value, json};
use std::time::Duration;
use ureq::{Agent, Body, http::Uri};
use zeroize::Zeroizing;

const INLINE: usize = 32 * 1024;
const MAX_BLOB: usize = 48 * 1024 * 1024;
const JSON_LIMIT: u64 = 1024 * 1024;

pub(crate) struct Client {
    agent: Agent,
    url: String,
    auth: Zeroizing<String>,
    device: String,
}

pub(crate) struct Page {
    pub changes: Vec<Change>,
    pub cursor: i64,
    pub reset: bool,
    pub overdue: bool,
}

pub(crate) struct Change {
    pub cursor: i64,
    pub id: String,
    pub nonce: String,
    pub expires: i64,
    pub expired: bool,
    pub proof: Option<String>,
    pub cipher: Option<Vec<u8>>,
}

#[derive(Deserialize)]
struct WirePage {
    changes: Vec<WireChange>,
    cursor: i64,
    reset: bool,
    overdue: bool,
}

#[derive(Deserialize)]
struct WireChange {
    cursor: i64,
    id: String,
    nonce: String,
    expires: i64,
    deleted: bool,
    expired: bool,
    proof: Option<String>,
    blob: bool,
    cipher: Option<String>,
}

fn check_uuid(value: &str) -> Result<()> {
    ensure!(
        uuid::Uuid::parse_str(value).is_ok_and(|id| id.to_string() == value),
        "invalid sync identifier"
    );
    Ok(())
}

fn check_token(token: &str) -> Result<()> {
    ensure!(
        token.len() == 44
            && STANDARD
                .decode(token)
                .is_ok_and(|bytes| Zeroizing::new(bytes).len() == 32),
        "invalid device credential"
    );
    Ok(())
}

fn endpoint(url: &str, upload: bool) -> Result<Uri> {
    let uri: Uri = url.parse().map_err(|_| anyhow!("invalid sync URL"))?;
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
        "expected HTTPS sync origin or signed R2 upload URL"
    );
    Ok(uri)
}

// Never forward HTTP error bodies, signed URLs or request headers to the UI.
fn successful(response: Result<ureq::http::Response<Body>, ureq::Error>) -> Result<Body> {
    let response = response.map_err(|error| match error {
        ureq::Error::StatusCode(code) => anyhow!("sync HTTP {code}"),
        ureq::Error::Timeout(_) => anyhow!("sync request timed out"),
        _ => anyhow!("sync connection failed"),
    })?;
    ensure!(
        response.status().is_success(),
        "sync HTTP {}",
        response.status().as_u16()
    );
    Ok(response.into_body())
}

impl Client {
    pub fn new(url: &str, token: &str, device: &str) -> Result<Self> {
        endpoint(url, false)?;
        check_token(token)?;
        check_uuid(device)?;
        let agent = Agent::config_builder()
            .https_only(true)
            .max_redirects(0)
            .timeout_connect(Some(Duration::from_secs(8)))
            .timeout_global(Some(Duration::from_secs(90)))
            .build()
            .into();
        Ok(Self {
            agent,
            url: url.trim_end_matches('/').into(),
            auth: Zeroizing::new(format!("Bearer {token}")),
            device: device.into(),
        })
    }

    fn post(&self, route: &str, body: Value) -> Result<Body> {
        successful(
            self.agent
                .post(format!("{}/v1/{route}", self.url))
                .header("Authorization", self.auth.as_str())
                .header("X-Device", &self.device)
                .send_json(body),
        )
    }

    fn json<T: serde::de::DeserializeOwned>(&self, route: &str, body: Value) -> Result<T> {
        self.post(route, body)?
            .with_config()
            .limit(JSON_LIMIT)
            .read_json()
            .map_err(|_| anyhow!("invalid sync response"))
    }

    pub fn push(
        &self,
        id: &str,
        nonce: &str,
        cipher: Option<&[u8]>,
        expires: i64,
        proof: Option<&str>,
        expected: Option<&str>,
    ) -> Result<bool> {
        check_uuid(id)?;
        check_uuid(nonce)?;
        ensure!(
            proof.is_some() == cipher.is_none(),
            "proof required only for manual deletion"
        );
        if let Some(version) = expected {
            check_uuid(version)?;
        }
        let mut payload = json!({
            "id":id,"nonce":nonce,"expires":expires,"deleted":cipher.is_none(),
            "proof":proof,"expected":expected,
        });
        if let Some(bytes) = cipher {
            ensure!(
                (1..=MAX_BLOB).contains(&bytes.len()),
                "invalid sync envelope size"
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
                check_uuid(&upload.key)?;
                let request = if let Some(url) = upload.url {
                    self.agent
                        .put(endpoint(&url, true)?)
                        .header("If-None-Match", "*")
                } else {
                    self.agent
                        .put(format!("{}/v1/stream", self.url))
                        .header("Authorization", self.auth.as_str())
                        .header("X-Device", &self.device)
                        .header("X-Object", &upload.key)
                };
                successful(request.send(bytes))?;
                payload["key"] = json!(upload.key);
            }
        }
        #[derive(Deserialize)]
        struct Accepted {
            accepted: bool,
        }
        Ok(self.json::<Accepted>("push", payload)?.accepted)
    }

    pub fn pull(&self, cursor: i64) -> Result<Page> {
        let wire: WirePage = self.json("pull", json!({"cursor":cursor}))?;
        ensure!(
            wire.changes.len() <= 16
                && (!wire.reset || (wire.changes.is_empty() && wire.cursor == 0)),
            "invalid sync page"
        );
        let mut previous = cursor.saturating_abs();
        let mut changes = Vec::new();
        for row in wire.changes {
            check_uuid(&row.id)?;
            check_uuid(&row.nonce)?;
            ensure!(
                row.cursor > previous && row.expires >= 0 && (!row.expired || row.deleted),
                "invalid sync metadata"
            );
            ensure!(
                row.proof.is_some() == (row.deleted && !row.expired),
                "invalid deletion proof"
            );
            previous = row.cursor;
            let cipher = match (row.deleted, row.blob, row.cipher) {
                (true, false, None) => None,
                (false, true, None) if changes.is_empty() => {
                    let bytes = self
                        .post("blob", json!({"id":row.id,"nonce":row.nonce}))?
                        .with_config()
                        .limit(MAX_BLOB as u64)
                        .read_to_vec()
                        .map_err(|_| anyhow!("sync blob unavailable or oversized"))?;
                    ensure!(bytes.len() > INLINE, "truncated sync blob");
                    Some(bytes)
                }
                (false, false, Some(data)) => {
                    let bytes = STANDARD
                        .decode(data)
                        .map_err(|_| anyhow!("invalid sync envelope"))?;
                    ensure!(
                        (1..=INLINE).contains(&bytes.len()),
                        "invalid sync envelope size"
                    );
                    Some(bytes)
                }
                _ => return Err(anyhow!("invalid sync operation")),
            };
            changes.push(Change {
                cursor: row.cursor,
                id: row.id,
                nonce: row.nonce,
                expires: row.expires,
                expired: row.expired,
                proof: row.proof,
                cipher,
            });
        }
        ensure!(
            wire.reset
                || if changes.is_empty() {
                    wire.cursor >= previous
                } else {
                    wire.cursor.saturating_abs() == previous
                },
            "invalid sync cursor"
        );
        Ok(Page {
            changes,
            cursor: wire.cursor,
            reset: wire.reset,
            overdue: wire.overdue,
        })
    }

    pub fn receipt(&self, id: &str, nonce: &str) -> Result<()> {
        self.post("receipt", json!({"id":id,"nonce":nonce}))?;
        Ok(())
    }

    pub fn pair(&self, device: &str, token: &str) -> Result<()> {
        check_uuid(device)?;
        check_token(token)?;
        self.post("pair", json!({"device":device,"token":token}))?;
        Ok(())
    }

    pub fn revoke(&self, device: &str) -> Result<()> {
        check_uuid(device)?;
        self.post("revoke", json!({"device":device}))?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn restrict_destinations_and_device_identity() {
        let token = STANDARD.encode(rand::random::<[u8; 32]>());
        let device = uuid::Uuid::new_v4().to_string();
        let base = "https://sync.example.org";
        assert!(Client::new(base, &token, &device).is_ok());
        assert!(Client::new(base, "", &device).is_err());
        assert!(Client::new(base, &token, "device name").is_err());
        for url in [
            "http://localhost",
            "https://user@example.org",
            "https://example.org/path",
            "https://example.org?x=1",
            "https://example.org#fragment",
        ] {
            assert!(Client::new(url, &token, &device).is_err(), "{url}");
        }
        assert!(endpoint("https://a.r2.cloudflarestorage.com/b/k?q=1", true).is_ok());
        assert!(endpoint("https://a.r2.cloudflarestorage.com.example.org/b", true).is_err());
        assert!(endpoint("https://a.r2.cloudflarestorage.com:8443/b", true).is_err());
    }
}
