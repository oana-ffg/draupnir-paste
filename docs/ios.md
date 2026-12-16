# iOS

## Pairing recovery

If Keychain cannot decode the pairing, history expiry and attachment cleanup pause to protect synced clips. Restart the iPhone, then choose **Check sync storage again** in Settings. If the error persists, **Forget pairing** asks for confirmation before deleting the local credential. The app records the decision before unbinding the account. History stays on the phone, unsent changes wait for the same account, and maintenance resumes. Revoke the old identity from another device if needed.

Only [errSecDecode](https://developer.apple.com/documentation/security/errsecdecode) indicates a decoding failure. It must recur on confirmation with protected data available. A locked phone, denied interaction or any other Keychain read error blocks this recovery.

## Image capture

The [iPhone app](../ios/README.md) imports the primary still from a shared photo. It applies orientation, draws the pixels into a new sRGB image and encodes a fresh file. This removes source profiles, EXIF thumbnails that might show uncropped content and video or audio appended to a JPEG. The original encrypted share stays in the queue until import succeeds or you discard it.

JPEG encoding is lossy. Capture uses the encoded bytes for duplicate detection. Two files that decode to the same picture can produce different digests across encoders or app versions. Capturing a photo again after upgrading can therefore create a second clip. Existing history is not rewritten.
