//! Synchronous entry points for the Windows shell. The caller runs these on MTA
//! workers, never on the WPF dispatcher. No COM object crosses the boundary.
#![cfg(windows)]
mod image;
use windows::{
    ApplicationModel::Package,
    Foundation::Uri,
    Management::Deployment::{AddPackageOptions, PackageManager},
    Security::Credentials::UI::UserConsentVerifier,
    Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize},
    core::Result,
};

const FAIL: i32 = 0x80004005u32 as i32;

// Nonnegative results are operation-specific. Never treat a null WinRT
// object (a windows-rs error with a success HRESULT) as a successful call.
fn invoke(f: impl FnOnce() -> Result<i32> + std::panic::UnwindSafe) -> i32 {
    struct Apartment;
    impl Drop for Apartment {
        fn drop(&mut self) {
            // SAFETY: balances successful initialization on this same thread.
            unsafe { RoUninitialize() }
        }
    }
    match std::panic::catch_unwind(|| {
        // SAFETY: this thread is reserved for MTA work for the whole call.
        unsafe { RoInitialize(RO_INIT_MULTITHREADED)? };
        let _apartment = Apartment;
        f()
    }) {
        Ok(Ok(value)) => value,
        Ok(Err(error)) if error.code().is_err() => error.code().0,
        _ => FAIL,
    }
}

#[unsafe(no_mangle)]
extern "C" fn hello_availability() -> i32 {
    invoke(|| Ok(UserConsentVerifier::CheckAvailabilityAsync()?.join()?.0))
}

// SAFETY: path must be a NUL-terminated UTF-16 string valid for this call.
unsafe fn package_uri(path: *const u16) -> Result<Uri> {
    Uri::CreateUri(&unsafe { windows::core::PCWSTR(path).to_hstring() })
}

#[unsafe(no_mangle)]
unsafe extern "C" fn register_identity(file: *const u16, folder: *const u16) -> i32 {
    invoke(|| {
        // SAFETY: the shell marshals both Windows paths as NUL-terminated
        // UTF-16 strings for the duration of this synchronous call.
        let (file, folder) = unsafe { (package_uri(file)?, package_uri(folder)?) };
        let options = AddPackageOptions::new()?;
        options.SetExternalLocationUri(&folder)?;
        PackageManager::new()?
            .AddPackageByUriAsync(&file, &options)?
            .join()?
            .ExtendedErrorCode()?
            .ok()?;
        Ok(0)
    })
}

#[unsafe(no_mangle)]
extern "C" fn remove_identity() -> i32 {
    invoke(|| {
        let id = Package::Current()?.Id()?;
        if id.Name()? == "Draupnir.Paste" {
            PackageManager::new()?
                .RemovePackageAsync(&id.FullName()?)?
                .join()?
                .ExtendedErrorCode()?
                .ok()?;
        }
        Ok(0)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn package_paths_preserve_unicode_without_registering() {
        let result = invoke(|| {
            for suffix in ["", "Draupnir.Identity.msix"] {
                let path = format!(r"C:\Test folder\Æøå\{suffix}");
                let wide: Vec<_> = path.encode_utf16().chain([0]).collect();
                // SAFETY: wide is NUL-terminated and lives through the call.
                let uri = unsafe { package_uri(wide.as_ptr())? };
                assert_eq!(uri.SchemeName()?, "file");
                let decoded = Uri::UnescapeComponent(&uri.Path()?)?;
                assert_eq!(
                    String::try_from(decoded)?.trim_start_matches('/'),
                    path.replace('\\', "/")
                );
            }
            Ok(0)
        });
        assert_eq!(result, 0);
    }
}
