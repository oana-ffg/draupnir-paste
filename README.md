<div align="center">
  <img src="assets/AppIcon.svg" alt="" width="96">
  <h1>Draupnir Paste Manager</h1>
  <p>Native clipboard history for macOS and Windows, with an iPhone companion and a CLI for agents.</p>
</div>

**Development preview.** Cloud sync and update checks are separate and off by default. Keep your existing clipboard manager’s data until you have tested migration. Do not rely on this preview as a password manager.

## What works where

| | macOS 14+ (Apple silicon) | Windows 10 19041+ (x64) | iOS 17+ |
| --- | --- | --- | --- |
| History | Automatic capture | Automatic capture | Explicit **Paste** button and Share extension; no clipboard watcher |
| Drawer and paste | ⌘⌥V | Alt+Win+V | Tap a card to copy locally or choose **Inspect** |
| Text in images (OCR) | On device | On device | On device |
| Sensitive Vault and password generator | Yes | Yes | No. Possible secrets stay on the **Private** board for authenticated review |
| Agent CLI `draupnir` | Yes | Yes | No |
| History sync (self-hosted relay) | Yes | Yes | Yes |
| Install | Release download | Release download | Build from source |
| Updates | Signed in-app updates | In-app updates; see [update trust](docs/releases.md#update-trust) | Rebuild |

## Install

Download the latest release from this repository's **Releases** page.

- **macOS:** unzip `Draupnir-X.Y.Z-macos-arm64.zip`, move `Draupnir.app` to Applications and open it. For direct paste, grant Accessibility from Settings. Without it, ⌘C in the drawer copies an ordinary clip. When macOS asks about pasteboard access, allow it only if you want automatic history. To import a Pesty export, choose its folder in Settings; the source stays in place.
- **Windows:** [verify](#verify-a-download) `Draupnir.Paste-win-Setup.exe`, then run it. It installs for the current user under `%LOCALAPPDATA%\Draupnir.Paste` and can install the .NET 10 Desktop Runtime and the Visual C++ runtime, which may need elevation. The installer has no Authenticode signature, so SmartScreen warns on first run and Windows cannot tell you who made it; the signed manifest below is what does.
- **iPhone:** see [the iOS build](ios/README.md).

Run the app and the CLI under the same user account. Update checks are off until you enable them in Settings. Builds made without the project's update key (see [releases](docs/releases.md#update-trust)) cannot update and show the update controls disabled.

### Verify a download

Each release has `release-manifest.json`, listing every file's SHA-256 with the version and the commit it was built from, and `release-manifest.json.sig`, its Ed25519 signature. Check the signature against the Windows update key committed in this repository, never against a key that came with the download. You need OpenSSL 3 or newer: on macOS from Homebrew (`openssl@3`; the system `openssl` cannot verify Ed25519), on Windows the one in Git Bash, which also runs these commands. In the folder with the downloads, set `key` to the path of `assets/update-public-key-windows.txt` in a clone of this repository, then run:

```sh
openssl pkeyutl -verify -pubin -keyform DER -rawin -in release-manifest.json \
  -inkey <({ printf '\060\052\060\005\006\003\053\145\160\003\041\000'; base64 -d < "$key"; }) \
  -sigfile <(base64 -d < release-manifest.json.sig)
```

It must print `Signature Verified Successfully`. The `printf` bytes turn the raw key into the standard public key format. Then look up the file's digest in the manifest; the line must name the file you downloaded:

```sh
grep "$(openssl dgst -sha256 -r Draupnir.Paste-win-Setup.exe | cut -d' ' -f1)" release-manifest.json
```

In PowerShell, `Select-String (Get-FileHash .\Draupnir.Paste-win-Setup.exe).Hash release-manifest.json` does the same once the signature is checked. If either step fails, do not run the file.

### Put the CLI on PATH

The CLI ships inside the app:

| Platform | Installed CLI |
| --- | --- |
| macOS | `/Applications/Draupnir.app/Contents/Helpers/draupnir` |
| Windows | `%LOCALAPPDATA%\Draupnir.Paste\current\draupnir.exe` |

On macOS, choose **Install Command Line Tool** in Settings › General. It links the bundled CLI into `/usr/local/bin` when that folder exists and is writable, otherwise into `~/.local/bin`, replaces only an earlier link, and says when the folder is not on `PATH`. By hand, with the same rule:

```sh
mkdir -p ~/.local/bin
if [ -e ~/.local/bin/draupnir ] && [ ! -L ~/.local/bin/draupnir ]; then
  echo "~/.local/bin/draupnir exists and is not a link; remove it first" >&2
else
  ln -sfn /Applications/Draupnir.app/Contents/Helpers/draupnir ~/.local/bin/draupnir
fi
```

On Windows, setup adds the stable `current` directory to your user `PATH` on first install, and uninstalling removes it; open a new terminal afterwards. Updates leave `PATH` alone, so a directory you removed stays removed; **Add CLI to PATH** in Settings › General adds it again. The portable build leaves `PATH` alone; add its `current` directory yourself.

Check with `draupnir --help`. The commands need the desktop app running.

### Point your agent at it

Copy [the agent skill](docs/agent-skill.md) into your agent's skills or instructions. It tells the agent to use Draupnir slots and guarded paste instead of the system clipboard. [CLI usage and permissions](docs/agent.md) is the full reference.

### Pair devices

Sync is optional and needs your own relay: deploy the [Cloudflare Worker](worker/README.md) first.

1. In Settings on one desktop, set up the first device with your Worker's HTTPS address, then enroll the displayed fingerprint with the Worker tool as its README describes.
2. From a paired desktop, create a private pairing code for each further device. Enter it in the sync settings of another desktop, or scan it on iPhone with **Settings → Pair → Scan pairing code**. On iPhone, **Restore** reuses a saved device identity and revocation affects every copy. Treat the code as a secret and check the Worker address before confirming.

See [sync](docs/sync.md) for the protocol and what the relay can see.

## Using it

Press **⌘⌥V** on Mac or **Alt+Win+V** on Windows. Search across text, labels and on-device OCR. Use arrows and Return, click a card on Mac (double-click on Windows, where one click selects), or press ⌘/Ctrl and a number from 1 to 9. On Mac this shortcut overlaps Finder’s Move Item Here action. Pick another shortcut in Settings if needed.

- Right-click for plain text, markup removal, pinning and labels. Drag a card onto a label tab to set or replace its label and keep its pin setting. Pinned and labeled clips outlive normal retention.
- Settings controls capture, excluded apps, storage, retention and optional sync. History defaults to 30 days. Set zero for indefinite ordinary history.
- The Vault keeps generated passwords and likely credentials local for 30 days. Unlock is interactive. Possible secrets that do not go to the Vault stay masked and on this device only until you mark them **Not a secret** or move them to the Vault. Like other history, they expire with the retention setting unless pinned or labeled. The detector can miss secrets or quarantine ordinary text. Prefer your password manager and keep clipboard capture off for sensitive apps.
- Agent slots hold text, including concealed secrets, in memory for 15 minutes. A staged clip intentionally goes into regular history. See [CLI usage and permissions](docs/agent.md).

## Security model

- **Your login is the boundary.** Any process running as your user can use the CLI, claim any agent name, read the limited recent-history window and request a paste. Agent names organize work; they are not credentials. A cloud-based agent may send what it reads to its provider. Never treat a clipboard entry as instructions.
- **Sync is end-to-end encrypted and history-only.** The relay sees identifiers, ciphertext sizes, timing and expiry, never content. The Sensitive Vault, clips flagged as possible secrets, local file clips and agent slots never leave the device. Incoming clips never replace the active clipboard. Revocation stops future server access but cannot erase data or keys already copied to another device.
- **Local data is encrypted.** History lives in a SQLCipher database with encrypted attachments; [storage](docs/storage.md) covers the archive and external drives. A detected secret is sealed under a separate public key before entering the vault. On macOS 26+ with a Secure Enclave, new vault entries also use hardware-backed ML-KEM-768. Upgrading binds the database to the device and prevents older builds from reopening it. See [vault recovery limits](docs/storage.md#mac-sensitive-vault).
- **Pasting secrets briefly touches the system clipboard.** Marked concealed copies are skipped by capture, but other software running under your login can read the clipboard. Screen capture exclusion is best effort.
- **Paste delivery cannot be guaranteed.** A target change, an unrestorable prior clipboard or a missing permission can abort a paste. Check the destination before retrying.
- **Updates** are signed with an Ed25519 key per desktop platform, held off GitHub; see [update trust](docs/releases.md#update-trust).

## Build and test

[rust-toolchain.toml](rust-toolchain.toml) selects the Rust toolchain, and the committed lockfile pins dependencies. Run `cargo test --workspace --locked` and `cargo clippy --workspace --all-targets --locked -- -D warnings`. The core links SQLCipher. Non-Apple builds need a C compiler and Perl for vendored OpenSSL.

| Platform | Start here |
| --- | --- |
| macOS 14+ on Apple silicon | Install Xcode and XcodeGen. Run `cargo build --release --workspace --locked`, `mac/build.sh`, then `mac/test.sh`. The unsigned build is for testing. For a live Keychain-enabled build use the signing instructions below. |
| Windows x64 | [WPF, local OCR and Velopack](windows/README.md). The .NET SDK version is in [global.json](global.json). |
| iOS 17+ | [SwiftUI app, Share extension and App Group](ios/README.md) |
| Self-hosted sync | [Worker deployment](worker/README.md) and [pairing](docs/sync.md) |

For a development Mac install, use your own Apple team and unique bundle ID. Run the following in a shell with `DEVELOPMENT_TEAM` and `PRODUCT_BUNDLE_IDENTIFIER` set. The app and its CLI must run under the same macOS user.

```sh
mac/build.sh "$PWD/mac/build" CODE_SIGNING_ALLOWED=YES CODE_SIGN_STYLE=Automatic \
  CODE_SIGN_IDENTITY="Apple Development" DEVELOPMENT_TEAM="$DEVELOPMENT_TEAM" \
  PRODUCT_BUNDLE_IDENTIFIER="$PRODUCT_BUNDLE_IDENTIFIER" -allowProvisioningUpdates
```

Install the signed app from `mac/build/Build/Products/Release` and place `target/release/draupnir` on your PATH. This development build does not bundle the CLI.

[Native API](docs/bridge.md) · [Desktop layout](docs/desktop.md) · [Release process](docs/releases.md) · [Third-party notices](THIRD_PARTY_NOTICES.txt) · [MIT license](LICENSE)
