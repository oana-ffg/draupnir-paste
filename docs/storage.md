# Storage and recovery

Keep the SQLCipher database on internal storage. Its encrypted tables hold searchable history, the archive manifest, the cleanup queue and desktop storage paths. Use dedicated local folders for blobs and the optional archive. The app only opens individual files during an operation. Disconnecting an external drive leaves text history available. Operations needing absent files report an error or a `storage_unavailable` problem.

## Moving storage

After GUI confirmation, call `paths` with the absolute `blobs` directory and the optional absolute `archive` directory. Omit the archive or pass an empty string to disable it. An existing nonempty archive requires a destination. The core will not discard it to disable archiving.

The core probes write access, copies files without overwriting existing names, flushes them and compares their BLAKE3 digests on readback. A database transaction switches paths only after all copies verify. On desktop, the last committed paths override startup preferences. iOS resolves its app group paths at launch.

Save GUI preferences after success, including success with a cleanup warning. A failed copy leaves the old paths active. The database records incomplete copies and superseded files for cleanup on the next maintenance pass. Reconnect any missing drive at the original location and retry. Do not mount another drive in its place or reuse the directories for unrelated files.

## Retention and deletion

Run `maintain {syncEnabled}` hourly, including offline, passing whether sync is currently enabled. It returns `{problems:[{code,message}],more:bool}`; call again soon while `more` is true. The default history window is 30 days. Zero disables ordinary expiry. Pins, labels and the unpin grace period protect items. Clips that never sync, and every clip while sync is off, expire by the local setting alone. While sync is on, a synced clip expires when the relay's tombstone arrives, or 16 days past retention without one unless its upload is still pending. File paths stay device-local and never enter the archive.

With an archive configured, maintenance mirrors expirable clips into it well before expiry, so preservation receipts reach the relay early. Each call writes or verifies at most 16 files and 2 MiB of content, or one larger attachment on its own, because it holds the history lock. It verifies the copy again just before removing a clip from history. A damaged or missing copy is rewritten from history (`archive_repaired`). A clip that cannot be preserved stays in history for retry (`archive_failed`). An offline archive or blob folder is reported as `storage_unavailable`; text history continues.

Manual deletion removes active and archived entries in one transaction and queues a signed cloud deletion, also for items only in the archive. It returns `{problems}` and succeeds while storage is offline; physical cleanup retries after reconnection. Remote manual deletions also purge the archive, even after the clip expired from history here. Automatic expiry keeps preserved copies.

The Sensitive Vault always expires entries at 30 days. Maintenance removes expired records and unreferenced daily epoch keys independently of ordinary retention. Logical deletion cannot erase prior filesystem snapshots or backups.

## Mac Sensitive Vault

On macOS 26 and later with Secure Enclave support, new vault records gain an additional local layer. The app creates a device-bound ML-KEM-768 key whose private operations require user presence. The data protection Keychain stores the hardware-bound representation with device-only, unlocked accessibility. Capturing a secret needs only the public keys.

Each record uses a fresh encapsulation. Its shared secret is the single-use 256-bit XChaCha20-Poly1305 key wrapping the existing epoch-encrypted Curve25519 sealed box. The record ID is authenticated. The versioned envelope contains the ML-KEM ciphertext and authenticated encrypted payload. The CLI, relay and archive never receive these records. Earlier records keep their original protection until they expire.

Opening a database with hardware protection pins both public keys. With a different or absent key the history still opens, but the vault stays unavailable and new secrets are kept as private clips until the original key returns or you reset the vault. An older app refuses to open the database. Keep the original Mac and Keychain. Replacing the hardware or losing the enclave key can make protected entries unrecoverable. Save permanent credentials in a password manager.

## Archive format and access

Each `.clip` file begins with a four-byte little-endian header length, followed by an XChaCha20-Poly1305 encrypted JSON header and any encrypted binary payload. The header authenticates the capture ID and binds the BLAKE3 digest of the encrypted payload. The SQLCipher manifest stores the ID, creation time and encrypted header digest. The core reads back and authenticates the complete file before committing the manifest entry used for preservation receipts.

The manifest is also the search index: kind, device, source, label, purpose, text and OCR of each archived item, with a trigram full-text index that overwrites deleted terms like history search. Search never opens archive files and works while the archive drive is disconnected. Items the detector flags today are left out of results. Files archived before version 4 are indexed by maintenance, at most 64 headers per call (`more` stays true meanwhile), while the archive drive is connected. Once per launch, and after the archive moves, maintenance also lists the archive folder and indexes files without a manifest row, so the index can be rebuilt from the files and the history key. A file of an item deleted by hand on another device is removed instead. A file that cannot be read is skipped and counted (`archive_unreadable` in `maintain` and `archiveSearch`); it is tried again at the next launch.

Authorize archive access in the GUI for 15 minutes. CLI search checks text, labels and purpose, excludes OCR matching, and returns up to 50 sanitized previews of at most 512 characters each. Restore verifies the full record and submits a fresh capture under current sensitivity rules. Restoration leaves the archive intact and does not change the live clipboard. A damaged file fails only its own restore (`error`).

Recovery requires the database, its original history key and the encrypted files. Keep them together in a protected backup. Archive files alone cannot restore the database or recover lost keys.
