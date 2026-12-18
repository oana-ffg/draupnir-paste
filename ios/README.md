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

Preparation builds the static Rust library and opaque app icon, then generates the project. Rerun after changing the core, source file list or project specification. For an Apple Silicon simulator build, install the `aarch64-apple-ios-sim` Rust target and use `ios/prepare.sh simulator`.

The host suite uses synthetic data in temporary folders. It compiles `HistoryModel` and `SyncCoordinator` with a manual clock, a scripted bridge and fake authentication, pasteboard and phone services. Tests cover late authentication, interrupted pairing changes, relay deadlines across restarts and background refresh consent. Other checks exercise real Swift-to-Rust calls, migration from the frozen old share writer, encrypted streaming, import races, images and OCR, keyset paging and the private sync queue exclusion. No device, Keychain credentials or running Worker are needed.

For a signed development build, select the same development team under **Signing & Capabilities** for both targets in Xcode. Verify the App Group on each target and allow Xcode to refresh the development profiles. If signing reports a mismatched entitlement, confirm the group in this editor for each target before rebuilding. Generated project changes are local. Developers using their own team must choose unique bundle identifiers, an App Group and a shared Keychain group consistently across [project.yml](project.yml), [entitlements](Shared/Draupnir.entitlements), [app settings](App/Info.plist) and [extension settings](Share/Info.plist).

## Capture and review

1. Open Draupnir once to initialize device-only Keychain keys for history and the outbox. The extension can access the outbox key, encrypted shares and the opaque pairing generation. History, its encrypted attachment spool and the sync pairing stay in the app.
2. Tap **Paste** or use the Share sheet for text, a web link or up to ten still images. The extension streams image files and checks headers without decoding the pictures. It accepts PNG, WebP, JPEG and HEIC/HEIF stills. Animated PNG and WebP are refused. Each attachment is encrypted separately in authenticated chunks, up to 1 MiB of UTF-8 text or 64 MiB per image. A partial receipt identifies which items were queued. Closing the sheet leaves those copies in the queue.
3. The app imports, recognizes text on device and checks for possible secrets. It validates image dimensions before decoding and refuses images above 100 megapixels. The storage ceiling is 25 MiB and 24 megapixels. Every image, including a JPEG, is [re-encoded from a single upright sRGB raster](../docs/ios.md) without source metadata, an embedded thumbnail or trailing video. Conversions use a working image of at most 12.5 megapixels. Photos become JPEG, other pictures PNG when possible, with a JPEG fallback. OCR uses a rendition up to 2,560 pixels on its longest side. Failed or oversized OCR leaves the clip private.
4. **Settings** lists failed shares individually for retry or confirmed discard. Two interrupted attempts put a share on hold until **Try again**. The app cleans up partial copies once they are an hour old. Removing a failed share never removes a completed clip from history.
5. The **Private** board has no search field. Possible secrets stay masked and out of search and sync. **Inspect** shows the full text or zoomable image. Inspecting or copying a private clip uses Face ID, Touch ID or the passcode once per visit. Backgrounding or losing protected data closes that visit. Only one scene is supported. A private copy is local to this device and expires after one minute. After review, **Not a secret** moves the clip to ordinary history, where eligible content can sync. Detection can miss sensitive content.
6. Each new share records an authenticated format version and an opaque pairing generation. Unversioned shares have no recorded privacy verdict and import as private, preserving their date. A batch that started before a pairing change or without a generation waits under **Shares from before a pairing change**. Keep it as private or discard it.
7. Tap a card to copy, or use its menu to inspect, copy plain text, strip markup, pin, assign a board label or delete. A label such as **#private** is distinct from the **Private** board. The app checks for a stored preview before loading an original to make one. Previews are at most 512 pixels per side. The decoded cache has a 32 MiB budget and rechecks privacy on hits. Memory pressure and backgrounding clear the cache.

If a nonempty history database has lost its key, retry first. **Move history aside** requires confirmation and a second key check. It renames the entire encrypted history directory, including SQLite sidecars, images and `history.db.spool`, before starting fresh. The preserved copy still needs its original key. A locked device, a Keychain error or a newer schema does not qualify for this recovery.

## Sync

Cloud sync starts off. Create a one-time code on your own desktop, then choose **Settings → Pair → Scan pairing code** or enter the code within ten minutes. Check the HTTPS relay address before confirming. This device generates a credential and registers its digest. The app saves the returned configuration in its private Keychain group. **Restore** accepts a reusable recovery configuration. Every copy shares the same device identity and revocation affects them all. For a new phone use **Pair**.

Turning sync off keeps the pairing and stops automatic relay requests. **Check devices on relay** makes an explicit request even while paused. Check the ID suffix before revoking a device. **Forget pairing on this device** removes the local pairing. The credential stays valid on the relay until revoked there. That account's history stays local and unsent changes wait until you rejoin it. Eligible clips captured while unpaired can go to the next account you join.

Pairing changes, relay deadlines and stops are recorded in an app-private, protected file outside history. It contains no credentials. Interrupted local cleanup is retried when the app opens. If setup failed after a registration, retry the same one-time code while valid. Check for an unused registration on another device before abandoning setup. Recovery never automatically revokes a device.

The [sync protocol](../docs/sync.md) runs on activation, about two seconds after local changes, every minute while enabled and from **Sync now**. While the relay has more, the next call follows within a second. The toolbar shows progress. While a device far behind catches up, newest first, history shows a **Loading older items…** row above the clips that may still be missing (on every board except Private). The list reloads after each successful sync. A relay pause applies to automatic sync and **Sync now** across relaunches, for up to an hour. An explicit device check or revocation remains available during that pause. A busy core retries after five seconds. Other transient sync failures back off from 30 seconds to 15 minutes. Returning or pulling to refresh resets transient backoff. Authorization, account, key and protocol stops survive until a successful deliberate **Sync now** or removal of the pairing. While sync is off, **Check devices on relay** can also clear a protocol stop after an update. Resolve the cause before retrying.

History counts problems and Settings shows codes, recovery actions and the latest sync health separately from connection errors. This is in-app reporting. The app requests no system notification permission. It runs maintenance hourly in the foreground and opportunistically in background refresh, continuing while batches remain. A detected clock discrepancy pauses local expiry. An overdue archive warning shows the remaining grace period at the last report. Failed attachment transfers retry individually, with waits up to 64 minutes. Metadata edits can reuse verified content, but first-time originals can still download on cellular.

The extension never receives the account key or uploads before classification. It requests a best-effort refresh after queueing a share. The app requests another when it leaves the screen and rechecks consent after import. A refresh handles at most one sync pass through the Rust client. iOS determines whether and when it runs. Expiration cancels further import work, but a blocking Rust request already in flight may finish. Opening the app resumes eligible work. There are no separate background URLSession uploads or push wakeups. Incoming history never replaces the live clipboard.

## Privacy manifests

Both targets include a manifest with no tracking, tracking domains or collected data. The app declares its own defaults (CA92.1) and file metadata inside the app and group containers (C617.1). The Share extension has no declared required-reason APIs. Check both products again with `nm -u` after dependency changes.

**Distribution is on hold.** The bundled SQLCipher uses `statfs` and `fstatfs` to identify filesystems and choose locking behavior. [Apple DTS](https://developer.apple.com/forums/thread/861564) confirms the listed disk-space reasons do not cover this. The former E174.1 declaration described a capacity check that this code does not perform. The manifest now leaves the reason unresolved. Before distribution, request an approved reason from Apple or qualify a SQLCipher build without these calls and verify encryption, migration and locking again. Do not disable locking.

The owner also needs to determine export classification for the app's cryptography, including its own end-to-end encryption, before setting `ITSAppUsesNonExemptEncryption` or supplying the corresponding documentation. An unsigned build does not verify signing, privacy compliance or export classification.
