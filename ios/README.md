# Draupnir for iOS

The SwiftUI companion runs on iOS 17 and later. It links the [Rust bridge](../docs/bridge.md) directly. There is no clipboard watcher, custom keyboard or password generator on iOS.

## Build and test

Use Xcode with the iOS SDK, a current stable Rust toolchain and XcodeGen on macOS. Run these commands from the repository root.

```sh
rustup target add aarch64-apple-ios
ios/prepare.sh
ios/test.sh
xcodebuild -project ios/Draupnir.xcodeproj -scheme Draupnir -configuration Release \
  -destination 'generic/platform=iOS' -derivedDataPath ios/DerivedData CODE_SIGNING_ALLOWED=NO build
```

Preparation builds the static Rust library and opaque app icon, then generates the project. Rerun after changing the core, source file list or project specification. For an Apple Silicon simulator build, install the `aarch64-apple-ios-sim` Rust target and use `ios/prepare.sh simulator`. The host tests exercise encrypted streaming, corruption, limits, pairing URL validation, background refresh consent and lock handling, cancellation, and the Swift-to-Rust import, classification, search, editing and deletion paths with synthetic data. They do not require a device, Keychain credentials or a running Worker.

For a signed development build, select the same development team under **Signing & Capabilities** for both targets in Xcode. Verify the App Group on each target and allow Xcode to refresh the development profiles. If signing reports a mismatched entitlement, confirm the group in this editor for each target before rebuilding. Generated project changes are local. Developers using their own team must choose unique bundle identifiers, an App Group and a shared Keychain group consistently across [project.yml](project.yml), [entitlements](Shared/Draupnir.entitlements), [app settings](App/Info.plist) and [extension settings](Share/Info.plist).

## Capture and sync

1. Open Draupnir once to initialize device-only Keychain keys for history and the outbox. The Share extension can access only the outbox key.
2. Tap **Paste** to import explicitly, or share text, a web link or still images to Draupnir. Each attachment is encrypted separately in authenticated chunks before becoming visible to the importer. The extension streams image files without decoding them.
3. Return to the app for import, on-device OCR and sensitivity checks. Text is limited to 1 MiB. Images are limited to 25 MiB, 24 megapixels and 16,384 pixels per side. PNG and WebP retain original bytes. JPEG and HEIC/HEIF stills are converted to PNG and must fit the same byte limit. Failed imports stay encrypted for retry or explicit discard in Settings. Potential secrets remain encrypted locally for individual review and confirmed discard in Settings. The review shows only source, type and date. No flagged content enters history or sync. Detection is imperfect.
4. Image cards load local previews up to 640 pixels on the longest side as they come into view. Tap a history card to copy the stored original to this device. Use its menu to copy plain text, strip markup, pin, assign a board label, or delete.
5. Cloud sync starts off. To opt in, use **Settings → Scan pairing code** with a code generated on your own desktop, check the exact HTTPS Worker address and explicitly confirm. The pairing secret is stored in this device’s Keychain. Turning sync off retains the credential. Revoking this device also asks the Worker to revoke its credential and removes the pairing locally on success.

The [sync protocol](../docs/sync.md) runs in the foreground on activation, after edits and periodically while enabled. The extension never receives the account key or uploads before classification. After a share, the extension requests a best-effort app refresh. With cloud sync enabled the app also requests periodic refreshes. The app reschedules while locked, keeps Keychain access restricted to the unlocked device and rechecks consent after import. A refresh handles at most one sync pass through the same Rust client. iOS determines whether and when it runs. Expiration cancels further import work, but a blocking Rust request already in flight may finish. Opening the app always retries pending work. There are no separate background URLSession uploads or push wakeups. Incoming history never replaces the live clipboard.
