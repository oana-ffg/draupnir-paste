# Desktop design
Bottom centered floating shelf, 94% of work area, max 1320x324 pt/dip, 18 radius, midnight #101726 background, gold #FFCE73 accent, ice #F2F5FF text, muted #A9B6CE. Header with gold ring mark and Draupnir left, focused search, pause and settings right. Second row All, Pinned, custom boards, Staged, Private, Vault, Archive, Activity. Horizontal scroll, 222x158 cards with 12 corner radius and #202D43 fill, selected gold border, device color dot, source, age, label/purpose, shortcut hints. Native system font. Enter pastes, arrows select, Escape closes, Cmd/Ctrl+1..9 quick paste. Context actions Original, Plain, Strip markup, Pin/Label, Send to agent, Delete. Explicit empty, busy, and error states. Confirm edits and settings in native UI. No external resources.

## Paste (Mac)

A paste puts the clip on the clipboard, sends ⌘V to the target and puts the previous clipboard back.

- **Snapshot.** Before writing, the shell reads every flavour of every clipboard item, whatever its type, and restores them verbatim (so another app's concealed or transient markers survive). It skips only flavours macOS translates itself or marks sender-only or not-to-be-saved. The clipboard is *unrestorable* when it holds a file promise, when an app promised data and no longer supplies it, when it exceeds 64 MB or one second of reading, or when Paste from Other Apps is not set to Allow for Draupnir (on the general clipboard, Ask is the default until the first access alert).
- **Delivery.** The clip is offered lazily. The first request for it after the keystroke is the delivery signal: the shell waits up to 2 s for it, then until the target has asked for nothing for 150 ms (at most 1 s), and only then restores. Every request is served, early or late, because a declined request leaves the type empty for every reader.
- **Statuses.** `restored`; `superseded` (a newer copy replaced the clip, so nothing was restored); `restore_failed` (the previous clipboard could not be written back after one retry; a concealed clip is then cleared). `delivery` is `delivered` or `not_requested`.
- **Unrestorable clipboard.** An agent paste is refused with `unrestorable` (or `permission_required` when Draupnir may not read the clipboard). In the drawer, the footer explains it and a second Enter pastes anyway: an ordinary clip then stays on the clipboard as a plain copy (`kept`); a concealed clip is offered once and the clipboard is cleared after the target reads it (`cleared`). Never a modal dialog.
- **Refusals.** Nothing is sent when the paste is refused: `target_mismatch` (the window changed, checked before writing and again before sending), `clipboard_changed` (a copy arrived during preparation), `expired`, `permission_required` (no Accessibility access), `invalid`, `error`. If the agent disconnects, nothing is sent and there is no reply. Any write is undone unless a newer copy replaced it.
- **Concealed.** Vault clips, Private clips and agent text marked `concealed` are written with `org.nspasteboard.ConcealedType`, offered only lazily, and never left on the clipboard.
- **Markers.** A paste carries `org.nspasteboard.TransientType`, Draupnir's agent marker and a transaction ID, all kept to this Mac.
- **Target.** The Accessibility focused window of the frontmost app, matched by frame to the window list, so panels and popovers work; without Accessibility, the app's frontmost normal window. A window counts as full screen only when Accessibility says so or it covers a display exactly.
- **Key.** ⌘ plus the key that types `v` in the current layout (with ⌘ held, so "Dvorak – QWERTY ⌘" uses the QWERTY key); the ASCII-capable layout next; the ANSI V key last.
- **Images.** PNG as PNG and TIFF; WebP as WebP, PNG and TIFF; JPEG as JPEG and TIFF. Conversions run only when a reader asks.

## Copy (Mac)

An explicit Copy is a real copy: the clip's formats and the transaction ID only, kept to this Mac, so other clipboard managers record it. Vault and Private clips are copied concealed and cleared after 60 seconds if they are still on the clipboard.

## Drawer (Mac)

- **Tabs:** All, Pinned, one per board label, Staged, Private, Vault, Archive, Activity; ⌘[ and ⌘] move between them and wrap. The drawer opens on All.
- **Shortcuts** are menu key equivalents, so they follow the keyboard layout and a "… – QWERTY ⌘" layout: ⌘C copy, ⌘⌫ delete, ⌘Z undo the delete, ⌘R show new items, ⌘Y show or hide a private clip, ⌘N New Prefill…, ⌘1–9 paste. ↩ pastes (restores in Archive, unlocks a locked Vault), ← → select, esc closes. In the search field, Copy and Cut go through Draupnir's own copy so the search is never recorded; with no text selected, ⌘C copies the selected clip.
- **Selection** is the clip's ID. When the list loads again the same clip stays selected; when it is gone, the clip now in its place is. ⌘1–9 paste the clip whose card shows that number.
- **Nothing moves under the user.** While the drawer is open, captures, syncs and agent changes leave the history tabs and an unlocked Vault as they are; a "N new" button counts the items that arrived above the first page (or were copied again and moved to the top). Clicking it or ⌘R shows the first page with the newest item selected. Activity and a locked Vault load again in place; Archive waits for the user. The user's own changes (delete, pin, Not a secret, Move to Vault) show at once. Read-only agent requests change nothing.
- **Delete** removes the card at once and shows Undo (⌘Z) for 5 seconds; the core deletes (`delete`, or `forget` in the Vault) when that time ends, the drawer hides or Draupnir quits. Archive's Delete Everywhere asks first.
- **Vault** shows the `vaultSummary` count on its tab and, until unlocked, instead of the list. One authentication opens a session whose context serves the Keychain read and the Secure Enclave for listing, paste, copy, Generate Password and Move to History; it ends 60 seconds after the drawer hides, and when the screen locks, the session resigns or the Mac sleeps. Generate Password unlocks if needed, then selects the new password so it can be pasted or copied again for the rest of the session.
- **Archive** searches with `archiveSearch` (40 per page, keyset). ↩ or Restore to History calls `archiveRestore` and says when the restored clip was kept as a possible secret; Delete Everywhere calls `archiveDelete` after a confirmation. The search's problems show in the footer; `storage_unavailable` reads "Archive storage is not connected".
- **Activity** shows agent slots (name, agent, purpose, size, expiry, concealed or text; never content) beside the audit log (time, agent or Draupnir, operation, purpose, item, outcome), all as plain text, and Revoke Agent Access (`revokeGrants`).
- **Pin or Label…** saves with `edit` without authentication; the core refuses built-in board names. **New Prefill…** (Pinned and board tabs) takes text, a board label (the current board by default) and Pinned (on), and calls `capture` with source "Draupnir".
- **Screen capture.** The drawer, Settings and every alert (including the pairing code) set `sharingType = .none`. Whether ScreenCaptureKit honours it is checked by hand on an installed build (`screencapture -l <window>` and a screen recording).
- **Send to Agents for 15 Minutes** (`grant`) is offered for text, URL, colour, HTML and RTF clips that are not private, and says so in the footer when it worked.
- **Pages** hold 40 clips and continue with `before`; a page drops any clip the page before it showed.
- **Previews** come from `thumbnail`, on their own queue so they never hold up a paste, and stay for as long as the card does. An image without one (from sync, or saved before previews existed) is fetched once in the background, its size read from the header before decoding, and a preview of at most 512 px and 96 KiB stored with `setThumbnail`. A preview is decoded only after checking that it is no larger than that. The last 200 previews are kept for the next time the drawer opens; an image that cannot be previewed is not fetched again until Draupnir restarts.
- **Private clips** show "•••••• · N characters · Possible secret" (or "Image"). Their actions are Paste and Copy (both concealed), Show/Hide, **Not a secret…** (`declassify`, after a confirmation, because the clip then syncs; agents still need a grant) and **Move to Vault** (`vaultMove`), plus Delete.

## Capture (Mac)

- The general pasteboard is polled every 240 ms on the same queue that pastes and copies; nothing else touches it. Draupnir does not opt out of App Nap; whether App Nap stretches the poll on an idle Mac is checked by hand on an installed build (Activity Monitor's App Nap column, then a copy after ten idle minutes must reach the drawer within a second).
- Skipped quietly, by design: copies marked transient, concealed or auto-generated (nspasteboard.org markers and the older `de.petermaurer.TransientPasteboardType`, `com.typeit4me.clipping`, `Pasteboard generator type`, `com.agilebits.onepassword` and `net.antelle.keeweb`), Draupnir's own writes, and copies from excluded apps. The app is the one named in `org.nspasteboard.source`, else the frontmost app; a copy from an unknown app is kept. Common password managers are added to the excluded apps once. "Pause in full screen apps" (off by default) skips only while the front window is known to be full screen.
- Copies are saved one at a time, oldest first, dated when they were copied. Images waiting to be saved may use at most 256 MB; beyond that an image is skipped, rich text keeps its plain text and text always waits its turn.
- Universal Clipboard copies are read after 450 ms on the same queue; when a newer copy replaces one meanwhile, only the newer one is kept.
- Images: PNG, WebP and JPEG are stored as they are when they fit; HEIC becomes JPEG, TIFF becomes PNG, anything above 24 MP is downscaled, and the 25 MiB limit applies to the result. Each capture carries a preview (`thumb`) and its OCR text; when OCR fails the image is stored as a possible secret (`private: true`). Rich text that cannot be read or is over 25 MiB is kept as plain text.
- A copy that cannot be saved (too large, unreadable, an unsupported format, a full queue, or refused by history) is counted in the Problems list until dismissed. A copy kept as a possible secret or moved to the vault says so in the status line.
- When Paste from Other Apps is set to Ask or Deny for Draupnir, nothing is read and a problem explains how to allow it. Before the first access alert, the next copy is read so macOS asks once and lists Draupnir in System Settings.

## Pesty import (Mac)

The export is only read. Pinboards are imported first, so a clip keeps its board label and pin; a board named like a built-in one ("Pinned", "Vault", …) becomes "name (Pesty)". Each clip keeps its original date and is classified like a copy. Images are saved as copies are: with a preview, downscaled above 24 MP, and kept as a possible secret when their text cannot be checked. The summary counts clips added, kept as possible secrets, moved to the vault, already imported, from excluded apps and failed.

## Startup (Mac)

- The single-instance lock (an exclusive `flock` on the 0700 data directory) is taken before history opens; the agent socket lives in that locked directory.
- History opens whenever its own key works. A missing or unreadable vault key, a Secure Enclave failure or a failed binding opens history with the vault unavailable and a problem with **Reset Sensitive Vault…**. The reset warns how many entries are lost, authenticates, creates the new enclave key, replaces the Keychain items and then calls `vaultReset`.
- When the history key is missing for an existing database, or does not open it (`unauthorized`), Draupnir offers **Move Aside and Start Fresh**: the database and its `-journal`, `-wal` and `-shm` files are renamed to `history.db.moved-<date>-<time>…` (never deleted), then a new history opens.
- `newer_schema`: Draupnir explains that a newer version wrote the history and quits without touching it. Other failures offer Try Again or Quit.
- A Keychain failure reading the sync setting leaves sync off with a problem; the app runs. A shortcut that cannot be registered is a problem with a way to choose another.
- The drawer shortcut is never ignored: with Settings open it opens the drawer, and while a dialog waits for an answer it brings that dialog to the front.
- `--idle-probe` runs this startup for the release footprint check with a throwaway profile: a directory under `TMPDIR`, keys and preferences in memory, no Secure Enclave and a pasteboard of its own. It opens and closes the drawer once, prints `ready` and never starts the updater. A failure prints to standard error and exits 1 instead of showing a dialog.

## Problems (Mac)

Background failures go to a persistent list in the menu-bar menu, never to a modal dialog; the menu-bar icon carries an orange dot while the list is not empty. Each source (history, vault, shortcut, agents, capture, a failed sync, the last sync's report, maintenance, notifications) replaces its own entries when it reports again and clears them when the condition is gone. A system notification is shown once per new problem for `unauthorized`, `vault_unavailable` and `archive_overdue`, for `storage_unavailable` after 24 hours and for sync failing for 6 hours; when they were first seen and notified survives restarts. Failures of something the user just did are shown in a dialog.

## Settings (Mac)

- The Problems list sits above the tabs (General, Storage, Sync) with each problem's code, message and action.
- Every control applies when it changes. Retention has its own Apply and asks first only when it shortens retention.
- **Drawer shortcut:** five presets, named by the character their key types in the current layout (⌘⌥V, ⌘⇧V, ⌃⌥V, ⌘⌥C, ⌃⇧V), or Record Shortcut…: the next key press with ⌘, ⌃ or ⌥ (Escape cancels; the current shortcut is off while recording). Saved as key code and modifiers; the preset number earlier versions saved still works. A shortcut that cannot be registered keeps the old one and says why.
- **Launch at login** shows `SMAppService` status: on, waiting for approval, not registered, or not found, with Open Login Items….
- **Install Command Line Tool** links `Contents/Helpers/draupnir` as `draupnir` into `/usr/local/bin` when it exists and is writable, otherwise `~/.local/bin` (created). Only a symlink there is replaced. It says when the folder is not in `/etc/paths`, `/etc/paths.d` or the app's `PATH`. Builds without the helper disable it and say why.
- **Updates:** without an update key the controls are disabled with the reason shown.
- **Storage** shows the image and archive folders last applied with `paths` (the core has no operation to read its own back yet); `paths` problems show under the buttons.

## Sync (Mac)

- **Schedule.** While sync is on: when the drawer opens, when the Mac wakes, about 2 s after a local change, and 60 s after the last sync. Again after 2 s while the reply says `more` or history changed during the sync; never before `retryAfter`. Sync requests run one at a time on their own queue, so a request from Settings waits for a running sync. A failed sync is retried after 30 s, doubling to 15 minutes.
- **Report.** Each reply replaces the sync report in the Problems list: the core's `problems` (including `quarantined`); `archive_overdue` with the days left before the relay's 14-day grace ends, counted from `overdueSince` by the relay's `serverTime`; and, with `retryAfter`, when sync continues.
- **Maintenance.** `maintain {syncEnabled}` runs at startup, on wake and hourly, and again at once while it replies `more`, unless that reply reports `archive_failed` (failed items are picked first, so retrying at once would spin).
- **Revoked.** `unauthorized` from any sync request stops sync. Settings and the Problems list say the device was revoked and offer Forget Pairing.
- **Settings.** States: not paired (Set Up First Device, Join with Pairing Code), paired with sync off or on (Turn On/Off, Pair Another Device, Forget Pairing on This Mac, and the device list), revoked (Forget Pairing). Setting up, joining, turning on, pairing and revoking authenticate first. Join takes the code in a secure field, confirms the relay's HTTPS origin and stores the configuration `join` returns. Pairing shows the code as a QR code with its expiry counting down and a button that copies it concealed; the code is never shown as text. Devices lists this Mac first, then by last contact, each with Revoke; revoking this Mac also forgets its pairing. Forget Pairing calls `forgetAccount` and deletes the credentials; the relay credential stays valid until another device revokes it.
