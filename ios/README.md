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

Preparation builds the static Rust library and opaque app icon, then generates the project. Rerun after changing the core, source file list or project specification. For an Apple Silicon simulator build, install the `aarch64-apple-ios-sim` Rust target and use `ios/prepare.sh simulator`. The host tests use synthetic data in temporary folders. They cover encrypted streaming, corruption, limits and stale-copy cleanup, accepted and refused share types, image conversion (HEIC, located JPEG, oversized and noisy photos, OCR failure), previews and their memory bound, pairing codes, sync retry rules, background refresh consent and lock handling, and the Swift-to-Rust import, migration of earlier shares, keyset paging, private clips staying out of the sync queue, editing and deletion. They do not require a device, Keychain credentials or a running Worker.

For a signed development build, select the same development team under **Signing & Capabilities** for both targets in Xcode. Verify the App Group on each target and allow Xcode to refresh the development profiles. If signing reports a mismatched entitlement, confirm the group in this editor for each target before rebuilding. Generated project changes are local. Developers using their own team must choose unique bundle identifiers, an App Group and a shared Keychain group consistently across [project.yml](project.yml), [entitlements](Shared/Draupnir.entitlements), [app settings](App/Info.plist) and [extension settings](Share/Info.plist).

## Capture

1. Open Draupnir once to initialize device-only Keychain keys for history and the outbox. The Share extension can access only the outbox key.
2. Tap **Paste** to import explicitly, or share text, a web link or up to ten still images to Draupnir. The extension accepts PNG, WebP, JPEG and HEIC/HEIF. It refuses other image formats, such as GIF, before saying anything was saved, and keeps the rest of the share. Each attachment is encrypted separately in authenticated chunks before becoming visible to the importer, up to 1 MiB of text or 64 MiB per image. The extension streams image files without decoding them. The app removes a copy left incomplete by an interrupted share once it is an hour old.
3. Return to the app for import, on-device OCR and sensitivity checks. The core stores images up to 25 MiB and 24 megapixels. Images larger than 100 megapixels are refused before decoding. PNG, WebP and JPEG keep their original bytes when they fit and carry no GPS location. A JPEG with location loses all its metadata except orientation, without re-encoding. HEIC and HEIF become JPEG. Anything over the limits is downscaled: pictures to PNG when that fits, photos and the rest to JPEG. Converted images are upright and carry no metadata. Text recognition runs on a copy of at most 2,560 pixels per side. An image whose text cannot be checked is kept as a private clip. Failed imports stay encrypted and are listed under **Settings → Problems** for retry or confirmed discard.
4. Possible secrets become **private** clips. They never sync, stay masked in History and on the **Private** board, and do not appear in search. Showing, copying or marking one **Not a secret** needs device authentication (Face ID, Touch ID or the passcode) once per visit. A copied private clip stays on this device's pasteboard for one minute. **Not a secret** turns it into ordinary history that syncs. Shares that earlier versions held back for review are imported the first time the app opens, possible secrets among them as private clips. Detection is imperfect.
5. Image cards show the preview stored with each image, at most 512 pixels per side. Images from other devices without a preview get one made once from the original and stored. Decoded previews are held in a 32 MiB memory cache, emptied when Draupnir leaves the screen or memory runs low. Tap a history card to copy the stored original to this device. Use its menu to copy plain text, strip markup, pin, assign a board label, or delete.

## Sync

Cloud sync starts off. To opt in, create a pairing code on your own desktop, then use **Settings → Scan pairing code** or paste the code. A code works once, within ten minutes. Check the exact HTTPS Worker address and confirm. The device credential the relay returns is stored in this device's Keychain. Turning sync off retains it. **Settings → Devices** lists the paired devices with their last contact and revokes any of them, including this one. **Forget pairing on this device** removes the pairing locally only. Use it when this device was revoked or the relay belongs to another account. Its credential stays valid on the relay until another device revokes it. Local history stays.

The [sync protocol](../docs/sync.md) runs in the foreground on activation, about two seconds after local changes, every minute while enabled and from **Sync now**. The toolbar shows progress while it runs. Sync waits as long as the relay asks. If another sync call is running, the next sync follows a few seconds later. A revoked device, another account or unusable settings stop sync until you act. Other failures retry after 30 seconds, doubling to 15 minutes. Returning to Draupnir, pull to refresh and **Sync now** retry at once. Problems from sync, expiry and cleanup, imports and background refresh stay listed in Settings until they clear. The history screen shows how many there are.

The extension never receives the account key or uploads before classification. After a share, the extension requests a best-effort app refresh. The app requests another whenever it leaves the screen. The app reschedules while locked, keeps Keychain access restricted to the unlocked device and rechecks consent after import. A refresh handles at most one sync pass through the same Rust client. iOS determines whether and when it runs. Expiration cancels further import work, but a blocking Rust request already in flight may finish. Opening the app always retries pending work. There are no separate background URLSession uploads or push wakeups. Incoming history never replaces the live clipboard.

## Privacy manifests

Both targets ship a privacy manifest: no tracking, no tracking domains and no collected data. Clips leave the device only end-to-end encrypted, to the relay you paired with. The app declares the required-reason APIs its binary references. The Swift code reads user defaults (CA92.1) and the modification times of its own outbox files (C617.1). The bundled SQLCipher reads its own database files' timestamps (C617.1) and calls `statfs` for the file system's type and read-only flag (E174.1, the closest listed reason). The extension references none. After changing dependencies, check the built binaries with `nm -u` before release. The export compliance key (`ITSAppUsesNonExemptEncryption`) is not set. The app uses its own end-to-end encryption, so the answer needs the owner's export classification.
