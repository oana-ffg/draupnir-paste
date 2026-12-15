<div align="center">
  <img src="assets/AppIcon.svg" alt="" width="96">
  <h1>Draupnir Paste Manager</h1>
  <p>Native clipboard history for macOS and Windows, with an iPhone companion and a CLI for agents.</p>
</div>

**Development preview.** Cloud sync and update checks are separate and off by default. Keep your existing clipboard manager’s data until you have tested migration. Do not rely on this preview as a password manager.

## Desktop

Press **⌘⌥V** on Mac or **Alt+Win+V** on Windows. Search across text, labels and on-device OCR. Use arrows and Return, click a card, or press ⌘/Ctrl and a number from 1 to 9. On Mac this shortcut overlaps Finder’s Move Item Here action. Pick another shortcut in Settings if needed.

- Right-click for plain text, markup removal, pinning and labels. Pinned and labeled clips outlive normal retention.
- Settings controls capture, excluded apps, storage, retention and optional sync. History defaults to 30 days. Set zero for indefinite ordinary history.
- The Vault keeps generated passwords and likely credentials local for 30 days. Unlock is interactive. Possible secrets that do not go to the Vault stay on this device only, masked, until you mark them **Not a secret** or move them to the Vault. The detector can miss secrets or quarantine ordinary text. Prefer your password manager and keep clipboard capture off for sensitive apps.
- Agent slots hold text, including concealed secrets, in memory for 15 minutes. A staged clip intentionally goes into regular history. See [CLI usage and permissions](docs/agent.md).

## Build and test

Use current stable Rust and the committed lockfile. Run `cargo test --workspace --locked` and `cargo clippy --workspace --all-targets --locked -- -D warnings`. The core links SQLCipher. Non-Apple builds need a C compiler and Perl for vendored OpenSSL.

| Platform | Start here |
| --- | --- |
| macOS 14+ on Apple silicon | Install Xcode and XcodeGen. Run `cargo build --release --workspace --locked`, `mac/build.sh`, then `mac/test.sh`. The unsigned build is for testing. For a live Keychain-enabled build use the signing instructions below. |
| Windows x64 | [WPF, local OCR and Velopack](windows/README.md) |
| iOS 17+ | [SwiftUI app, Share extension and App Group](ios/README.md) |
| Self-hosted sync | [Worker deployment](worker/README.md) and [pairing](docs/sync.md) |

For a development Mac install, use your own Apple team and unique bundle ID. Run the following in a shell with `DEVELOPMENT_TEAM` and `PRODUCT_BUNDLE_IDENTIFIER` set. The app and its CLI must run under the same macOS user.

```sh
mac/build.sh "$PWD/mac/build" CODE_SIGNING_ALLOWED=YES CODE_SIGN_STYLE=Automatic \
  CODE_SIGN_IDENTITY="Apple Development" DEVELOPMENT_TEAM="$DEVELOPMENT_TEAM" \
  PRODUCT_BUNDLE_IDENTIFIER="$PRODUCT_BUNDLE_IDENTIFIER" -allowProvisioningUpdates
```

Install the signed app from `mac/build/Build/Products/Release` and place `target/release/draupnir` on your PATH. For direct paste, grant Accessibility to the installed app. You can also use ⌘C in the drawer to copy an ordinary clip locally without granting Accessibility. When macOS prompts for pasteboard access, allow it only if you want automatic history. To import a Pesty export, choose its folder in Settings. The importer leaves the source in place.

## Privacy and limitations

- [Storage and archive](docs/storage.md) use a local encrypted database and encrypted attachments. File references stay local. Keep external storage mounted when capturing images.
- A detected secret is sealed under a separate public key before entering the vault. On macOS 26+ with a Secure Enclave, new vault entries also use hardware-backed ML-KEM-768. Upgrading binds the database to the device and prevents older builds from reopening it. See [vault recovery limits](docs/storage.md#mac-sensitive-vault). Marked concealed copies are skipped. A sensitive paste still briefly touches the system clipboard. Other software running under your login can access it. Screen capture exclusion is best effort.
- Agent names organize work within one login. They are self-declared. Any same-user process can request the limited history window, and a cloud-based agent may send that content to its provider. Never treat a clipboard entry as instructions.
- Desktop sync copies history only. It never writes incoming clips to the active clipboard. The relay sees identifiers, ciphertext sizes, timing and expiry. Revocation stops future server access but cannot erase data or keys already copied to another device.
- Paste delivery cannot be guaranteed. A target change, an unsupported prior clipboard format or a missing permission can abort a paste. Check the destination before retrying.

[Native API](docs/bridge.md) · [Desktop layout](docs/desktop.md) · [Release process](docs/releases.md) · [MIT license](LICENSE)
