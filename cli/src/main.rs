use anyhow::{Context, Result, ensure};
use clap::{Args, Parser, Subcommand};
use serde_json::{Value, json};
use std::io::{self, BufRead, BufReader, Read, Write};
use std::process::ExitCode;
use std::sync::mpsc;
use std::time::{Duration, Instant};

#[cfg(any(windows, test))]
mod pipe;
#[cfg(unix)]
mod unix;
#[cfg(unix)]
use unix::connect;
#[cfg(windows)]
mod windows;
#[cfg(windows)]
use windows::connect;

const MAX_FRAME: u64 = 1024 * 1024;
const MAX_TEXT: u64 = 64 * 1024;

#[derive(Parser)]
#[command(
    version,
    about = "Local Draupnir Paste client. Send ordinary UTF-8 text via stdin. Never supply secrets."
)]
struct Cli {
    /// Required public agent name for the audit log and slot namespace
    #[arg(long, global = true)]
    agent: Option<String>,
    #[command(subcommand)]
    command: Command,
}

#[derive(Subcommand)]
enum Command {
    /// Work with temporary, memory-only text
    #[command(subcommand)]
    Slot(Slot),
    /// Add to regular history for the user (may sync)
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

fn send(q: &Value, deadline: Instant) -> Result<Value> {
    let mut line = serde_json::to_vec(q)?;
    line.push(b'\n');
    ensure!(line.len() as u64 <= MAX_FRAME, "oversized request");
    let mut stream = connect(deadline).context("cannot connect to the local Draupnir app")?;
    ensure!(
        Instant::now() < deadline,
        "connection timed out before sending"
    );
    stream.write_all(&line)?;
    stream.flush()?;
    read_reply(stream)
}

fn main() -> Result<ExitCode> {
    let q = Cli::parse().request(io::stdin().lock())?;
    // One deadline also covers a stalled connect or a blocked synchronous pipe write.
    let deadline = Instant::now() + Duration::from_secs(5);
    let (tx, rx) = mpsc::channel();
    std::thread::spawn(move || {
        // The receiver is gone only if the CLI has already timed out.
        let _ = tx.send(send(&q, deadline));
    });
    let reply = rx
        .recv_timeout(deadline.saturating_duration_since(Instant::now()))
        .context("lost contact with Draupnir. Delivery unknown. Check before retrying")??;
    writeln!(io::stdout().lock(), "{reply}")?;
    Ok(if reply["ok"] == true {
        ExitCode::SUCCESS
    } else {
        ExitCode::FAILURE
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn data_is_only_read_from_stdin_when_needed() {
        let q = Cli::parse_from([
            "draupnir",
            "slot",
            "put",
            "note",
            "--agent",
            "dev",
            "--purpose",
            "Review",
        ])
        .request(&b"line 1\nline 2\n"[..])
        .unwrap();
        assert_eq!(
            q,
            json!({"op":"slot.put","name":"note","agent":"dev","purpose":"Review","text":"line 1\nline 2\n"})
        );
        let q = Cli::parse_from([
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
        ])
        .request(io::empty())
        .unwrap();
        assert_eq!(
            q,
            json!({"op":"paste-once","agent":"dev","target":"Editor#1","slot":"note","purpose":"Review"})
        );
        assert!(read_text(io::repeat(b'a')).is_err());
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
}
