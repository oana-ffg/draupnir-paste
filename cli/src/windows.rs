use anyhow::{Result, ensure};
use std::fs::{File, OpenOptions};
use std::io;
use std::os::windows::{
    fs::OpenOptionsExt,
    io::{AsRawHandle, FromRawHandle, OwnedHandle},
};
use std::ptr::null_mut;
use windows_sys::Win32::{
    Foundation::LocalFree,
    Globalization::lstrlenW,
    Security::{
        Authorization::{ConvertSidToStringSidW, GetSecurityInfo, SE_KERNEL_OBJECT},
        EqualSid, GetTokenInformation, OWNER_SECURITY_INFORMATION, SECURITY_MAX_SID_SIZE,
        TOKEN_QUERY, TOKEN_USER, TokenUser,
    },
    Storage::FileSystem::{SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT},
    System::Threading::{GetCurrentProcess, OpenProcessToken},
};

#[repr(C)]
struct User {
    user: TOKEN_USER,
    sid: [u8; SECURITY_MAX_SID_SIZE as usize],
}

pub fn connect(deadline: std::time::Instant) -> Result<File> {
    // SAFETY: token owns the newly opened handle. The aligned TOKEN_USER buffer
    // includes space for a SID and stays in scope until the last EqualSid call.
    let mut user = std::mem::MaybeUninit::<User>::uninit();
    let sid = unsafe {
        let mut handle = null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut handle) == 0 {
            return Err(io::Error::last_os_error().into());
        }
        let token = OwnedHandle::from_raw_handle(handle);
        let mut bytes = 0;
        if GetTokenInformation(
            token.as_raw_handle(),
            TokenUser,
            user.as_mut_ptr().cast(),
            size_of::<User>() as u32,
            &mut bytes,
        ) == 0
        {
            return Err(io::Error::last_os_error().into());
        }
        (*user.as_ptr()).user.User.Sid
    };
    // SAFETY: ConvertSidToStringSidW allocates a terminated wide string with LocalAlloc.
    let name = unsafe {
        let mut p = null_mut();
        if ConvertSidToStringSidW(sid, &mut p) == 0 {
            return Err(io::Error::last_os_error().into());
        }
        let name = String::from_utf16(std::slice::from_raw_parts(p, lstrlenW(p) as usize));
        LocalFree(p.cast());
        name?
    };
    let path = format!(r"\\.\pipe\Draupnir.Paste.v1.{name}");
    let mut options = OpenOptions::new();
    options
        .read(true)
        .write(true)
        .security_qos_flags(SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION);
    let pipe = crate::pipe::open_until(deadline, || options.open(&path))?;
    // SAFETY: GetSecurityInfo returns the owner inside the allocated descriptor.
    // Compare while it is live, before sending any bytes to this handle.
    let matches = unsafe {
        let mut owner = null_mut();
        let mut descriptor = null_mut();
        let code = GetSecurityInfo(
            pipe.as_raw_handle(),
            SE_KERNEL_OBJECT,
            OWNER_SECURITY_INFORMATION,
            &mut owner,
            null_mut(),
            null_mut(),
            null_mut(),
            &mut descriptor,
        );
        if code != 0 {
            return Err(io::Error::from_raw_os_error(code as i32).into());
        }
        let matches = !owner.is_null() && EqualSid(sid, owner) != 0;
        LocalFree(descriptor);
        matches
    };
    ensure!(matches, "unexpected Draupnir pipe owner");
    Ok(pipe)
}
