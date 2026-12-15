# iOS image capture

The [iPhone app](../ios/README.md) imports the primary still from a shared photo. It applies orientation, draws the pixels into a new sRGB image and encodes a fresh file. This removes source profiles, EXIF thumbnails that might show uncropped content and video or audio appended to a JPEG. The original encrypted share stays in the queue until import succeeds or you discard it.

JPEG encoding is lossy. Capture uses the encoded bytes for duplicate detection. Two files that decode to the same picture can produce different digests across encoders or app versions. Capturing a photo again after upgrading can therefore create a second clip. Existing history is not rewritten.
