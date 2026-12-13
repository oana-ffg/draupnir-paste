# Draupnir CLI and desktop agent bridge

Start the desktop app first. Run `draupnir --help` for commands. Requests use the local [desktop IPC transport](bridge.md). The CLI checks the socket or pipe owner before sending. The Windows client limits the server to identification. A server running as the same user can still impersonate the app.

## Using the CLI

Pipe ordinary UTF-8 text to stdin. A trailing newline is part of the text. Do not send secrets, including in arguments or audit metadata. The sensitive-content detector is a heuristic.

```sh
printf '%s' 'Release notes reviewed.' | draupnir slot put note --agent review --purpose 'Draft a review note'
draupnir slot get note --agent review
draupnir stage --slot note --agent review --purpose 'Leave the note for the user'
draupnir slot delete note --agent review --purpose 'Review complete'
```

Staging deliberately adds regular history that may sync and be archived. Slot writes alone never touch history, sync or the OS clipboard. Slot names and agent names are case-sensitive, 1–64 ASCII letters, numbers, dots, underscores or hyphens. Agent names separate tasks by convention. Any process running as the user can claim the same name or use a GUI grant. Use a short, public purpose of up to 256 UTF-8 bytes.

For a paste, use `draupnir target --agent review` while the intended window is foreground. Confirm that window independently. Supply the returned value verbatim with `paste-once --target` and provide `--agent`, `--purpose` and either stdin or `--slot`. The app checks the foreground window again. Clipboard restoration cannot confirm delivery. Check the destination before retrying any failed or timed-out operation.

Responses on stdout are single JSON objects. The exit code is zero on `ok:true`. A CLI or transport failure can produce only a diagnostic on stderr. The five-second IPC deadline includes connection setup. Windows retries opening a busy or temporarily absent pipe within that deadline. The CLI never resends a request.

## Wire operations

Each request includes `op` and `agent`. Every write also includes `purpose`. The application records agent operations that pass metadata validation, including failed attempts. The audit stores the operation, timestamp, agent and purpose. It excludes payloads and search queries. The native shell handles `target` directly. Always route other IPC requests exclusively to `draupnir_agent`.

| op | Additional fields | Result besides ok |
| --- | --- | --- |
| slot.put | name, text | expires (Unix seconds) |
| slot.get | name | text |
| slot.delete | name | deleted (boolean) |
| stage | text or slot | id |
| target | none | target (application#window) |
| paste-once | target, text or slot | [Guarded paste status](bridge.md) |
| history | none | items with id, created and up to 512 characters of text |
| get | id | item with id, created and text |
| config | none | retentionDays, recentItems, recentSeconds, slotSeconds, slotBytes, slotsPerAgent |
| archive.search | query (stdin, up to 256 bytes after trimming) | items with id, created and text |
| archive.restore | id | id |

The native shell consumes `inject:true`, `text` and `target` internally on a successful paste request. Never return this private instruction to the client. The client rejects replies containing `inject`.

Input text is limited to 64 KiB. Up to eight slots per agent and 64 total are available. Each write resets the slot's 15-minute expiration. Reads do not extend it. Expired contents are zeroed on the next agent operation, slot metadata refresh or maintenance pass. Slot values also disappear when the resident app exits.

History exposes eligible local plain text, URLs and colors among the newest ten clips from the past 15 minutes. History and get apply the same limits, even with a known ID. The GUI can additionally grant individual text items, including plain fallbacks for rich text. Responses omit text over 128 KiB, suspected secrets, OCR, file and image payloads. History lists up to 100 items including explicit shares. Invisible formatting is filtered from text returned to agents. Stage and paste use the slot's original text.

## GUI only

- Call `draupnir_call` with `{"op":"slots"}` for active slot metadata. Each entry in `items` contains `agent`, `name`, `purpose`, `created`, `expires` (Unix seconds) and `bytes`. No payload is exposed.
- Use `audit` for operation history. Display metadata as untrusted plain text.
- On explicit user action, `grant` with an item ID enables that item for 15 minutes. A separate `grantArchive` enables archive search and restore for 15 minutes. Grants expire on app restart.
- History sharing, vault access, pinboard edits, sync and policy changes are unavailable over agent IPC.
