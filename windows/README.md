# Windows

Windows 10 build 19041 or newer, x64. The resident WPF shell uses .NET 10. Run a native release build from the repository root with the MSVC Rust toolchain, NASM, Strawberry Perl and the .NET 10 SDK.

```powershell
cargo build --workspace --locked --release
dotnet run --project windows/Tests/Bridge.csproj -c Release
dotnet run --project windows/IO/Tests/Tests.csproj -c Release
$version = ((cargo metadata --locked --no-deps --format-version 1 | ConvertFrom-Json).packages | Where-Object name -eq 'draupnir-paste-core').version
./windows/pack.ps1 -Version $version
```

Velopack writes the installer, portable build and update feed to `windows/bin/releases`. The app and `draupnir.exe` ship together. The app uses the shared x64 .NET 10 Desktop Runtime to reduce memory usage and download size. Portable installs require that runtime and the x64 Visual C++ 14.x runtime. The installer checks for both prerequisites and can install missing runtimes, which may require elevation. Update checks and cloud sync each default to off.

## Resident memory

The drawer uses WPF software rendering. This spends CPU while drawing the shelf to avoid retaining a GPU driver context while hidden. Card menus are created on demand. The tray uses the existing shelf window and the Windows shell API, so no Windows Forms message loop or controls are needed. Only new profile enrollment and optional package registration need the Windows Runtime projections at startup. The updater, QR encoder and OCR engines stay separate from the rendering code.

Measure the total working set and its private portion separately on a live installation. DLL file sizes and mapped address ranges do not measure resident RAM. Compare the same session and drawer state, including the actual watcher, tray and IPC. The CI test below measures a smaller, repeatable baseline.

## First launch

New profiles use Windows Hello where configured. Enter a PIN or use biometrics only in the Windows Security prompt. Windows protects a device-specific RSA key. The Passport provider can reject OAEP, so the profile uses RSA-PKCS#1 v1.5 solely to wrap a random local vault key. Keep this operation inaccessible to the network and agent APIs. Revisit OAEP when supported across target providers. Draupnir tests an authenticated decrypt before saving the local vault. It never receives your PIN. Cancel to leave setup without capturing data. Removing your Windows Hello keys can make existing vault entries inaccessible.

For machines without Hello, setup offers Windows account password protection. Existing password profiles retain that method. Windows verifies the current SID with an interactive logon, and Draupnir uses PBKDF2-HMAC-SHA256 with a random salt and AES-GCM. The password is never saved. A Windows password change can lock a password-protected vault. This build has no key rotation or recovery flow.

Both modes use current-user DPAPI for local profile storage and require an interactive vault unlock for pairing and enrollment. Vault entries and generated passwords remain on this device. A clip explicitly rescued into ordinary history becomes eligible for sync. The vault locks when the drawer closes or after one minute. Screen capture exclusion is best effort, and protected views refuse to open if Windows rejects it.

Use **Alt+Win+V** to open the shelf or use the tray icon. Run the CLI from the same signed-in user session. Set up [optional history sync](../docs/sync.md) from Settings. The initial enrollment fingerprint is available there again if enrollment is interrupted. Pairing codes contain credentials. Share them only with trusted devices.

## OCR and verification

Unsigned builds run [local Tesseract OCR](IO/OCR-NOTICES.md) in a short-lived worker. To enable native Windows OCR, pass `-IdentityCertificateThumbprint` to the packaging script with a trusted code-signing certificate available in the current user's personal store and Windows SDK MakeAppx and SignTool on PATH. This signs the optional external-location identity package only. The identity is registered at app startup. OCR workers started after successful registration can use Windows.Media.Ocr. No model downloads occur at runtime.

The synthetic `--test-ocr` and `--benchmark` modes run on the published executable without opening the real profile or reading the clipboard. The latter creates a synthetic encrypted database and measures opening and hiding the shelf. It writes `result.txt` under a unique temporary benchmark directory and exits nonzero over 100 MiB working set. This measures the WPF and SQLCipher baseline, excluding the live listener, tray, IPC, sync and OCR. Windows CI runs these checks. Interactive focus restoration, elevation, clipboard exclusions, OS password authentication, screen capture exclusion and signed package registration also require verification on a Windows desktop.
