# Native bridge v2

Link `target/[target-triple/]release/libdraupnir_paste_core.a` (Windows `draupnir_paste_core.dll`, cdecl). See [core/draupnir.h](../core/draupnir.h). Every call takes one UTF-8 JSON object and returns one, which the caller releases once with `draupnir_free`. Call off the UI thread; calls are serialized inside the core.

## Conventions

- Requests name the operation in `op`. Unlisted fields are optional. IDs are strings.
- Byte fields are standard padded Base64. Keys are 32 random bytes. Times are Unix seconds, except the agent `deadline` (Unix milliseconds).
- Success is `{"ok":true, ...fields}`. Failure is `{"ok":false,"error":<message>,"code":<code>}`. Branch on `code`; show `error` to people. Messages never contain clip content or file paths.
- Operations that can degrade return `problems: [{code, message}]`. Keep each problem visible until a later reply of the same operation no longer contains it.

| code | meaning |
| --- | --- |
| `error` | unclassified failure; the outcome of a change is unknown |
| `invalid` | malformed request, unknown operation or field value |
| `too_large` | a size limit was exceeded |
| `not_found` | the clip, slot, vault entry or thumbnail does not exist |
| `refused` | content policy, a missing grant, or an action that may not be repeated |
| `rate_limited` | too many requests or slots; retry later |
| `expired` | an agent request arrived after its deadline; nothing ran |
| `busy`, `offline`, `unauthorized`, `account_mismatch`, `invalid_pairing` | sync and key failures; `unauthorized` also means a rejected history or vault key |
| `stale` | retention changed since it was read. Show the returned `days` before another write |
| `storage_unavailable` | a database backup, attachment or archive file cannot be read or written |
| `vault_unavailable` | the Sensitive Vault is not ready on this device |
| `newer_schema` | the history was written by a newer Draupnir; update the app |

## Opening history

- `keypair {}` → `{privateKey, publicKey}`. Desktop first run only, before `open`. Store `privateKey` behind OS user presence and `publicKey` as ordinary data. Never replace missing keys for an existing install.
- `vaultBinding {db, key, publicKey?, vaultMLKEM768?}` → `{binding:"none"|"classical"|"hybrid", matches?}`. Read-only for an existing database, including before open. Without candidate keys the reply contains only `binding`. With a candidate Curve25519 `publicKey`, `matches` is true only for the exact existing pin (including `vaultMLKEM768` for a hybrid pin), false for a different or absent pin. Supplying `vaultMLKEM768` alone is `invalid`. This comparison never enrolls or upgrades keys. A missing database is `storage_unavailable`, a wrong key is `unauthorized`. Neither permits generating replacement keys.
- `checkVaultEnrollment {db, key, publicKey}` → `{}`. Read-only. On macOS, use it before creating a missing Secure Enclave key for existing storage. On Windows, after `vaultBinding` reports a binding, use it to check each candidate public key against the history before choosing a key file. Fails with `vault_unavailable` when the database is already bound to an enclave key or another public key.
- `open {db, blobs, archive?, key, device, publicKey?, vaultMLKEM768?}` → `{vault: "ready"|"unavailable", vaultReason?, problems?}`. Paths are absolute. `key` comes from OS secure storage. Omit `archive` to disable the archive. `device` is a friendly local label. `vaultMLKEM768` is the Base64 1184-byte ML-KEM-768 public key of the Mac's Secure Enclave key. Take the single-instance lock before calling `open`.
  - Opening upgrades the schema after backing the database up to `<db>.before-v<N>-upgrade-<unix seconds>`: an encrypted copy taken through SQLite's backup on the keyed connection, checked to open with the key at version `N`, and published by an atomic rename. Each open removes backups whose name dates them more than seven days ago (never the one it just made), unfinished `….partial` copies, and `<db>.before-v<N>-upgrade` copies from earlier versions, which carry no date, once their modification time is more than seven days ago. No other file is touched. A failed backup fails `open` with `storage_unavailable`. Its message identifies the stage (create, copy, verify, flush, publish or directory flush) and omits paths and SQLite diagnostic text. A name collision preserves the existing backup. A newer schema fails with `newer_schema`.
  - Opening classifies every clip the current detector has not checked yet (after an upgrade: all of them), in resumable batches, before anything uploads or archives it. A clip now found private or secret becomes private and never enters the vault this way (the user can **Move to Vault**). Sync and archive copies are withdrawn even when the clip came from a peer. Each device retains its own private copies. An unreadable markup source masks that clip locally and blocks upload, archiving, grants and expiry until `maintain` or a later open verifies it. `declassify` returns `storage_unavailable` meanwhile. Readable text or OCR that independently triggers the detector still withdraws the clip. Clips the user declared "Not a secret" are never flagged again.
  - The vault never blocks history. When its keys cannot be bound (no `publicKey`, as on iOS, a different key, or a missing enclave key), `open` succeeds with `vault:"unavailable"` and a `vaultReason` to show as a persistent problem with a **Reset Sensitive Vault…** action.
  - `problems` reports attachments that cannot be read yet (for example an unplugged drive) and upgrade backups that cannot be removed.

## History

- `capture {kind, text?, data?, source, ocr?, importId?, label?, pinned?, created?, thumb?, private?}` → `{id?, class, duplicate?}`.
  - `kind` is `text`, `url`, `color`, `file`, `png`, `webp`, `jpeg`, `html` or `rtf`. `text` is the plain fallback or local path(s); `data` holds image, HTML or RTF bytes. Supply OCR with the capture. Shells handle excluded apps, concealed markers, debounce and the capture pause.
  - Limits, identical to what peers accept: `data` up to 25 MiB; `text` plus `ocr` up to 1 MiB; `label` up to 128 bytes and ordinary text by the full detector (`refused` otherwise), any name allowed, including those of built-in boards; `created` from 0 to 9999-12-31, later dates are clamped to now; `source` required. Images need `data`; only images, HTML and RTF carry `data`.
  - `class` is `ordinary` (regular history), `private` (possible secret: kept on this device, masked, never synced, archived or shown to agents) or `secret` (stored in the vault; `id` is the vault ID). A secret becomes `private` instead when the vault is unavailable, or when the capture is labelled, pinned or older than the vault's 30 days. `private: true` makes the clip at least `private`, for content the shell could not check (an image whose OCR failed or timed out). Nothing is dropped.
  - `importId` makes an import idempotent: a repeat replies `{class, duplicate:true}` without `id`. Imports keep their `label`, `pinned` and `created`; their retention counts from the import, so an old import stays for a full retention period.
  - An unlabelled, unpinned capture identical in kind, text and data to an existing clip inserts nothing and replies `{id:<existing>, class, duplicate:true}`. The existing clip moves to the top (and syncs again) unless it is pinned or labelled, also within the same second; a copy agents may read starts the clip's agent read window again on this device only. A labelled or pinned capture always creates its own clip.
  - Identical content takes the stronger verdict, and `class` is the existing clip's after it: a duplicate found private or secret makes every ordinary copy private (withdrawn from sync and the archive, out of agent reach) and never enters the vault a second time; an ordinary duplicate never makes a private clip ordinary. Copies the user declared "Not a secret" (`declassify`, `rescue`) stay ordinary.
  - If the configured attachment drive is disconnected, incoming and locally captured attachments go into the encrypted `<db>.spool` folder. This reserves up to 512 MiB including encryption overhead. A full spool refuses attachment captures with `storage_unavailable`. Maintenance reports `storage_unavailable` while files wait, and drains in verified batches after reconnection. Keep the spool with the database.
  - Before a duplicate's bytes are discarded, the existing attachment is read back; if it is missing or damaged it is rewritten from the capture. While the attachment folder is unplugged the existing copy is trusted. A stronger privacy verdict takes effect even if attachment repair then fails. A failed repair leaves the import ID available for retry.
  - `thumb` is a Base64 PNG or JPEG preview of at most 96 KiB and 512 px per side. It is stored encrypted in the database, never synced, and deleted with its clip.
  - `private: true` stores the capture as at least `private`, for example an image whose OCR failed, so its text was never checked. It never lowers a verdict.
- `list {query?, board?, label?, limit?, before?}` → `{items:[{id, kind, text, device, source, created, pinned, label, agent, purpose, remote, private, thumb, grantable}]}`, newest first, previews up to 512 characters, `limit` 1–200 (default 50). `board` is a built-in view: `all` (default), `pinned`, `staged` (added by agents) or `private`; any other value is `invalid`. `label` keeps only clips with exactly that label (case-sensitive) and combines with `board`. For the next page pass `before:{created, id}` of the last item; if that item was deleted meanwhile, the page restarts at its second, so drop items already shown.
  - `grantable` is a boolean computed by the same rule as `grant` on the full text. It conveys eligibility only. The grant itself checks again.
  - Private clips are listed only when `query` is empty, on `private` or on `all` without `label`; show them masked with **Not a secret** and **Move to Vault**. A query never matches a private clip on any board, so a masked result cannot confirm a guessed secret; disable search on the Private board.
- `boards {}` → `{labels:[string]}` (labels of non-private clips).
- `get {id, mode?}` → `{item:{...list fields except grantable, full text, ocr, visible, data?}}`. `visible` tells whether agents may read the clip while it is recent. `mode` is `original` (default), `plain` or `strip`. An unreadable or damaged attachment gives `storage_unavailable` in original mode. Both text modes use the saved text fallback without reading an attachment, even while its drive is offline. Fetch full images only when needed.
- `edit {id, pinned, label}` → `{}`. A new label follows the capture rules; a label already on the clip, for example from a peer, is kept as is. `delete {id}` → `{problems}`; files that cannot be removed yet are reported as `storage_unavailable` (see [storage](storage.md)).
- `thumbnail {id}` → `{data, private}` or `not_found`. The current privacy flag and data come from one snapshot. On a cache hit call `privacy {id}` → `{private}` or `not_found` before displaying anything. Mask private previews and discard cached data on failure. `setThumbnail {id, data}` → `{}`; generate one lazily for clips that arrived by sync.
- `declassify {id}` → `{}`. A private clip becomes ordinary history and syncs. A previously withdrawn clip gets a fresh ID during sync or local archiving, even while sync is off. Its original account association is preserved (see [sync](sync.md)). It stays hidden from agent history; use `grant` to share it.

## Native attachment buffers

The JSON operations remain available. Native callers can instead use the additive functions in [draupnir.h](../core/draupnir.h). Both functions return the usual owned JSON reply (release it with `draupnir_free`). Strings are NUL-terminated UTF-8. These functions are never exposed to agents.

- `draupnir_capture_bytes(request, data, length)` borrows a capture request including `op:"capture"` and a separate contiguous buffer of 1 byte through 25 MiB for the call. Omit the JSON `data` field. The caller owns and clears the input. The capture rules and reply are unchanged. A missing buffer, zero length or competing JSON data is `invalid`. Oversize is `too_large`.
- `draupnir_get_bytes(id, out)` takes the clip ID itself and a writable `DraupnirBytes`. Success returns `{id, kind, private}` and the matching raw attachment in `out.data` with `out.length` bytes. Check privacy before display. An absent clip gives `not_found`, a clip without an attachment gives `invalid`, an unreadable or damaged attachment gives `storage_unavailable`. Null arguments or malformed UTF-8 give `invalid`. Failure leaves a supplied output empty.
- Keep a single owner of the unmodified output. After all readers finish, call `draupnir_bytes_free(out)` to wipe the buffer, release it and reset the fields to NULL and zero. This also works for an empty result. Never reuse the output before freeing it.

## Sensitive Vault

Require OS authentication before reading the private key. Prefer `draupnir_vault(operation, id, privateKey, entryKey)`, which keeps raw keys out of JSON; the JSON forms below take `privateKey` as Base64. Secrets never appear in logs, settings, errors, the CLI or paste previews.

- `vaultDisable {}` → `{}`. Call immediately on detecting lost or unusable keys. This drops the open vault keys and pending reset challenge from memory. It leaves the binding and entries intact. The unavailable rules below apply until a successful reset or a new process opens with working keys. Recheck key availability on every launch.
- `vault {privateKey}` → `{items:[{id, created, source, kind}]}`. `reveal {privateKey, id}` → `{item:{kind, text, ocr?, data?, source?}}`. `rescue {privateKey, id}` → the capture reply of the clip moved back to history (generated passwords are `refused`). A wrong key fails with `unauthorized`.
- `vaultChallenge {id}` → `{encapsulation?}`. When present, decapsulate the 1088-byte ciphertext in the Secure Enclave with user presence and pass the 32-byte result as `entryKey`. Pass a null entry key for listing and for entries without an encapsulation.
- `generate {length?}` (12–128, default 24) → `{id}`; the password goes straight into the vault.
- `forget {id}` → `{}`. `vaultMove {id}` → `{id, problems}` moves a private clip into the vault; its 30 days start now. A signed deletion withdraws synced copies and archives. Other devices keep any copy they independently made private. The entry, the withdrawal and the removal from history happen together or not at all; `problems` reports files that cannot be removed yet, like `delete`.
- `vaultSummary {}` → `{count, newest?}` without any key, for the vault tab badge.
- A reset deletes every vault entry and epoch key and binds new keys. Authenticate the user first. It takes two calls, so the core only binds keys the caller proves it holds:
  1. `vaultResetChallenge {vaultMLKEM768?}` → `{id, encapsulation?}`. Pass the new enclave key's Base64 ML-KEM-768 public key on the Mac (`invalid` when malformed, and when omitted for a vault that already has an enclave key). `encapsulation` is present exactly when the key was passed: decapsulate the 1088-byte ciphertext with the new enclave key, as for `vaultChallenge`. A new challenge replaces the previous one; each is valid for five minutes.
  2. `draupnir_vault("vaultReset", id, newPrivateKey, entryKey)` → `{}`, with the 32-byte Curve25519 private key of the new pair from `keypair` and the decapsulated 32 bytes as `entryKey` (null without an enclave key). The public key is derived from the private key. The JSON form `vaultReset {id, privateKey}` works only without an enclave key. Any attempt uses the challenge up: `invalid` for an unknown, used or expired `id`, `unauthorized` for a wrong or missing `entryKey`; nothing is deleted then.
- While the vault is unavailable, every operation in this section except `vaultDisable`, `forget`, `vaultSummary`, `vaultResetChallenge` and `vaultReset` fails with `vault_unavailable`, and secrets are captured as private clips.

## Agents (GUI side)

- `slots {}` → `{items:[{agent, name, purpose, created, expires, bytes}]}`. Never shows contents. Slots hold ordinary text only.
- `audit {}` → `{items:[{created, op, agent, purpose, item, outcome, delivery?, code?}]}`, newest 100. `item` is a clip ID, slot name or comma-joined IDs; `outcome` is `ok` or a failure code, empty while a request runs. Rows with an empty `agent` are actions taken in the app (`grant`, `grantArchive`, `revokeGrants`). Display all fields as untrusted plain text. `maintain` removes rows older than 90 days.
- `auditOutcome {auditId, outcome, code?}` → `{}`, native only. Use the private `auditId` UUID returned alongside `inject:true`. Send `outcome:"delivered"` or `"not_requested"` without a code, or `"refused"` with the stable refusal `code` (1–64 lowercase ASCII letters, digits or underscores). Never include a message, payload or window details. Invalid fields give `invalid`, an unknown or pruned approval gives `not_found`, and a second report gives `refused`. A reporting failure must never trigger another paste.
  - For a `paste-once` row, `outcome:"ok"` means approved. No `delivery` means the outcome was not reported. Once reported, `delivery` is `delivered`, `not_requested` or `refused`, with `code` only for refusal.
- `grant {id}` → `{}` shares one text clip with agents for 15 minutes, under the same rule agents read by: private clips, images, files, clips without text and text that looks like a secret are `refused`, text over 128 KiB is `too_large`. A clip the user marked **Not a secret**, or rescued from the vault, can be granted although it looks like a secret.
- `grantArchive {}` → `{}` allows agent archive search and restore for 15 minutes. `revokeGrants {}` → `{}` withdraws every grant. Grants also end when the app exits.

## Storage and maintenance

- `maintain {syncEnabled}` → `{problems, more}`. `syncEnabled` is whether sync is turned on now; while it is off, history expires by local retention alone. Run hourly, including offline, off the main thread. Work is bounded per call; when `more` is true, call again soon. File work runs without the history lock, so other calls proceed meanwhile; a second `maintain` while one runs fails with `busy`. See [storage](storage.md).
- `retention {days?, expectedDays?}` → `{days}`. Omit both to read. Values are integers from 0 (indefinitely) through 36500. Invalid values or `expectedDays` without `days` give `invalid`. A write with `expectedDays` compares under the store lock. A mismatch writes nothing and returns `{ok:false, code:"stale", error, days}` with the current days. Ask the user to review before resubmitting.
- `paths {blobs, archive?}` → `{problems}` validates and switches storage, copying without the history lock. Call it off the main thread. An unreadable source or failed copy verification gives `storage_unavailable`. Selecting the reserved spool or one of its subdirectories in `open` or `paths` gives `invalid`. See [storage](storage.md).
- `storage {}` → `{blobs, archive?}` returns the canonical absolute folders in use. The core resolves symlinks and retains Windows verbatim prefixes such as `\\?\` and `\\?\UNC\`. On desktops it commits those strings on first `open` and each successful `paths` switch. Read them here after a move and compare folder identity if the requested spelling differs. A later desktop `open` honors the committed folders even when a drive is offline. iOS resolves its current app group paths on each open. `archive` is absent while the archive is disabled.

## Sync

Blocking network calls; keep credentials in the OS key store and never log replies. See [sync](sync.md) for the pairing flow.

- `bootstrap {url}` → `{config, deviceId, digest}`. `pair {config}` → `{code, expires}`: a one-time pairing code. `join {config}` takes a pairing code (or a full configuration) and returns `{config, deviceId}`; store the returned `config`.
- `sync {config}` → `{more, problems, quarantined, serverTime?, overdueSince?, retryAfter?}`. Run when the drawer opens, about 2 s after a local change and every 60 s; wait `retryAfter` seconds when present, otherwise continue soon while `more` is true.
- `devices {config}` → `{items:[{id, label, created, lastSeen, current}]}`; `label`, `created` and `lastSeen` may be null. `revoke {config, deviceId}` → `{}`, including this device, which also forgets the account. `forgetAccount {}` → `{}` drops the local account binding so the device can be paired again; local clips and unsent changes stay.

## Archive

- `archiveSearch {query?, limit?, before?}` → `{items:[{id, kind, text, created, device, source, label}], problems}`, newest first, from the index in the database (see [storage](storage.md)). `query`, `limit` (default 50, 1–200) and `before:{created,id}` work like `list`; the query also matches OCR text. `text` is the first 512 characters. Items still in history are included. Private clips are never archived, so a search never returns them. `problems` may hold `archive_indexing` (older files not indexed yet), `archive_unreadable` (files skipped) and `storage_unavailable` (archive drive disconnected; search still works, restore waits).
- `archiveRestore {id}` → `{id, class}` like `capture`, restoring into active history under current classification. The file is read without the history lock. The clip keeps the agent visibility it was archived with (none for archives from before this was recorded), and one that now looks like a secret is restored as a private clip, never into the vault. `not_found` for an unknown ID, `storage_unavailable` while the archive drive is disconnected or the file cannot be read, `error` for a damaged or missing file (then also reported as `archive_unreadable`).
- `archiveDelete {id}` → `{problems}` like `delete`: removes the archived copy and any active clip, and issues the signed deletion for every synced device, also when the clip already left history. `not_found` when the archive does not hold the ID.

## Desktop IPC

Mac `~/Library/Application Support/Draupnir/agent.sock` (directory 0700, socket 0600); Windows named pipe `Draupnir.Paste.v1.<user SID>` (current user only). One newline-terminated JSON request and reply per connection, 1 MiB maximum. Route every request except `target` only to `draupnir_agent`; never forward to `draupnir_call`. The [CLI](agent.md) documents the agent operations.

- `target` is answered by the shell: `{"ok":true,"target":"<application>#<window>"}` for the foreground window only (exact bundle ID on Mac, executable name on Windows, then the numeric CGWindowID or decimal HWND).
- If and only if the core's reply has `"inject":true`, the shell takes `text` and `target`, verifies the window immediately before sending and performs a guarded paste. Treat every injection as concealed: mark the clipboard entry so clipboard history and other tools leave it alone, never show or log the text, and keep it out of history. `concealed:true` additionally means the text looks like a secret. Reply to the client with `{"ok":true,"status":"restored"|"superseded"|"restore_failed","delivery":"delivered"|"not_requested"}` or, when nothing was pasted, `{"ok":false,"status":"aborted","code":<code>,"error":<message>}`, with `"clipboard":"restore_failed"` added when the previous clipboard could not be put back after the refusal. Report the result once with `auditOutcome`. Never return the `inject` reply or its `auditId`.
