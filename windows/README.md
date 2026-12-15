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

The first launch creates the history key without a prompt, then offers to set up the Sensitive Vault. Without a vault, possible secrets stay on this device as masked private clips, and the problem list offers **Set up Sensitive Vault…** until it exists. Settings › Storage sets up or resets the vault later; resetting deletes its entries after confirmation and removes the old Windows Hello key.

The vault uses Windows Hello where configured. Enter a PIN or use biometrics only in the Windows Security prompt. Windows protects a device-specific RSA key. The Passport provider can reject OAEP, so the profile uses RSA-PKCS#1 v1.5 solely to wrap a random local vault key. Keep this operation inaccessible to the network and agent APIs. Revisit OAEP when supported across target providers. Draupnir tests an authenticated decrypt before saving the vault key. It never receives your PIN. Removing your Windows Hello keys makes existing vault entries inaccessible; reset the vault to continue.

Where Hello is not set up, the vault can use the Windows account password instead. Existing password vaults retain that method. Windows verifies the current SID with an interactive logon, and Draupnir uses PBKDF2-HMAC-SHA256 with a random salt and AES-GCM. The password is never saved. A Windows password change can lock a password-protected vault.

Sync pairing, enrollment and enabling sync ask for the vault's authentication, or for the Windows password when no vault exists. Vault entries and generated passwords remain on this device. A clip explicitly rescued into ordinary history becomes eligible for sync. The vault locks 60 seconds after the drawer hides, when the session locks and when the computer sleeps.

## Profile files

`%LOCALAPPDATA%\Draupnir\Data` is created readable only by the current user and SYSTEM, as are new image and archive folders chosen in Settings. Both profile files use current-user DPAPI.

- `keys.dat` holds the history key and the wrapped vault key. It is written only at creation and when the vault is set up or reset.
- `settings.dat` holds preferences and the sync credential.

Each write goes to `<file>.new` with write-through, then the current file becomes `<file>.bak` before the new one replaces it. Loading uses the first readable copy of the file, its backup and the pending write, and repairs the file from it. A legacy `profile.dat` is split into both files once and kept as `profile.dat.migrated`.

If no copy of the key file can be read, the history is never replaced silently: the problem list explains it and offers **Start with an empty history…**, which moves the old history, its key files and the default image folder into `unreadable-<date>` in the data folder. A history written by a newer version asks for an update instead.

## Using the shelf

Use **Alt+Win+V** (or the shortcut chosen in Settings) to open the shelf on the monitor under the pointer, or use the tray icon; either way it pastes into the last window you used. The shortcut always responds: while a Draupnir dialog is open it brings that dialog forward, and it opens the shelf after a running paste. Settings is an ordinary window. If the shortcut cannot be registered, the problem list says so. Run the CLI from the same signed-in user session. Set up [optional history sync](../docs/sync.md) from Settings.

Tabs run All · Pinned · boards · Staged · Private · Vault · Archive · Activity; Ctrl+PgUp and Ctrl+PgDn switch them. The shelf keeps the selected clip selected while the history changes, and shows **N new** instead of reordering the cards; select it or press F5 or Ctrl+R to show them. More cards load as you scroll. Ctrl+C copies the selected clip (concealed for Private and Vault clips) unless the search box has a selection. Delete removes it with **Undo** (Ctrl+Z) for five seconds; closing the shelf or switching tabs makes it final. Shift+F10 or the menu key opens its actions. **Delete last item…** in the tray menu deletes the newest clip after a confirmation. Card dots use the macOS hue hash of the device label, so a device has the same colour on both desktops.

- **Private** clips appear as "•••••• · N characters · Possible secret" with **Show**/**Hide** (Ctrl+Y), **Not a secret…**, **Move to Vault**, Copy (concealed) and Paste. A copy that becomes private or goes to the vault says so once.
- **Pin or label…** sets the pin and board label in one dialog, without authentication. Labels follow the core's rules: at most 128 bytes, not a built-in tab name (all, pinned, staged, private, vault, archive, activity); the core also refuses credential-like labels. In Pinned and board tabs, **New prefill…** (Ctrl+N) saves typed text with an optional label, pinned by default.
- **Send to agent** appears only for clips the core can share (not images, files or private clips) and answers in the status line.
- **Vault** shows its entry count without authentication. Opening it asks once; the key then stays until 60 seconds after the shelf hides, the session locks or the computer sleeps, and the shelf reopens on the Vault meanwhile. **Generate password** offers 16–64 characters (24 in bold); the new password is selected, so Enter pastes it and Ctrl+C copies it as often as needed in that time. Cards say "Generated password" or "Protected kind".
- **Archive** searches expired clips in the archive index, including image text, with **Restore to history** and **Delete from archive…** (confirmed). When the archive drive is unplugged it says "Archive storage is not connected"; search still works and restoring waits.
- **Activity** lists agent slots (concealed ones marked) and agent requests with their item and outcome, and offers **Revoke agent access**.

The shelf, Settings and every dialog are kept out of screenshots, as on macOS. If Windows refuses that for the shelf, a problem says so, and the Vault and **Show** stay closed.

## Pasting and copying

Enter pastes the selected clip into the window you were using, then puts the previous clipboard back. The clip is offered with delayed rendering, Ctrl+V is typed with the key that types "v" in that window's keyboard layout, and the previous clipboard returns 150 ms after the window asks for the clip (or after 2 seconds if it never asks). Everything on the previous clipboard comes back as it was, other apps' markers included, except formats Windows re-creates by itself and OLE plumbing; the restore stays out of Windows clipboard history and Cloud Clipboard. If something on it cannot be read back, or it holds more than 64 MiB, the shelf says so, and a second Enter pastes and leaves the clip on the clipboard. Images paste as PNG and CF_DIBV5.

If the window cannot take the paste (it runs as administrator, it lost focus, or Windows blocks the keystroke), the clip is copied instead and a notification says "Ready to paste: press Ctrl+V". **Copy** makes an ordinary copy. Private and Vault clips are pasted single-use and kept out of clipboard history; their Copy clears itself after 60 seconds if it is still on the clipboard, and nothing is restored over it.

An agent `paste-once` never activates a window and refuses instead of copying: `refused` for an elevated or changed target or a clipboard that cannot be put back, `busy` while another app holds the clipboard, `expired` after the request deadline.

Copies made in other apps are saved unless the app is excluded in Settings (common password managers are excluded by default) or marks the copy as excluded. Copies made in Draupnir's own windows are never saved. **Pause capture in full-screen apps** (off for new profiles; existing profiles keep their setting) uses the full-screen state Windows reports for games, videos and presentations. Copies that could not be saved are counted in the problems list.

Images are saved as the app copied them (PNG, JPEG or WebP; bitmaps become PNG), reduced to 24 megapixels and 25 MiB when larger, with a preview of at most 512 px. A short-lived worker process decodes them, then reads their text for search. If the text cannot be read (OCR fails or takes over 20 seconds), the image is still saved but kept on this computer only, masked, and the problems list says why. Images waiting to be read may total 128 MiB; images copied beyond that are skipped and counted. Images synced without a preview get one the first time the shelf shows them.

## Sync

Settings › Sync creates the first device's enrollment for a self-hosted Worker (its fingerprint stays available there until the device is paired) or joins with a pairing code. **Pair another device** shows a one-time code as a QR code only, with the minutes left of its ten; **Copy pairing code** puts it on the clipboard concealed for 60 seconds. Joining keeps the configuration the core returns, never the code. The device list shows each device's name, when it was last seen and which one is this device, each with **Revoke…**; revoking this device also forgets its pairing. **Forget pairing on this device** drops the local account binding so the device can be paired again; its credential stays valid on the relay until another device revokes it. When the relay rejects this device, sync stops and the problem list says it was revoked, with **Forget pairing…**.

Sync runs when the shelf opens, about two seconds after a clip changes here, on resume and every 60 seconds, never two at once; a request that arrives during a sync runs right after it. Failures retry after 30 seconds, doubling to 15 minutes, and a relay's Retry-After is honoured. Maintenance (`maintain`) runs at startup and hourly, and again a second later while it reports more work. The problems of each sync and maintenance reply stay listed until a later reply no longer reports them; an overdue archive says how many days remain before the relay deletes unconfirmed items, and is announced once.

## Settings

Each control applies when it changes. The problem list at the top shows each problem's code, message and action, as the tray menu does.

- **Drawer shortcut:** the macOS presets with ⌘ as Win and ⌥ as Alt (Alt+Win+V, Shift+Win+V, Ctrl+Alt+V, Alt+Win+C, Ctrl+Shift+V), or **Record shortcut…**: the next key press with Ctrl, Alt or Win and a letter, digit or F1–F11. Esc cancels; the current shortcut is off while recording. Shift alone is refused, so typing a capital letter never opens the shelf. Letters follow the keyboard layout. A shortcut Windows refuses keeps the old one and says why.
- **Device label** (1–80 bytes) and **excluded apps** apply when their field loses focus or Settings closes.
- **Retention** has its own **Apply** and asks first only when it shortens history.
- **Storage** shows the image and archive folders last applied here; the core cannot report its own yet. **Change…** picks a local folder and, after a confirmation and an identity check (the vault's Windows Hello or password, else the Windows password), the core copies and verifies the files before it switches. **Turn off…** disables an archive that holds nothing. Problems the switch reports follow "Storage folders updated." **Allow CLI archive access for 15 min** asks for the same check.
- Agents' `config` reply also carries `shortcut` (the registered one, or empty) and `capturePaused`, as on macOS.

## Sign-in and PATH

Settings › General › **Start with Windows** writes or deletes `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Draupnir.Paste`, the quoted path of the running `Draupnir.Paste.exe` (for an install, `current\Draupnir.Paste.exe`, which stays put across updates). The box shows the registry's state, not a saved setting. When Task Manager › Startup apps has turned it off, the box is disabled and says so; Draupnir never overrides that. A value that starts another copy shows as off.

Velopack's install and update hooks add the install's `current` folder, which holds `draupnir.exe`, to the user `PATH` (`HKCU\Environment\Path`). They compare entries without letter case, quotes or a trailing backslash, after expanding variables. Other entries, unexpanded variables and the value's type stay as they were. They then broadcast the change. The uninstall hook removes that entry, a Run value that starts this copy, and the OCR identity package; it attempts every step and reports any that failed. At startup, an installed (not portable) copy whose folder is on neither the user nor the machine `PATH` lists a problem with **Add CLI to PATH**.

## Updates

Update checks use the Ed25519 key that the build embeds as the `UpdatePublicKey` assembly metadata, read at build time from `assets/update-public-key-windows.txt` ([update trust](../docs/releases.md#update-trust)). A build without a valid key, or a copy that Velopack's setup did not install (a portable copy included), never checks; Settings disables the update controls and says why. The app fetches `releases.win.json` and its `.sig` from the latest GitHub release and verifies the signature over the raw bytes before parsing. It offers only the newest `Draupnir.Paste` full package above the installed version, and the feed entry must have a release version, a bare `.nupkg` file name, a SHA-256 and a size of at most 512 MiB. A malformed entry rejects the whole feed. The package and its `.sig` come from that version's release. Before Velopack moves or opens the package, the app checks its size, SHA-256 and signature, then the manifests inside it: the root `Draupnir.Paste.nuspec` and `lib/app/sq.version` must both name `Draupnir.Paste` at the version the signed feed lists, and the package may hold no other `.nuspec`. The feed with its signature must arrive within a minute, the package with its signature within 30 minutes. Velopack never applies a downloaded package at startup, and an existing copy of the package is downloaded again rather than trusted. Right before applying, the app verifies the staged package again and refuses one it did not download and verify in the same check. Any failed check or missed deadline deletes the download, keeps the installed version and lists a problem naming what failed, with **Check again**. A feed problem clears on the next good feed check; a package problem clears only when a package passes, or when no update is offered any more. These checks protect against a tampered release or download, not against another program running as the same Windows user, which can change the installed app itself. Ed25519 comes from BouncyCastle, as .NET 10 has none.

## Problems

Failures that need attention are listed in the tray menu, above the commands, and at the top of Settings, each with its action. The tray icon shows a badge while any exist. Each new problem raises one notification, sync failures only after six hours and storage problems after a day.

## OCR and verification

Unsigned builds run [local Tesseract OCR](IO/OCR-NOTICES.md) in a short-lived worker. To enable native Windows OCR, pass `-IdentityCertificateThumbprint` to the packaging script with a trusted code-signing certificate available in the current user's personal store and Windows SDK MakeAppx and SignTool on PATH. This signs the optional external-location identity package only. The identity is registered at app startup. OCR workers started after successful registration can use Windows.Media.Ocr. No model downloads occur at runtime.

The synthetic `--test-ocr` mode captures a generated bitmap through the image worker and checks its OCR text, stored PNG, preview and paste conversion. It and `--benchmark` run on the published executable without opening the real profile or reading the clipboard. The latter creates a synthetic encrypted database and measures opening and hiding the shelf. It writes `result.txt` under a unique temporary benchmark directory and exits nonzero over 100 MiB working set. This measures the WPF and SQLCipher baseline, excluding the live listener, tray, IPC, sync and OCR. Windows CI runs these checks. `IO/Tests` exercises the real clipboard and agent pipe only when `DRAUPNIR_DISPOSABLE_RUNNER=1`, which the CI Windows job sets, because it briefly replaces the clipboard; it refuses to start over a clipboard it could not put back. Interactive focus restoration, elevation, clipboard exclusions, OS password authentication, screen capture exclusion and signed package registration also require verification on a Windows desktop.
