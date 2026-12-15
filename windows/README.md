# Windows

Windows 10 build 19041 or newer, x64. The resident WPF shell uses .NET 10. Run a native release build from the repository root with the MSVC Rust toolchain, NASM, Strawberry Perl and the .NET 10 SDK.

```powershell
cargo build --workspace --locked --release
dotnet run --project windows/Tests/Bridge.csproj -c Release
dotnet run --project windows/IO/Tests/Tests.csproj -c Release
$version = ((cargo metadata --locked --no-deps --format-version 1 | ConvertFrom-Json).packages | Where-Object name -eq 'draupnir-paste-core').version
./windows/pack.ps1 -Version $version
```

How the Windows app behaves is described in [docs/desktop.md](../docs/desktop.md); this file covers building it and how it is put together.

Velopack writes the installer, portable build and update feed to `windows/bin/releases`. The app and `draupnir.exe` ship together. The app uses the shared x64 .NET 10 Desktop Runtime to reduce memory usage and download size. Portable installs require that runtime and the x64 Visual C++ 14.x runtime. The installer checks for both prerequisites and can install missing runtimes, which may require elevation. Update checks and cloud sync each default to off.

## Resident memory

The drawer uses WPF software rendering. This spends CPU while drawing the shelf to avoid retaining a GPU driver context while hidden. Card menus are created on demand. The tray uses the existing shelf window and the Windows shell API, so no Windows Forms message loop or controls are needed. Only new profile enrollment and optional package registration need the Windows Runtime projections at startup. The updater, QR encoder and OCR engines stay separate from the rendering code.

Measure the total working set and its private portion separately on a live installation. DLL file sizes and mapped address ranges do not measure resident RAM. Compare the same session and drawer state, including the actual watcher, tray and IPC. The CI test below measures a smaller, repeatable baseline.

## Vault keys

The vault uses Windows Hello where configured. Enter a PIN or use biometrics only in the Windows Security prompt. Windows protects a device-specific RSA key. The Passport provider can reject OAEP, so the profile uses RSA-PKCS#1 v1.5 solely to wrap a random local vault key. Keep this operation inaccessible to the network and agent APIs. Revisit OAEP when supported across target providers. Draupnir tests an authenticated decrypt before saving the vault key. It never receives your PIN. Removing your Windows Hello keys makes existing vault entries inaccessible; reset the vault to continue.

Where Hello is not set up, the vault can use the Windows account password instead. Existing password vaults retain that method. Windows verifies the current SID with an interactive logon, and Draupnir uses PBKDF2-HMAC-SHA256 with a random salt and AES-GCM. The password is never saved. A Windows password change can lock a password-protected vault.

## Profile files

`%LOCALAPPDATA%\Draupnir\Data` is created readable only by the current user and SYSTEM, as are new image and archive folders chosen in Settings. Both profile files use current-user DPAPI.

- `keys.dat` holds the history key and the wrapped vault key. It is written only at creation and when the vault is set up or reset.
- `settings.dat` holds preferences and the sync credential.

Both files carry a generation that grows with every write. A write goes to `<file>.tmp-<id>` with write-through and then replaces its target with a write-through rename; nothing ever overwrites another copy. Loading reads every copy (current, `.bak`, unfinished `.new`/`.tmp-*`, staged `.staged-*`, set-aside `.kept-*`, and `profile.dat.migrated`) and changes nothing until it has chosen:

- Keys: the core checks each copy read-only against the history (`checkVaultEnrollment`). The copy whose history key opens the database and whose vault key matches its binding wins, newest generation first. Only then is `keys.dat` repaired from it; copies that differ are renamed to `.kept-*`, never deleted. A damaged vault part never costs the history key.
- Settings: the newest readable generation wins. A backup, an unfinished write, fields that had to be reset, or missing settings on a profile that has history all count as recovered settings and are reported.

A vault setup or reset stages the new key file as `keys.dat.staged-*`, and it becomes current only after the core has bound the new key. If the app stops in between, the next start follows the database binding. A history that is bound to a vault this device has no key for opens with the vault unavailable, not as a first-time setup. Resetting it, or a vault with entries, needs consent that names the number of entries lost, and the count is checked again at the commit.

A legacy `profile.dat` is split into both files once and kept as `profile.dat.migrated`.

## Updates

The update key is read at build time from `assets/update-public-key-windows.txt` (`UpdatePublicKeyFile` in `Draupnir.Paste.csproj`) and embedded as the `UpdatePublicKey` assembly metadata, which `UpdateTrust.EmbeddedKey` reads. Without the file the build has no key and never checks. `SignedUpdateSource` is the Velopack update source that verifies the feed and packages; `App.CheckUpdates` verifies the staged package again before `ApplyUpdatesAndRestart`. Ed25519 comes from BouncyCastle, as .NET 10 has none.

## OCR and verification

Unsigned builds run [local Tesseract OCR](IO/OCR-NOTICES.md) in a short-lived worker. To enable native Windows OCR, pass `-IdentityCertificateThumbprint` to the packaging script with a trusted code-signing certificate available in the current user's personal store and Windows SDK MakeAppx and SignTool on PATH. This signs the optional external-location identity package only. The identity is registered at app startup. OCR workers started after successful registration can use Windows.Media.Ocr. No model downloads occur at runtime.

The synthetic `--test-ocr` mode captures a generated bitmap through the image worker and checks its OCR text, stored PNG, preview and paste conversion. It and `--benchmark` run on the published executable without opening the real profile or reading the clipboard. The latter creates a synthetic encrypted database and measures opening and hiding the shelf. It writes `result.txt` under a unique temporary benchmark directory and exits nonzero over 100 MiB working set. This measures the WPF and SQLCipher baseline, excluding the live listener, tray, IPC, sync and OCR. Windows CI runs these checks. `IO/Tests` exercises the real clipboard and agent pipe only when `DRAUPNIR_DISPOSABLE_RUNNER=1`, which the CI Windows job sets, because it briefly replaces the clipboard; it refuses to start over a clipboard it could not put back. Interactive focus restoration, elevation, clipboard exclusions, OS password authentication, screen capture exclusion and signed package registration also require verification on a Windows desktop.
