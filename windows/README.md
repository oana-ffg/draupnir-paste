# Windows

Windows 10 build 19041 or newer, x64. The resident WPF shell uses .NET 10. Run a native release build from the repository root with the MSVC Rust toolchain, NASM, Strawberry Perl and the .NET 10 SDK.

```powershell
cargo build --workspace --locked --release
dotnet run --project windows/Tests/Bridge.csproj -c Release
dotnet run --project windows/IO/Tests/Tests.csproj -c Release
$version = ((cargo metadata --locked --no-deps --format-version 1 | ConvertFrom-Json).packages | Where-Object name -eq 'draupnir-paste-core').version
./windows/pack.ps1 -Version $version
```

The workspace builds `draupnir_windows.dll` for Windows Hello availability, sparse package registration and WinRT imaging. The WPF shell calls the library on MTA workers. Image decoding and OCR stay in the isolated child process. Run `windows/bin/publish/Draupnir.Paste.exe --test-ocr` against unpackaged output to test the pipeline with synthetic images.

See [Desktop design](../docs/desktop.md#drawer-windows) for drawer controls, shortcut recovery, capture limits and sync behavior.

Velopack writes the installer, portable build and update feed to `windows/bin/releases`. The app and `draupnir.exe` ship together. The app uses the shared x64 .NET 10 Desktop Runtime to reduce memory usage and download size. Portable installs require that runtime and the x64 Visual C++ 14.x runtime. The installer checks for both prerequisites and can install missing runtimes, which may require elevation. Update checks and cloud sync each default to off. Run Draupnir as your ordinary desktop user. Running the clipboard manager elevated is unsupported. Storage destinations must support Windows permissions.

## Resident memory

The drawer uses WPF software rendering. This spends CPU while drawing the shelf to avoid retaining a GPU driver context while hidden. Card menus are created on demand. The tray uses the existing shelf window and the Windows shell API, so no Windows Forms message loop or controls are needed. Only new profile enrollment and optional package registration need the native Windows bindings at startup. The updater, QR encoder and OCR engines stay separate from the rendering code.

Ten seconds after the shelf hides, a single blocking, compacting full collection asks .NET to decommit unused managed heap pages. Reopening cancels the timer. If Settings or a modal prompt is open when the timer fires, the collection is skipped.

Measure the total working set and its private portion separately on a live installation. DLL file sizes and mapped address ranges do not measure resident RAM. Compare the same session and drawer state, including the actual watcher, tray and IPC. The CI test below measures a smaller, repeatable baseline.

## Vault keys

The vault uses Windows Hello where configured. Enter a PIN or use biometrics only in the Windows Security prompt. Windows protects a device-specific RSA key. The Passport provider can reject OAEP, so the profile uses RSA-PKCS#1 v1.5 solely to wrap a random local vault key. Keep this operation inaccessible to the network and agent APIs. Revisit OAEP when supported across target providers. Draupnir tests an authenticated decrypt before saving the vault key. It never receives your PIN. An inconclusive startup check keeps history available and new possible secrets masked locally. If settings were recovered, review them first. Restored settings cannot authorize a Windows Hello prompt. Choose **Check Windows Hello again** in Settings. After successful verification, restart Draupnir to enable Vault deposits. If Windows still cannot check silently, that launch can ask for Hello once more. Cancelling leaves the Vault unchanged. If Windows confirms the key was removed, check for a usable backup before resetting. A reset permanently deletes the existing Vault entries.

Where Hello is not set up, the vault can use the Windows account password instead. Existing password vaults retain that method. Windows verifies the current SID with an interactive logon, and Draupnir uses PBKDF2-HMAC-SHA256 with a random salt and AES-GCM. The password is never saved. A Windows password change can lock a password-protected vault.

## Profile files

A new `%LOCALAPPDATA%\Draupnir\Data` folder grants access to the current user and SYSTEM. The app checks existing permissions and warns about shared access. One process holds an exclusive profile lock across Windows sessions. Keep the entire folder together when recovering a profile, including database sidecars, staged images, the encrypted attachment spool and the default image folder. An external image or archive folder is a separate part of the backup.

The following records use current-user DPAPI. A copy of these files alone does not provide portable credentials.

- `keys.dat` holds the history key and optional wrapped Vault key. `settings.dat` holds preferences and the sync credential. These files have independent generations. Writes use unique temporary files, write-through and rename. A legacy `profile.dat` is split once and retained as a recovery candidate.
- `accounts.dat` keeps hashes of accepted, forgotten and revoked credentials, a disabled credential marker and stop reason, per-account retry deadlines and interrupted account changes. The shell checks the current journal before admitting relay work. A damaged or missing required journal blocks requests. Local Forget resolves an interrupted change without replaying it on the relay.
- `incidents.dat` keeps problem codes, messages, counts, timestamps and notification state. Actions are reattached by the component that checks each condition. Draupnir sets an unreadable journal aside and starts a fresh one with a notice about missing incidents.
- `recovery.dat` lists the entries to park for an explicit fresh start. The destination includes a date and a unique ID. Startup resumes an interrupted move before opening the database. It stops on conflicting entries or unexpected links. It never follows an external storage path to move its contents.

At startup the shell tries the current, backup, staged, unfinished and retained key copies against the database. `vaultBinding` checks the history key and returns the binding type. For a bound database, `checkVaultEnrollment` checks a candidate public key. An exact match outranks a newer nonmatching copy. Repair follows a successful database open and preserves differing files. A damaged optional wrapper can still yield a usable history key. An uncommitted setup cannot enroll itself on restart.

Vault setup and reset stage and verify a new key record before the core challenge. The shell checks the expected entry count and proves possession through the native Vault entry point. The database binding decides which staged key committed if the process exits between steps. Losing a key while running causes `vaultDisable` on detection. The persisted binding and entries remain. Without a usable Vault, possible secrets stay masked and local.

The newest readable settings generation wins. Recovered, missing or invalid settings require review before maintenance, including expiry. Capture stays paused and sync and automatic updates stay off until explicitly enabled. A recovered credential still has to pass the account journal. The database supplies the committed storage paths even after a failed settings write.

## Updates

The update key is read at build time from `assets/update-public-key-windows.txt` (`UpdatePublicKeyFile` in `Draupnir.Paste.csproj`) and embedded as the `UpdatePublicKey` assembly metadata, which `UpdateTrust.EmbeddedKey` reads. Without the file the build has no key and never checks. `SignedUpdateSource` is the Velopack update source that verifies the feed and packages; `App.CheckUpdates` verifies the staged package again before `ApplyUpdatesAndRestart`. Ed25519 comes from BouncyCastle, as .NET 10 has none.

## OCR and verification

Unsigned builds run [local Tesseract OCR](IO/OCR-NOTICES.md) in a short-lived worker. To enable native Windows OCR, pass `-IdentityCertificateThumbprint` to the packaging script with a trusted code-signing certificate available in the current user's personal store and Windows SDK MakeAppx and SignTool on PATH. This signs the optional external-location identity package only. The identity is registered at app startup. OCR workers started after successful registration can use Windows.Media.Ocr. No model downloads occur at runtime.

The synthetic `--test-ocr` mode captures a generated bitmap through the image worker and checks its OCR text, stored PNG, preview and paste conversion. The worker test also normalizes TIFF and JPEG, rejects a mismatched codec and checks that an animated PNG loses metadata and extra frames. HEIC needs a working Windows codec and a separate device check. Workers use kill-on-close jobs and run with the current user's permissions. Windows CI runs this test and `--benchmark` on the published executable. Both use synthetic data and leave the real profile and clipboard alone.

`--benchmark` opens an encrypted test database and shows one card. It fails if the shelf is hidden, the card is missing or has no visible layout, or the app reports a problem. The runner needs access to the cursor and monitor. CI captures stderr and passes `--benchmark <report-path>` to create a new report. Without a path the report is `result.txt` in a unique temporary directory.

The benchmark measures open time through dispatcher idle and total working set after a 1.5-second wait and an ordinary forced GC. It exits nonzero above 100 MiB. This WPF and SQLCipher baseline precedes the delayed collection and excludes the live listener, tray, IPC, sync and OCR.

`IO/Tests` exercises the real clipboard and agent pipe only when `DRAUPNIR_DISPOSABLE_RUNNER=1`, which the CI Windows job sets, because it briefly replaces the clipboard; it refuses to start over a clipboard it could not put back. Interactive focus restoration, elevation, clipboard exclusions, OS password authentication, screen capture exclusion and signed package registration also require verification on a Windows desktop.
