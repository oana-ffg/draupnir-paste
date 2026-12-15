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

## Paste (Windows)

Enter pastes the selected clip. Ctrl+1–9 selects a numbered clip for paste. Draupnir remembers the foreground window when the drawer opens. A direct switch to the taskbar can preserve the previous window for up to three seconds. A dialog, the desktop or an unknown window breaks that connection.

- **Destination.** Draupnir checks the top-level window, process, process start time, keys, clipboard generation and cancellation before sending Ctrl+V. Windows cannot make the final checks and input atomic. Focus or the clipboard can still change before the keystroke is handled. A different tab, pane or control in the same window can receive it.
- **Timing.** “Paste requested. Check the destination.” A successful delayed read by the target process or a reader with no identifiable window starts a 150 ms settling period. Otherwise Draupnir normally waits up to two seconds. Agent deadlines can shorten these waits. The wire values `delivered` and `not_requested` report whether that read was observed. A background reader can trigger it, a helper process may be refused, and a late reader may get the restored clipboard. Check before repeating a paste.
- **Restoration.** Draupnir saves up to 64 MiB of readable formats, including both bitmap encodings when present. It skips owner-only formats and OLE bookkeeping. Copied bytes cannot recreate live Office or Explorer behavior. The clipboard owner and generation are checked under the same open that publishes the offer. A failed publication attempts immediate rollback. Cleanup leaves newer copies alone and retries contention while Draupnir runs. A stalled Windows renderer can exceed the time budget. Check Problems if cleanup fails.
- **Consent.** Foreign protected or excluded content, unreadable data and copies with no usable representation require a destructive choice. This also applies to protected restores whose provenance was lost on restart. Confirming in the drawer leaves an ordinary clip as a copy or clears a concealed clip after the attempt. A newer clipboard invalidates consent. Only a verified higher-integrity destination can trigger automatic Copy, and only while the clipboard is unchanged. For other refusals use Copy explicitly.
- **Protection.** Private, Vault and all agent pastes refuse early reads and known non-target readers. Restores carry history and cloud exclusion markers before any content. A concealed copy keeps its original expiry. Markers cannot restrict access to bytes Windows has already rendered. A crash or a clipboard held through shutdown can prevent cleanup.
- **Agents.** `paste-once` requires the destination to stay in front and never activates it. A lost target, a newer clipboard or unrestorable content yields `target_mismatch`, `clipboard_changed` or `unrestorable`. Other failures include `busy`, `expired`, `refused` and `error`. The pipe checks the user and Windows session. The agent name is self-reported. A disconnect observed before input cancels the paste. Once input starts, cleanup continues.

## Copy (Windows)

**Copy** (Ctrl+C) makes an ordinary copy. Private and Vault clips are copied concealed and cleared after 60 seconds if they are still on the clipboard.

## Drawer (Windows)

- **Opening.** Alt+Win+V (or the shortcut chosen in Settings) or the tray icon opens the drawer on the monitor under the pointer; either way it pastes into the window last used. The shortcut always responds: while a Draupnir dialog is open it brings that dialog forward, and it opens the drawer after a running paste. Settings is an ordinary window. The CLI must run in the same signed-in user session.
- **Tabs:** All, Pinned, one per board label, Staged, Private, Vault, Archive, Activity; Ctrl+PgUp and Ctrl+PgDn move between them. The drawer opens on All, or on the Vault while an earlier vault session is still open.
- **Shortcuts:** Ctrl+C copy (unless the search box has a selection), Delete, Ctrl+Z undo the delete, F5 or Ctrl+R show new items, Ctrl+Y show or hide a private clip, Ctrl+N New prefill…, Ctrl+1–9 paste. Enter pastes, Left and Right select, Esc closes, Shift+F10 or the menu key opens the clip's actions. **Delete last item…** in the tray menu deletes the newest clip after a confirmation.
- **Nothing moves under the user.** The selected clip stays selected while history changes, and **N new** appears instead of reordering the cards; selecting it, F5 or Ctrl+R shows them. More cards load while scrolling.
- **Delete** removes the card with **Undo** (Ctrl+Z) for five seconds; closing the drawer or switching tabs makes it final.
- **Device dots** use the macOS hue hash of the device label, so a device has the same colour on both desktops.
- **Private clips** show "•••••• · N characters · Possible secret" with **Show**/**Hide** (Ctrl+Y), **Not a secret…**, **Move to Vault**, Copy (concealed) and Paste.
- **Pin or label…** sets the pin and board label in one dialog, without authentication. A label has at most 128 bytes; the core judges the rest. In Pinned and board tabs, **New prefill…** (Ctrl+N) saves typed text with an optional label, pinned by default.
- **Send to agent** appears only for clips the core can share (not images, files or private clips) and answers in the status line.
- **Vault** shows its entry count without authentication. Opening it asks once; the session lasts until 60 seconds after the drawer hides, the Windows session locks or the computer sleeps. **Generate password** asks for a length from 12 to 128 characters, 24 by default; the new password is selected, so Enter pastes it and Ctrl+C copies it as often as needed while the session lasts. Cards say "Generated password" or "Protected kind".
- **Archive** searches expired clips in the archive index, including image text, with **Restore to history** and **Delete from archive…** (confirmed). When the archive drive is unplugged it says "Archive storage is not connected"; search still works and restoring waits.
- **Activity** lists agent slots (concealed ones marked) and agent requests with their item and outcome, and offers **Revoke agent access**.
- **Screen capture.** The drawer, Settings and every dialog are kept out of screenshots. If Windows refuses that for the drawer, a problem says so, and the Vault and **Show** stay closed.

## Capture (Windows)

- Copies made in other apps are saved unless the app is excluded in Settings (common password managers are excluded by default) or marks the copy as excluded. Copies made in Draupnir's own windows are never saved. **Pause capture in full-screen apps** (off for new profiles; existing profiles keep their setting) uses the full-screen state Windows reports for games, videos and presentations.
- A copy that becomes private or goes to the vault says so once. Copies that could not be saved are counted in the Problems list.
- Images are saved as the app copied them (PNG, JPEG or WebP; bitmaps become PNG), reduced to 24 megapixels and 25 MiB when larger, with a preview of at most 512 px. A short-lived worker process decodes them, then reads their text for search. If the text cannot be read (OCR fails or takes over 20 seconds), the image is still saved but kept on this computer only, masked, and the Problems list says why. Images waiting to be read may total 128 MiB; images copied beyond that are skipped and counted. Images synced without a preview get one the first time the drawer shows them.

## Startup (Windows)

- The first launch creates the history key without a prompt, then offers to set up the Sensitive Vault. Without a vault, possible secrets stay on this device as masked private clips, and the Problems list offers **Set up Sensitive Vault…** until it exists. Settings › Storage sets up or resets the vault later; resetting deletes its entries after a confirmation and removes the old Windows Hello key.
- The vault uses Windows Hello where it is set up, otherwise the Windows account password ([how](../windows/README.md#vault-keys)). Removing the Windows Hello keys makes existing vault entries inaccessible, and a Windows password change can lock a password-protected vault; resetting the vault continues.
- When no copy of the key file can be read, history is never replaced silently: the Problems list explains it and offers **Start with an empty history…**, which moves the old history, its key files and the default image folder into `unreadable-<date>` in the data folder. A history written by a newer version asks for an update instead.
- **Start with Windows** (Settings › General) writes or deletes `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Draupnir.Paste`, the quoted path of the running `Draupnir.Paste.exe` (for an install, `current\Draupnir.Paste.exe`, which stays put across updates). The box shows the registry's state, not a saved setting. When Task Manager › Startup apps has turned it off, the box is disabled and says so; Draupnir never overrides that. A value that starts another copy shows as off.
- **CLI on PATH.** Setup adds the install's `current` folder, which holds `draupnir.exe`, to the user `PATH` (`HKCU\Environment\Path`) on first install only, and records that it did (`CliPathSetUp` under `HKCU\Software\Draupnir.Paste`). From then on the `PATH` is the user's: updates never add the folder back, and when it is missing no problem asks to. **Add CLI to PATH** in Settings › General adds it again. Only when setup never added it does an installed copy whose folder is on neither the user nor the machine `PATH` list a problem with **Add CLI to PATH**. Edits compare entries without letter case, quotes or a trailing backslash, after expanding variables; other entries, unexpanded variables and the value's type stay as they were, and the change is broadcast. Portable copies leave `PATH` alone.
- **Uninstall** removes that `PATH` entry and the record, a Run value that starts this copy, and the OCR identity package; it attempts every step and reports any that failed.

## Problems (Windows)

Failures that need attention are listed in the tray menu, above the commands, and at the top of Settings, each with its code, message and action. The tray icon shows a badge while any exist. Each new problem raises one notification, sync failures only after six hours and storage problems after a day. Failures of something the user just did are shown where it was done.

## Settings (Windows)

- Every control applies when it changes. The Problems list sits above the tabs (General, Storage, Sync).
- **Drawer shortcut:** the macOS presets with ⌘ as Win and ⌥ as Alt (Alt+Win+V, Shift+Win+V, Ctrl+Alt+V, Alt+Win+C, Ctrl+Shift+V), or **Record shortcut…**: the next key press with Ctrl, Alt or Win and a letter, digit or F1–F11. Esc cancels; the current shortcut is off while recording. Shift alone is refused, so typing a capital letter never opens the drawer. Letters follow the keyboard layout. A shortcut Windows refuses keeps the old one and says why.
- **Device label** (1–80 bytes) and **excluded apps** apply when their field loses focus or Settings closes.
- **Retention** has its own **Apply** and asks first only when it shortens history.
- **Add CLI to PATH** shows whether the `draupnir` command is on the `PATH` and adds it when it is not (see Startup).
- **Updates:** without an update key, or in a copy setup did not install, the controls are disabled with the reason shown.
- **Storage** shows the image and archive folders last applied here; the core cannot report its own yet. **Change…** picks a local folder and, after a confirmation and an identity check (the vault's Windows Hello or password, else the Windows password), the core copies and verifies the files before it switches. **Turn off…** disables an archive that holds nothing. Problems the switch reports follow "Storage folders updated." **Allow CLI archive access for 15 min** asks for the same check.
- Agents' `config` reply also carries `shortcut` (the registered one, or empty) and `capturePaused`, as on macOS.

## Sync (Windows)

- **Settings.** Sync creates the first device's enrollment for a self-hosted Worker (its fingerprint stays available until the device is paired) or joins with a pairing code. Pairing, enrollment and turning sync on ask for the vault's authentication, or for the Windows password when no vault exists. **Pair another device** shows a one-time code as a QR code only, with the minutes left of its ten; **Copy pairing code** puts it on the clipboard concealed for 60 seconds. Joining keeps the configuration the core returns, never the code. The device list shows each device's name, when it was last seen and which one is this device, each with **Revoke…**; revoking this device also forgets its pairing. **Forget pairing on this device** drops the local account binding so the device can be paired again; its credential stays valid on the relay until another device revokes it.
- **Revoked.** When the relay rejects this device, sync stops and the Problems list says it was revoked, with **Forget pairing…**.
- **Schedule.** Sync runs when the drawer opens, about two seconds after a clip changes here, on resume and every 60 seconds, never two at once; a request that arrives during a sync runs right after it. Failures retry after 30 seconds, doubling to 15 minutes, and a relay's Retry-After is honoured.
- **Maintenance.** `maintain` runs at startup and hourly, outside the history lock, and again a second later while it reports more work, unless that reply reports `archive_failed`. A `busy` reply tries again 30 seconds later without a problem.
- **Report.** The problems of each sync and maintenance reply stay listed until a later reply no longer reports them; an overdue archive says how many days remain before the relay deletes unconfirmed items, and is announced once.
- Vault entries and generated passwords stay on this device. A clip explicitly moved out of the vault into ordinary history can sync.

## Updates (Windows)

- Update checks and their controls need the Ed25519 key the build embeds ([update trust](releases.md#update-trust)) and a copy installed by setup; a portable copy never checks. Checks run daily when turned on (off by default) and from **Check updates now**.
- The app fetches `releases.win.json` and its `.sig` from the latest GitHub release and verifies the signature over the raw bytes before parsing. It offers only the newest `Draupnir.Paste` full package above the installed version; the entry must have a release version, a bare `.nupkg` file name, a SHA-256 and a size of at most 512 MiB, and a malformed entry rejects the whole feed.
- The package and its `.sig` come from that version's release. Before Velopack moves or opens the package, the app checks its size, SHA-256 and signature, then the manifests inside it: the root `Draupnir.Paste.nuspec` and `lib/app/sq.version` must both name `Draupnir.Paste` at the version the signed feed lists, and the package may hold no other `.nuspec`.
- The feed with its signature must arrive within a minute, the package with its signature within 30 minutes.
- Velopack never applies a downloaded package at startup, and an existing copy of the package is downloaded again rather than trusted. Right before applying, the app verifies the staged package again and refuses one it did not download and verify in the same check.
- Any failed check or missed deadline deletes the download, keeps the installed version and lists a problem naming what failed, with **Check again**. A feed problem clears on the next good feed check; a package problem clears only when a package passes, or when no update is offered any more.
- These checks protect against a tampered release or download, not against another program running as the same Windows user, which can change the installed app itself.
