use anyhow::{Context, Result, anyhow, ensure};
use clap::{Args, Parser, Subcommand};
use serde_json::{Value, json};
use std::io::{self, BufRead, BufReader, Read, Write};
use std::process::ExitCode;
use std::sync::{Arc, Condvar, Mutex, PoisonError};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use uuid::Uuid;

#[cfg(any(windows, test))]
mod pipe;
#[cfg(unix)]
mod unix;
#[cfg(windows)]
mod windows;

const MAX_FRAME: u64 = 1024 * 1024;
const MAX_TEXT: u64 = 64 * 1024;
/// Connection setup and the last instant at which the app may act.
const REQUEST_TIMEOUT: Duration = Duration::from_secs(5);
/// Mac: 2 s to ask + 1 s reading, 500 ms socket write and 1.5 s
/// for clipboard restoration, audit and scheduling after the deadline.
#[cfg(unix)]
const REPLY_GRACE: Duration = {
    const DELIVERY: Duration = Duration::from_secs(3);
    const WRITE: Duration = Duration::from_millis(500);
    const MARGIN: Duration = Duration::from_millis(1500);
    DELIVERY.saturating_add(WRITE).saturating_add(MARGIN)
};

/// Windows: 2 s delivery + 150 ms settle + 1 s close + 3 s restore
/// + 1 s pipe write, plus 2.85 s for audit and scheduling.
#[cfg(any(windows, test))]
const WINDOWS_REPLY_GRACE: Duration = {
    const DELIVERY: Duration = Duration::from_secs(2);
    const SETTLE: Duration = Duration::from_millis(150);
    const CLOSE: Duration = Duration::from_secs(1);
    const RESTORE: Duration = Duration::from_secs(3);
    const WRITE: Duration = Duration::from_secs(1);
    const MARGIN: Duration = Duration::from_millis(2850);
    DELIVERY
        .saturating_add(SETTLE)
        .saturating_add(CLOSE)
        .saturating_add(RESTORE)
        .saturating_add(WRITE)
        .saturating_add(MARGIN)
};
#[cfg(windows)]
const REPLY_GRACE: Duration = WINDOWS_REPLY_GRACE;

/// Exit statuses. Anything but `UNKNOWN` tells the agent what happened.
const NOT_DONE: u8 = 1;
const USAGE: u8 = 2;
/// EX_TEMPFAIL: the request may or may not have run.
const UNKNOWN: u8 = 75;

#[derive(Parser)]
#[command(
    version,
    about = "Local Draupnir Paste client. Send text via stdin, never in arguments."
)]
struct Cli {
    /// Required public agent name for the audit log and slot namespace
    #[arg(long, global = true)]
    agent: Option<String>,
    /// Retry a request whose outcome was unknown (exit 75) with its ID, so the
    /// app replays its reply instead of running it twice
    #[arg(long, global = true)]
    request_id: Option<Uuid>,
    #[command(subcommand)]
    command: Command,
}

#[derive(Subcommand)]
enum Command {
    /// Work with temporary, memory-only text (secrets are refused)
    #[command(subcommand)]
    Slot(Slot),
    /// Add ordinary text to the user's history (may sync; secrets are refused)
    Stage(Input),
    /// Report the foreground application and window ID
    Target,
    /// Attempt one guarded paste into this exact foreground window
    PasteOnce {
        #[arg(long)]
        target: String,
        #[command(flatten)]
        input: Input,
    },
    /// List recent local text previews and explicitly shared items
    History,
    /// Read one visible history item
    Get { id: String },
    /// Show read-only policy settings
    Config,
    /// Requires a temporary grant in the desktop app
    #[command(subcommand)]
    Archive(Archive),
}

#[derive(Args)]
struct Input {
    /// Read from this slot instead of stdin
    #[arg(long)]
    slot: Option<String>,
    #[arg(long)]
    purpose: String,
}

#[derive(Subcommand)]
enum Slot {
    /// Store stdin for 15 minutes (up to 64 KiB)
    Put {
        name: String,
        #[arg(long)]
        purpose: String,
    },
    /// Read one slot as JSON
    Get { name: String },
    /// Discard one slot
    Delete {
        name: String,
        #[arg(long)]
        purpose: String,
    },
}

#[derive(Subcommand)]
enum Archive {
    /// Search for the query on stdin
    Search,
    /// Restore a result to active history
    Restore {
        id: String,
        #[arg(long)]
        purpose: String,
    },
}

fn read_text(input: impl Read) -> Result<String> {
    let mut text = String::new();
    input.take(MAX_TEXT + 1).read_to_string(&mut text)?;
    ensure!(
        !text.is_empty() && text.len() as u64 <= MAX_TEXT,
        "expected 1–65536 bytes of UTF-8 on stdin"
    );
    Ok(text)
}

impl Cli {
    fn request(self, stdin: impl Read) -> Result<Value> {
        let agent = self.agent.context("provide --agent NAME")?;
        let mut q = match self.command {
            Command::Slot(Slot::Put { name, purpose }) => {
                json!({"op":"slot.put", "name":name, "purpose":purpose, "text":read_text(stdin)?})
            }
            Command::Slot(Slot::Get { name }) => json!({"op":"slot.get", "name":name}),
            Command::Slot(Slot::Delete { name, purpose }) => {
                json!({"op":"slot.delete", "name":name, "purpose":purpose})
            }
            Command::Stage(input) => input.request(json!({"op":"stage"}), stdin)?,
            Command::Target => json!({"op":"target"}),
            Command::PasteOnce { target, input } => {
                input.request(json!({"op":"paste-once", "target":target}), stdin)?
            }
            Command::History => json!({"op":"history"}),
            Command::Get { id } => json!({"op":"get", "id":id}),
            Command::Config => json!({"op":"config"}),
            Command::Archive(Archive::Search) => {
                json!({"op":"archive.search", "query":read_text(stdin)?})
            }
            Command::Archive(Archive::Restore { id, purpose }) => {
                json!({"op":"archive.restore", "id":id, "purpose":purpose})
            }
        };
        q["agent"] = json!(agent);
        q["requestId"] = json!(self.request_id.unwrap_or_else(Uuid::new_v4).to_string());
        Ok(q)
    }
}

impl Input {
    fn request(self, mut q: Value, stdin: impl Read) -> Result<Value> {
        q["purpose"] = json!(self.purpose);
        if let Some(slot) = self.slot {
            q["slot"] = json!(slot);
        } else {
            q["text"] = json!(read_text(stdin)?);
        }
        Ok(q)
    }
}

fn read_reply(stream: impl Read) -> Result<Value> {
    let mut line = Vec::new();
    BufReader::new(stream.take(MAX_FRAME)).read_until(b'\n', &mut line)?;
    ensure!(
        line.last() == Some(&b'\n'),
        "missing, truncated or oversized reply"
    );
    let reply: Value = serde_json::from_slice(&line)?;
    ensure!(
        reply["ok"].is_boolean() && reply.get("inject").is_none(),
        "invalid resident reply"
    );
    Ok(reply)
}

/// Why no reply arrived.
#[derive(Debug)]
enum Failure {
    /// Nothing reached the app.
    NotSent(anyhow::Error),
    /// The request may have reached the app.
    Unknown(anyhow::Error),
}

/// Where one request/reply exchange stands. Moving from `Connecting` to
/// `Sending` and from `Connecting` to `Abandoned` happens under one lock, so
/// a request is never written after the CLI has reported it as not sent.
enum Progress {
    Connecting,
    Sending,
    Done(Result<Value, Failure>),
    Abandoned,
}

struct Exchange {
    progress: Mutex<Progress>,
    changed: Condvar,
}

impl Exchange {
    fn update<T>(&self, change: impl FnOnce(&mut Progress) -> T) -> T {
        let mut progress = self.progress.lock().unwrap_or_else(PoisonError::into_inner);
        let result = change(&mut progress);
        self.changed.notify_all();
        result
    }

    /// Connect, write the request once and read the reply.
    fn deliver<S: Read + Write>(
        &self,
        line: &[u8],
        connect: impl FnOnce() -> Result<S>,
    ) -> Result<Value, Failure> {
        let mut stream = connect()
            .context("cannot connect to the local Draupnir app")
            .map_err(Failure::NotSent)?;
        let sending = self.update(|progress| {
            let sending = matches!(progress, Progress::Connecting);
            if sending {
                *progress = Progress::Sending;
            }
            sending
        });
        if !sending {
            return Err(Failure::NotSent(anyhow!("timed out before sending")));
        }
        stream
            .write_all(line)
            .and_then(|()| stream.flush())
            .context("lost contact with Draupnir while sending")
            .map_err(Failure::Unknown)?;
        read_reply(stream)
            .context("lost contact with Draupnir before its reply")
            .map_err(Failure::Unknown)
    }

    /// Connection setup gets only the request budget. Once sending starts,
    /// allow time to learn the result even if the request has expired.
    fn finish(&self, deadline: Instant) -> Result<Value, Failure> {
        let progress = self.progress.lock().unwrap_or_else(PoisonError::into_inner);
        let (progress, _) = self
            .changed
            .wait_timeout_while(
                progress,
                deadline.saturating_duration_since(Instant::now()),
                |progress| matches!(progress, Progress::Connecting),
            )
            .unwrap_or_else(PoisonError::into_inner);
        let (mut progress, _) = self
            .changed
            .wait_timeout_while(
                progress,
                (deadline + REPLY_GRACE).saturating_duration_since(Instant::now()),
                |progress| matches!(progress, Progress::Sending),
            )
            .unwrap_or_else(PoisonError::into_inner);
        match std::mem::replace(&mut *progress, Progress::Abandoned) {
            Progress::Done(result) => result,
            Progress::Connecting => Err(Failure::NotSent(anyhow!(
                "timed out connecting to the local Draupnir app"
            ))),
            Progress::Sending => Err(Failure::Unknown(anyhow!(
                "timed out waiting for Draupnir's reply"
            ))),
            Progress::Abandoned => unreachable!("an exchange is finished once"),
        }
    }
}

/// Send once. A blocked connect or synchronous write cannot extend either deadline.
fn exchange<S: Read + Write>(
    mut q: Value,
    timeout: Duration,
    connect: impl FnOnce() -> Result<S> + Send + 'static,
) -> Result<Value, Failure> {
    let deadline = Instant::now() + timeout;
    let expires = SystemTime::now() + timeout;
    let millis = expires
        .duration_since(UNIX_EPOCH)
        .map_err(|e| Failure::NotSent(e.into()))?
        .as_millis();
    q["deadline"] = json!(millis);
    let mut line = serde_json::to_vec(&q).map_err(|e| Failure::NotSent(e.into()))?;
    line.push(b'\n');
    if line.len() as u64 > MAX_FRAME {
        return Err(Failure::NotSent(anyhow!("oversized request")));
    }
    let shared = Arc::new(Exchange {
        progress: Mutex::new(Progress::Connecting),
        changed: Condvar::new(),
    });
    let worker = Arc::clone(&shared);
    std::thread::spawn(move || {
        let result = worker.deliver(&line, connect);
        worker.update(|progress| {
            // After a timeout the CLI has already reported the outcome.
            if !matches!(progress, Progress::Abandoned) {
                *progress = Progress::Done(result);
            }
        });
    });
    shared.finish(deadline)
}

/// Print the outcome and choose the exit status.
fn report(
    outcome: Result<Value, Failure>,
    request: &str,
    out: &mut impl Write,
    err: &mut impl Write,
) -> io::Result<u8> {
    let reply = match outcome {
        Ok(reply) => reply,
        Err(Failure::NotSent(e)) => {
            writeln!(err, "draupnir: {e:#}. Nothing was sent.")?;
            return Ok(NOT_DONE);
        }
        Err(Failure::Unknown(e)) => {
            writeln!(err, "draupnir: {e:#}. {}", unknown(request))?;
            return Ok(UNKNOWN);
        }
    };
    writeln!(out, "{reply}")?;
    if reply["ok"] == true {
        if reply["status"] == "restore_failed" {
            writeln!(
                err,
                "draupnir: warning: pasted, but the previous clipboard could not be restored."
            )?;
        }
        if reply["delivery"] == "not_requested" {
            writeln!(
                err,
                "draupnir: warning: no request for the pasted text was observed after arming. Check the destination."
            )?;
        }
        return Ok(0);
    }
    // An unclassified failure inside the app may have happened after a change.
    let definite =
        reply["status"] == "aborted" || reply["code"].as_str().is_some_and(|code| code != "error");
    if definite {
        return Ok(NOT_DONE);
    }
    writeln!(err, "draupnir: {}", unknown(request))?;
    Ok(UNKNOWN)
}

/// Advice for an outcome nobody can know.
fn unknown(request: &str) -> String {
    format!(
        "The request may have run. Check before retrying, \
         or retry with --request-id {request} so it cannot run twice."
    )
}

fn main() -> ExitCode {
    let q = match Cli::parse().request(io::stdin().lock()) {
        Ok(q) => q,
        Err(e) => {
            eprintln!("draupnir: {e:#}");
            return ExitCode::from(USAGE);
        }
    };
    let request = q["requestId"].as_str().unwrap_or_default().to_owned();
    #[cfg(unix)]
    let outcome = exchange(q, REQUEST_TIMEOUT, unix::connect);
    #[cfg(windows)]
    let outcome = {
        let deadline = Instant::now() + REQUEST_TIMEOUT;
        exchange(q, REQUEST_TIMEOUT, move || windows::connect(deadline))
    };
    match report(
        outcome,
        &request,
        &mut io::stdout().lock(),
        &mut io::stderr().lock(),
    ) {
        Ok(status) => ExitCode::from(status),
        // The outcome could not even be reported.
        Err(_) => ExitCode::from(UNKNOWN),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn request(args: &[&str], stdin: &[u8]) -> Value {
        let mut q = Cli::parse_from(args).request(stdin).unwrap();
        assert!(Uuid::parse_str(q["requestId"].as_str().unwrap()).is_ok());
        q.as_object_mut().unwrap().remove("requestId");
        q
    }

    #[test]
    fn data_is_only_read_from_stdin_when_needed() {
        let args = [
            "draupnir",
            "slot",
            "put",
            "note",
            "--agent",
            "dev",
            "--purpose",
            "Review",
        ];
        assert_eq!(
            request(&args, b"line 1\nline 2\n"),
            json!({"op":"slot.put","name":"note","agent":"dev","purpose":"Review","text":"line 1\nline 2\n"})
        );
        let args = [
            "draupnir",
            "--agent",
            "dev",
            "paste-once",
            "--target",
            "Editor#1",
            "--slot",
            "note",
            "--purpose",
            "Review",
        ];
        assert_eq!(
            request(&args, b""),
            json!({"op":"paste-once","agent":"dev","target":"Editor#1","slot":"note","purpose":"Review"})
        );
        assert!(read_text(io::repeat(b'a')).is_err());
    }

    #[test]
    fn a_retry_reuses_the_given_request_id() {
        let id = "7f1d7a8e-0b7c-4a55-9c39-3c1f1f0b2a6e";
        let q = Cli::parse_from(["draupnir", "config", "--agent", "dev", "--request-id", id])
            .request(io::empty())
            .unwrap();
        assert_eq!(q["requestId"], id);
        let other = Cli::parse_from(["draupnir", "config", "--agent", "dev"])
            .request(io::empty())
            .unwrap();
        assert_ne!(q["requestId"], other["requestId"]);
        assert!(Cli::try_parse_from(["draupnir", "config", "--request-id", "x"]).is_err());
    }

    #[test]
    fn no_write_without_metadata_or_target() {
        assert!(Cli::try_parse_from(["draupnir", "stage", "--agent", "dev"]).is_err());
        assert!(Cli::try_parse_from(["draupnir", "paste-once", "--purpose", "Review"]).is_err());
        assert!(
            Cli::parse_from(["draupnir", "history"])
                .request(io::empty())
                .is_err()
        );
    }

    #[test]
    fn bounded_public_replies_only() {
        assert_eq!(
            read_reply("{\"ok\":true}\n".as_bytes()).unwrap()["ok"],
            true
        );
        for bad in ["{\"ok\":true}", "{\"ok\":true,\"inject\":true}\n", "{}\n"] {
            assert!(read_reply(bad.as_bytes()).is_err());
        }
        assert!(read_reply(io::repeat(b' ')).is_err());
    }

    fn status(outcome: Result<Value, Failure>) -> (u8, String) {
        let (mut out, mut err) = (Vec::new(), Vec::new());
        let status = report(outcome, "id", &mut out, &mut err).unwrap();
        (status, String::from_utf8(err).unwrap())
    }

    #[test]
    fn exit_statuses_say_whether_the_request_ran() {
        assert_eq!(status(Ok(json!({"ok":true}))), (0, String::new()));
        let pasted = json!({"ok":true,"status":"restore_failed","delivery":"not_requested"});
        let (code, warnings) = status(Ok(pasted));
        assert_eq!((code, warnings.lines().count()), (0, 2));
        for refused in [
            json!({"ok":false,"code":"refused","error":"no"}),
            json!({"ok":false,"code":"expired","error":"late"}),
            json!({"ok":false,"status":"aborted","code":"error","error":"no"}),
        ] {
            assert_eq!(status(Ok(refused)).0, NOT_DONE);
        }
        for unclassified in [
            json!({"ok":false,"code":"error","error":"?"}),
            json!({"ok":false,"error":"?"}),
        ] {
            let (code, advice) = status(Ok(unclassified));
            assert_eq!(code, UNKNOWN);
            assert!(advice.contains("--request-id id"));
        }
        assert_eq!(status(Err(Failure::NotSent(anyhow!("down")))).0, NOT_DONE);
        let (code, advice) = status(Err(Failure::Unknown(anyhow!("lost"))));
        assert_eq!(code, UNKNOWN);
        assert!(advice.contains("--request-id id"));
    }

    #[test]
    fn windows_result_wait_covers_clipboard_close_restore_and_pipe_write() {
        let start = Instant::now();
        let request_deadline = start + REQUEST_TIMEOUT;
        let reply_deadline = request_deadline + WINDOWS_REPLY_GRACE;
        assert_eq!(request_deadline - start, Duration::from_secs(5));
        assert_eq!(reply_deadline - start, Duration::from_secs(15));
        #[cfg(windows)]
        assert_eq!(REPLY_GRACE, WINDOWS_REPLY_GRACE);
        #[cfg(unix)]
        assert_eq!(
            request_deadline + REPLY_GRACE - start,
            Duration::from_secs(10)
        );
    }

    #[cfg(unix)]
    #[test]
    fn refusal_after_request_expiry_is_a_definite_outcome() {
        use std::os::unix::net::UnixStream;
        let (client, server) = UnixStream::pair().unwrap();
        let app = std::thread::spawn(move || {
            let mut line = String::new();
            BufReader::new(&server).read_line(&mut line).unwrap();
            let q: Value = serde_json::from_str(&line).unwrap();
            let expires = UNIX_EPOCH + Duration::from_millis(q["deadline"].as_u64().unwrap());
            // Only answer once the wire deadline has passed.
            let (_tx, rx) = std::sync::mpsc::channel::<()>();
            let remaining = expires
                .duration_since(SystemTime::now())
                .unwrap_or_default();
            assert_eq!(
                rx.recv_timeout(remaining + Duration::from_millis(10)),
                Err(std::sync::mpsc::RecvTimeoutError::Timeout)
            );
            (&server).write_all(b"{\"ok\":false,\"status\":\"aborted\",\"code\":\"expired\",\"error\":\"expired\"}\n")
        });
        let result = exchange(
            json!({"op":"paste-once"}),
            Duration::from_millis(200),
            move || Ok(client),
        );
        let written = app.join().unwrap();
        assert_eq!(status(result).0, NOT_DONE);
        written.unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn a_timeout_reports_whether_anything_was_sent() {
        use std::os::unix::net::UnixStream;
        let q = json!({"op":"config","agent":"dev","requestId":"id"});
        // The app answers: the request carries the deadline it was given.
        let (client, server) = UnixStream::pair().unwrap();
        let app = std::thread::spawn(move || {
            let mut line = String::new();
            BufReader::new(&server).read_line(&mut line).unwrap();
            (&server).write_all(b"{\"ok\":true}\n").unwrap();
            serde_json::from_str::<Value>(&line).unwrap()
        });
        assert_eq!(
            exchange(q.clone(), REQUEST_TIMEOUT, move || Ok(client)).unwrap(),
            json!({"ok":true})
        );
        let received = app.join().unwrap();
        let now = SystemTime::now().duration_since(UNIX_EPOCH).unwrap();
        assert!(received["deadline"].as_u64().unwrap() > now.as_millis() as u64);
        // A connection that never completes: nothing was sent.
        let stalled = exchange(q.clone(), Duration::from_millis(50), || {
            std::thread::sleep(Duration::from_millis(500));
            Ok(UnixStream::pair()?.0)
        });
        assert!(matches!(stalled, Err(Failure::NotSent(_))));
        // A request written but never answered: the outcome is unknown.
        let (client, server) = UnixStream::pair().unwrap();
        let silent = exchange(q, Duration::from_millis(50), move || Ok(client));
        assert!(matches!(silent, Err(Failure::Unknown(_))));
        drop(server);
    }
}
