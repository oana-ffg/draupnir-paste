# Desktop design
Bottom centered floating shelf, 94% of work area, max 1320x324 pt/dip, 18 radius, midnight #101726 background, gold #FFCE73 accent, ice #F2F5FF text, muted #A9B6CE. Header with gold ring mark and Draupnir left, focused search, pause and settings right. Second row History, Pinned, Staged, custom boards, Vault, Activity. Horizontal scroll, 222x158 cards with 12 corner radius and #202D43 fill, selected gold border, device color dot, source, age, label/purpose, shortcut hints. Native system font. Enter pastes, arrows select, Escape closes, Cmd/Ctrl+1..9 quick paste. Context actions Original, Plain, Strip markup, Pin/Label, Send to agent, Delete. Explicit empty, busy, and error states. Confirm edits and settings in native UI. No external resources.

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
