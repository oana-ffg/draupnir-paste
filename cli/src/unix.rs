use anyhow::{Context, Result, ensure};
use std::os::unix::fs::{FileTypeExt, MetadataExt};
use std::os::unix::net::UnixStream;
use std::{env, fs};

pub fn connect(_deadline: std::time::Instant) -> Result<UnixStream> {
    let dir = env::home_dir()
        .context("home directory unavailable")?
        .join("Library/Application Support/Draupnir");
    let path = dir.join("agent.sock");
    // SAFETY: geteuid has no preconditions.
    let uid = unsafe { libc::geteuid() };
    let parent = fs::symlink_metadata(dir)?;
    let socket = fs::symlink_metadata(&path)?;
    ensure!(
        parent.is_dir() && parent.uid() == uid && parent.mode() & 0o077 == 0,
        "insecure Draupnir socket directory"
    );
    ensure!(
        socket.file_type().is_socket() && socket.uid() == uid && socket.mode() & 0o077 == 0,
        "insecure Draupnir socket"
    );
    let stream = UnixStream::connect(path)?;
    #[cfg(target_os = "macos")]
    {
        use std::os::fd::AsRawFd;
        let (mut owner, mut group) = (0, 0);
        // SAFETY: a connected socket and two writable output locations.
        if unsafe { libc::getpeereid(stream.as_raw_fd(), &mut owner, &mut group) } != 0 {
            return Err(std::io::Error::last_os_error().into());
        }
        ensure!(owner == uid, "unexpected Draupnir server owner");
    }
    Ok(stream)
}
