# Draupnir CLI and desktop agent bridge

Start the desktop app first. Run `draupnir --help` for commands. Requests use the local [desktop IPC transport](bridge.md#desktop-ipc). The CLI checks the socket or pipe owner, and on Mac and Linux the peer process, before sending. It finds the socket through the account's home directory in the user database, not `$HOME`. The Windows client limits the server to identification. A server running as the same user can still impersonate the app.

## Using the CLI

Pipe UTF-8 text to stdin, never in arguments. A trailing newline is part of the text. Tabs and line breaks are allowed; other control characters are refused.

```sh
printf '%s' 'Release notes reviewed.' | draupnir slot put note --agent review --purpose 'Draft a review note'
draupnir slot get note --agent review
draupnir stage --slot note --agent review --purpose 'Leave the note for the user'
draupnir slot delete note --agent review --purpose 'Review complete'
```

Slots live in memory only. Slot names are self-asserted, so any process of the user that claims the same agent and slot name can read a slot: `slot put` refuses text that looks like a secret (`refused`), like `stage`, which adds regular history that may sync and be archived. Pipe a secret straight to `paste-once` instead. Slot writes never touch history, sync or the OS clipboard. Slot and agent names are case-sensitive, 1–64 ASCII letters, numbers, dots, underscores or hyphens; a name that looks like a credential is refused. Agent names separate tasks by convention. Any process running as the user can claim the same name or use a GUI grant. Give a short, public purpose of up to 256 UTF-8 bytes on one line; invisible formatting characters are removed before it is recorded. Purposes are synced with staged text and kept in the audit log, so one that looks like a secret is refused (`refused`) and recorded nowhere.

For a paste, use `draupnir target --agent review` while the intended window is foreground. Confirm that window independently. Supply the returned value verbatim with `paste-once --target` and provide `--agent`, `--purpose` and either stdin or `--slot`. The app checks the foreground window again. Every agent paste is marked concealed: clipboard history and clipboard tools that honour the marker leave it alone, and the app never shows or keeps the text.

## Results and exit statuses

When the app replies, the CLI prints the reply as one JSON object on stdout. Diagnostics go to stderr; when nothing was sent, contact was lost or the command was unusable, stderr is the only output. Each request gets a fresh `requestId` and a deadline five seconds ahead, which also covers connection setup. The app refuses a request that reaches it after its deadline. Once sending starts, the CLI allows up to 10 seconds on macOS and 15 seconds on Windows, measured from the start of the request, for delivery, clipboard restoration and the reply. This does not extend the five-second request deadline. A native call can stall indefinitely on either platform. If the CLI has started sending and receives no complete result in time, it reports “outcome unknown” (exit 75). The CLI never resends a request.

| exit | meaning |
| --- | --- |
| 0 | done (`ok:true`) |
| 1 | refused or failed; nothing was pasted or stored (`ok:false` with a definite `code`, an aborted paste, or nothing was sent). An aborted paste with `clipboard:"restore_failed"` could not put the previous clipboard back; on Windows the restore may still be pending. |
| 2 | usage error: bad arguments, missing `--agent`, or unusable stdin |
| 75 | outcome unknown: the request may have run (timeout after sending, lost contact, or an unclassified failure in the app) |

After exit 75, check the result first. The diagnostic names the request ID for every exit 75, including an unclassified failure inside the app. To retry safely within 15 minutes, run the same command with `--request-id <id>`: the app replays the first reply of a stage, slot write, slot deletion or archive restore instead of running it again, and refuses to repeat a paste, also after the app restarted. A stage or archive restore is recorded in the same transaction as its clip; a paste is recorded before its reply leaves the app, so a paste whose outcome is unknown is refused rather than injected twice. Slots live only in memory, so a restart forgets them and their requests together, and a retried slot request then runs again. The app keeps these receipts without the request's text, as a keyed fingerprint plus a reply that holds only clip IDs, expiry times or deletion flags. The 4,096-receipt budget is shared because agent names are self-asserted. A single client can exhaust it for everyone for up to 15 minutes. While full, further writes are refused with `rate_limited` until the oldest expire; none is dropped early. A paste that succeeded with `status:"restore_failed"` (the previous clipboard could not be put back) or `delivery:"not_requested"` (Draupnir saw no app ask for the text after the keystroke; this is a timing hint, not proof either way) exits 0 with a warning on stderr; check the destination.

## Wire operations

Each request includes `op`, `agent`, `requestId` (a UUID) and `deadline` (Unix milliseconds, at most 60 seconds ahead). Every write also includes `purpose`. A reused `requestId` with different content is `invalid`. Failures are `{"ok":false,"error":...,"code":...}` with the codes in the [native bridge](bridge.md#conventions). The native shell handles `target` directly, after the same `agent`, `requestId` and `deadline` checks (`invalid`, `expired`); it is not audited or replayed. Always route other IPC requests exclusively to `draupnir_agent`.

| op | Additional fields | Result besides ok |
| --- | --- | --- |
| slot.put | name, text | expires (Unix seconds) |
| slot.get | name | text |
| slot.delete | name | deleted (boolean) |
| stage | text or slot | id |
| target | none | target (application#window) |
| paste-once | target, text or slot | `status` and `delivery` ([guarded paste](bridge.md#desktop-ipc)) |
| history | none | items with id, created and up to 512 characters of text |
| get | id | item with id, created and text |
| config | none | retentionDays, vaultMLKEM768, recentItems, recentSeconds, slotSeconds, slotBytes, slotsPerAgent, stagesPerAgent; the desktop shell adds shortcut (the registered history shortcut, empty when none) and capturePaused (boolean), and the Mac also accessibility (whether macOS lets Draupnir paste into other apps; since macOS 27.3 this is only a hint: it is also true when only some apps are allowed, and `target` and `paste-once` answer `permission_required` for the others) |
| archive.search | query (stdin, up to 256 bytes after trimming) | items with id, created and text |
| archive.restore | id | id |

The native shell consumes `inject:true`, `auditId`, `text`, `target` and `concealed` internally on a successful paste request. Never return this private instruction to the client. The client rejects replies containing `inject`.

Input text is limited to 64 KiB (`too_large`). Up to eight slots per agent and 64 in total are available (`rate_limited`). Each write resets the slot's 15-minute expiration; reads do not extend it. Expired contents are zeroed on the next agent operation, slot metadata refresh or maintenance pass, and disappear when the app exits. Each agent may stage 30 times in 15 minutes, and all agents together 120 times (`rate_limited`).

History exposes local text, URLs, colors and the plain text of HTML and RTF clips among the ten clips copied most recently on this device, within the past 15 minutes. Copying a clip again here counts as a new copy, also when the clip came from another device; a repeated copy on another device or a copy that arrived through the system clipboard of another device does not. History and get apply the same limits, even with a known ID (`not_found`). The GUI can additionally grant individual clips. Replies never include private clips, even with a grant, and omit text over 128 KiB, suspected secrets, OCR, files and images. History lists up to 100 items including explicit shares. Invisible formatting is filtered from text returned to agents. Stage and paste use the slot's original text. Archive operations need a current GUI archive grant (`refused` otherwise). A restored clip keeps the agent visibility it had before it was archived. One that now looks like a secret is refused (`refused`) and nothing is restored.

## Audit and GUI controls

- The app records every agent request that passes name and purpose validation, including failed and expired attempts: the time, operation, agent, purpose, the item touched (clip ID, slot name or the IDs returned) and the outcome code. Payloads and search terms are never recorded. Rows are kept for 90 days.
- Call `draupnir_call` with `{"op":"slots"}` for active slot metadata: `agent`, `name`, `purpose`, `created`, `expires` and `bytes`. No payload is exposed.
- Use `audit` for operation history. Display metadata as untrusted plain text.
- On explicit user action, `grant` with a clip ID shares that clip for 15 minutes, and `grantArchive` enables archive search and restore for 15 minutes. `revokeGrants` withdraws them all at once. Grants are audited and end when the app exits.
- History sharing, vault access, pinboard edits, sync and policy changes are unavailable over agent IPC.
