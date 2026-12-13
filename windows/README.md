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

## First launch

Windows prompts for the current account password to protect the vault key. Cancel to leave setup without capturing data. Passwordless accounts and PIN-only sign-in are unsupported. The app verifies the current SID with a Windows interactive logon, derives an AES-GCM wrapping key with PBKDF2-HMAC-SHA256 and a random salt, and protects the profile with current-user DPAPI. The Windows password is never saved. The private key is also needed to authorize pairing and enrollment. **Changing or resetting your Windows password can make the vault inaccessible.** This build has no key rotation or recovery flow. The vault locks when the drawer closes or after one minute. Screen capture exclusion is best effort, and protected views refuse to open if Windows rejects it.

Use **Alt+Win+V** to open the shelf or use the tray icon. Run the CLI from the same signed-in user session. Set up [optional history sync](../docs/sync.md) from Settings. The initial enrollment fingerprint is available there again if enrollment is interrupted. Pairing codes contain credentials. Share them only with trusted devices.

## OCR and verification

Unsigned builds run [local Tesseract OCR](IO/OCR-NOTICES.md) in a short-lived worker. To enable native Windows OCR, pass `-IdentityCertificateThumbprint` to the packaging script with a trusted code-signing certificate available in the current user's personal store and Windows SDK MakeAppx and SignTool on PATH. This signs the optional external-location identity package only. The identity is registered at app startup. OCR workers started after successful registration can use Windows.Media.Ocr. No model downloads occur at runtime.

The synthetic `--test-ocr` and `--benchmark` modes run on the published executable without opening the real profile or reading the clipboard. The latter creates a synthetic encrypted database and measures opening and hiding the shelf. It writes `result.txt` under a unique temporary benchmark directory and exits nonzero over 100 MiB working set. This measures the WPF and SQLCipher baseline, excluding the live listener, tray, IPC, sync and OCR. Windows CI runs these checks. Interactive focus restoration, elevation, clipboard exclusions, OS password authentication, screen capture exclusion and signed package registration also require verification on a Windows desktop.
