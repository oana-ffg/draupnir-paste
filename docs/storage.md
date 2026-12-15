# Storage and recovery

Keep the SQLCipher database on internal storage. Its encrypted tables hold searchable history, the archive manifest, the cleanup queue and desktop storage paths. Use dedicated local folders for blobs and the optional archive. The app only opens individual files during an operation. Disconnecting an external drive leaves text history available. Operations needing absent files report an error or maintenance warning.

## Moving storage

After GUI confirmation, call `paths` with the absolute `blobs` directory and the optional absolute `archive` directory. Omit the archive or pass an empty string to disable it. An existing nonempty archive requires a destination. The core will not discard it to disable archiving.

The core probes write access, copies files without overwriting existing names, flushes them and compares their BLAKE3 digests on readback. A database transaction switches paths only after all copies verify. On desktop, the last committed paths override startup preferences. iOS resolves its app group paths at launch.

Save GUI preferences after success, including success with a cleanup warning. A failed copy leaves the old paths active. The database records incomplete copies and superseded files for cleanup on the next maintenance pass. Reconnect any missing drive at the original location and retry. Do not mount another drive in its place or reuse the directories for unrelated files.

## Retention and deletion

Run `maintain` hourly, including offline. Surface any returned `warning`. The default history window is 30 days. Zero disables ordinary expiry. Pins, labels and the unpin grace period protect items. With an archive configured, a failure to preserve an eligible clip leaves it active for retry. Other clips can still expire. A synced profile waits for server tombstones before expiring syncable clips. File paths stay device-local and never enter the archive.

Manual deletion removes active and archived entries in one transaction and queues a cloud deletion for syncable clips. If storage is offline, the records disappear immediately. Physical cleanup retries after reconnection. Remote manual deletions also purge the archive. Automatic expiry keeps preserved copies.

The Sensitive Vault always expires entries at 30 days. Maintenance removes expired records and unreferenced daily epoch keys independently of ordinary retention. Logical deletion cannot erase prior filesystem snapshots or backups.

## Mac Sensitive Vault

On macOS 26 and later with Secure Enclave support, new vault records gain an additional local layer. The app creates a device-bound ML-KEM-768 key whose private operations require user presence. The data protection Keychain stores the hardware-bound representation with device-only, unlocked accessibility. Capturing a secret needs only the public keys.

Each record uses a fresh encapsulation. Its shared secret is the single-use 256-bit XChaCha20-Poly1305 key wrapping the existing epoch-encrypted Curve25519 sealed box. The record ID is authenticated. The versioned envelope contains the ML-KEM ciphertext and authenticated encrypted payload. The CLI, relay and archive never receive these records. Earlier records keep their original protection until they expire.

Opening a database with hardware protection pins both public keys. With a different or absent key the history still opens, but the vault stays unavailable and new secrets are kept as private clips until the original key returns or you reset the vault. An older app refuses to open the database. Keep the original Mac and Keychain. Replacing the hardware or losing the enclave key can make protected entries unrecoverable. Save permanent credentials in a password manager.

## Archive format and access

Each `.clip` file begins with a four-byte little-endian header length, followed by an XChaCha20-Poly1305 encrypted JSON header and any encrypted binary payload. The header authenticates the capture ID and binds the BLAKE3 digest of the encrypted payload. The SQLCipher manifest stores the ID, creation time and encrypted header digest. The core reads back and authenticates the complete file before committing the manifest entry used for preservation receipts.

Authorize archive access in the GUI for 15 minutes. CLI search checks text, labels and purpose, excludes OCR matching, and returns up to 50 sanitized previews of at most 512 characters each. Restore verifies the full record and submits a fresh capture under current sensitivity rules. Restoration leaves the archive intact and does not change the live clipboard.

Recovery requires the database, its original history key and the encrypted files. Keep them together in a protected backup. Archive files alone cannot restore the database or recover lost keys.
