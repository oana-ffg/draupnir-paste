use anyhow::{Result, ensure};
use std::ffi::{CStr, OsStr};
use std::fs;
use std::os::fd::AsRawFd;
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::{FileTypeExt, MetadataExt};
use std::os::unix::net::UnixStream;
use std::path::PathBuf;

#[cfg(not(any(target_vendor = "apple", target_os = "linux")))]
compile_error!("the Draupnir CLI verifies the server's identity only on macOS and Linux");

/// The account's home directory from the user database, never from `$HOME`,
/// which the calling process controls.
fn home(uid: libc::uid_t) -> Result<PathBuf> {
    let mut buffer = vec![0u8; 1024];
    loop {
        // SAFETY: an all-zero passwd is valid; getpwuid_r writes it and the
        // strings it points to into `buffer`, which outlives their use below.
        let mut entry: libc::passwd = unsafe { std::mem::zeroed() };
        let mut found = std::ptr::null_mut();
        let code = unsafe {
            libc::getpwuid_r(
                uid,
                &mut entry,
                buffer.as_mut_ptr().cast(),
                buffer.len(),
                &mut found,
            )
        };
        if code == libc::ERANGE && buffer.len() < 1 << 20 {
            buffer.resize(buffer.len() * 2, 0);
            continue;
        }
        ensure!(
            code == 0 && !found.is_null() && !entry.pw_dir.is_null(),
            "home directory unavailable"
        );
        // SAFETY: pw_dir is a NUL-terminated string inside `buffer`.
        let dir = unsafe { CStr::from_ptr(entry.pw_dir) };
        return Ok(PathBuf::from(OsStr::from_bytes(dir.to_bytes())));
    }
}

/// The user ID of the process at the other end of the socket.
fn peer(stream: &UnixStream) -> Result<libc::uid_t> {
    #[cfg(target_vendor = "apple")]
    {
        let (mut owner, mut group) = (0, 0);
        // SAFETY: a connected socket and two writable output locations.
        if unsafe { libc::getpeereid(stream.as_raw_fd(), &mut owner, &mut group) } != 0 {
            return Err(std::io::Error::last_os_error().into());
        }
        Ok(owner)
    }
    #[cfg(target_os = "linux")]
    {
        // SAFETY: an all-zero ucred is valid; getsockopt fills at most `size` bytes.
        let mut credentials: libc::ucred = unsafe { std::mem::zeroed() };
        let mut size = std::mem::size_of::<libc::ucred>() as libc::socklen_t;
        let code = unsafe {
            libc::getsockopt(
                stream.as_raw_fd(),
                libc::SOL_SOCKET,
                libc::SO_PEERCRED,
                (&mut credentials as *mut libc::ucred).cast(),
                &mut size,
            )
        };
        if code != 0 {
            return Err(std::io::Error::last_os_error().into());
        }
        Ok(credentials.uid)
    }
}

pub fn connect() -> Result<UnixStream> {
    // SAFETY: geteuid has no preconditions.
    let uid = unsafe { libc::geteuid() };
    let dir = home(uid)?.join("Library/Application Support/Draupnir");
    let path = dir.join("agent.sock");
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
    ensure!(peer(&stream)? == uid, "unexpected Draupnir server owner");
    Ok(stream)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_peer_and_home_come_from_the_system() -> Result<()> {
        // SAFETY: geteuid has no preconditions.
        let uid = unsafe { libc::geteuid() };
        let (left, _right) = UnixStream::pair()?;
        assert_eq!(peer(&left)?, uid);
        assert!(home(uid)?.is_absolute());
        Ok(())
    }
}
