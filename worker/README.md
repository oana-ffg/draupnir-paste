# Private history relay

Host one Worker, one private R2 bucket and one D1 database per sync account. A fresh deployment has **no enrolled devices**. The only public endpoint is a coarse health check. Cloud sync remains off until confirmed in the native UI. No E2EE root key belongs on the server.

## Deploy

Use Node 22.19 or newer (CI uses Node 24), Wrangler authentication on the intended account, and a new bucket and database. Check the names and rate-limit namespace in `wrangler.json` for collisions first. Keep the bucket private and give it no lifecycle rule.

```sh
npm ci
npm test
npm run check
npx wrangler d1 create draupnir-paste --no-update-config
npx wrangler r2 bucket create draupnir-paste --no-update-config
npm run configure
npm run migrate
npm run deploy
```

The check is a local bundle dry run. Configure looks up the database by name and creates an ignored `.env.production.json` with its ID. It refuses to overwrite an existing file. Subsequent code-only deployments need just the tests, migration and deploy commands, in that order. If project bindings change, regenerate the private configuration after moving the previous copy aside.

Point an HTTPS monitor at `/health`. Expect HTTP 200 and `{"ok":true}`. A stale sweep (over one hour), an unpreserved item more than two days past due, a missing binding or a partial signing configuration degrades it. A POST to `/v2/pull` without credentials must return 401. Keep monitoring account-wide usage and billing independently. The 120-request/minute limit per source IP and per device is approximate per Cloudflare location. Limited responses carry `Retry-After`.

### Restoring D1

After restoring D1 with Time Travel or importing a backup:

1. Turn sync off on every device first, so none writes to the restored copy before the steps below.
2. Reconcile the device registry: revoke again every device revoked after the backup was taken (`revoke`), and delete pairing tickets issued since (`DELETE FROM tickets`).
3. Rotate the database epoch so every client rescans:

   ```sh
   npx wrangler d1 execute draupnir-paste --remote --command "UPDATE meta SET v=lower(hex(randomblob(16))) WHERE k='epoch'"
   ```
4. Turn sync on again, one device at a time. Each rescans, uploads what the copy lost, republishes manual deletions the copy forgot, and keeps pins and labels the copy dropped.

Clients also treat a cursor beyond anything the database issued as a restore.

### First device

1. Choose **First Device** in Settings and confirm the exact HTTPS Worker origin. Save the private configuration securely. Only the device UUID and enrollment fingerprint are needed on the operator machine.
2. On the authenticated Wrangler host in this directory run `npm run enroll -- DEVICE_UUID`, substituting the displayed UUID. When prompted paste the **enrollment fingerprint**. This looks up D1 by name and needs no private deployment config. Do not enter the token, configuration, or encryption root. This command can only initialize an empty account or confirm the identical first registration.
3. Confirm sync in Settings. Pair each additional device from a trusted active device.

### Pairing and devices

An active device issues a pairing code: compact JSON `{"url","root","ticket"}`. The ticket is 32 random bytes, valid once for 10 minutes. The relay stores only its SHA-256 digest and a MAC of the ticket under the account root. Each device may hold four open tickets. The joining device generates its own credential, proves the root by reproducing the MAC, and registers only the credential's SHA-256 digest. A wrong root, an expired or a used ticket fails without registering anything. The code still carries the root key, which end-to-end encryption requires. Transfer it privately and verify the destination before joining.

The device list shows every active credential with its creation time, last use (hourly resolution, 0 when unknown) and a label each device encrypts under a key derived from the root. Any device can revoke any device, including itself. Revoking a device also cancels its open tickets. Revocation blocks new authenticated requests and cannot erase cached content, recover a compromised root key, or recall an upload already in progress. If all devices are lost, recover secure device credentials from backup. No unauthenticated recovery endpoint exists.

## Storage and protocol

* All operations use HTTPS with redirects disabled. The bearer is a random 32-byte device credential. D1 stores only its SHA-256 fingerprint. The Worker sees random IDs, operation order, sizes, whether an item is pinned or labelled, its capture date and grace end rounded to the day, the retention policy, receive times, preservation state, and transport metadata. E2EE protects content and device labels. Clients verify keyed proofs for explicit deletions, a root-keyed MAC on the retention policy and a root-keyed account key check. The relay and other devices are trusted for ordering, availability, expiry and preservation signals.
* POST under `/v2/` with `X-Device` and `Authorization: Bearer`, except `join`, which the ticket authorizes. The client in [transport.rs](../core/src/transport.rs) defines wire fields. Base64 fields must be canonical. Times use Unix seconds from D1's clock. Puts carry `keep`, `anchor` and `grace` (whole days; zero for a deletion) and require the previous nonce in `expected` (null for creation). A stale update or a put conflicting with a signed delete returns HTTP 409. Pull and resolve it before retrying. A new nonce replaces metadata and resets the receipt. An identical operation is safe to retry, including after a later edit: the reply's `current` names the version that replaced it. An offline pin, label or repeated copy whose previous ID expired is reissued under an account-keyed replacement UUID, so concurrent recovery converges. An explicit deletion requires a Base64-encoded 32-byte keyed proof bound to ID and nonce. It wins over all updates to that capture ID and also replaces an expiry or an earlier deletion, so archives purge the item and a proof peers rejected can be corrected.
* `policy {days,at,nonce,mac}` sets the account retention policy; `keycheck {check}` stores the account key check once and returns the stored one. Pull returns both. Tickets are issued and redeemed only while their issuer is active.
* `POST /v2/policy` orders authenticated policy records by `(at, nonce)`, using lexical nonce order to break ties. Accepted writes and exact retries return 204. A losing write returns HTTP 409 with the current `{days,at,nonce,mac}`. The client verifies the MAC and order before adopting the winner. The sweep checks the current policy again at deletion.
* A metadata-only push carries `metadata` (canonical Base64, at most 2048 characters) and a non-null `expected`, omitting both `cipher` and `key`. At the conditional write, the relay retains exactly that ID’s current inline ciphertext or immutable object. Pull and record return both the original content and the latest encrypted metadata. No other ID can reuse an upload, and cleanup protects the retained object until the item is removed.
* Up to 32 KiB of ciphertext goes inline. Larger envelopes up to 48 MiB use an upload reservation, an immutable PUT, then a size-checked commit. The reservation lasts 10 minutes plus one second per 32 KiB. By default the authenticated Worker streams the PUT into its R2 binding. For direct [presigned R2 uploads](https://developers.cloudflare.com/r2/api/s3/presigned-urls/), create object read/write credentials restricted to this bucket. Supply `ACCOUNT_ID`, `R2_ACCESS_KEY_ID` and `R2_SECRET_ACCESS_KEY` separately through `npx wrangler secret put` on this Worker. Use a standard unjurisdictioned bucket for direct signing. Signed requests require exact Content-Length and `If-None-Match: *`. No client bearer is sent to R2.
* Pull pages include at most 16 changes or one blob, with the blob's size. Each page also carries the database `epoch`, `serverTime`, `overdueSince` (the oldest unpreserved due time once it is two days late, else null), `policy`, `keycheck` and `restore` (the cursor lies beyond anything this database issued). Save the returned **signed** cursor after applying the entire page. A reset demands a full scan from zero before uploads. Negative cursors continue a snapshot below the tombstone floor. Remove unseen versions only at the end of the scan. Live records are compacted by capture ID. Tombstones last 60 days. Signed deletions stay in snapshots afterwards. Minimal opaque operation and retired-ID guards remain to reject stale replay. Each page also carries `head`, the newest cursor this database has issued, pruned tombstones included. A device that finds more than one page waiting fills that gap newest capture day first: it sends `top` (the `head` it saw when the gap opened) and `before` (the position of the last row it applied, null at first) and receives rows in `(|cursor|, top]` below that position, in descending order of position. A live version's position is `[rank, cursor]` and ranks by its capture day. Live protocol v1 versions, which have none, rank -1 and follow every dated one. Tombstones and signed deletions have `[-2, -cursor]`: they come last, in stream order, so a device sees an expiry before the expiry of a replacement made from it. A gap page echoes the cursor unchanged and follows the same reset, restore and one-blob rules; a `top` beyond the database's head is a restore. It reports `overdueSince` as null, leaving that scan to stream pages. Once a gap page is empty, the device reads the stream on from `+top`, even while snapshotting. `top` was never below the tombstone floor, so a floor that passed it meanwhile pruned tombstones the device never saw, and the reset that follows makes it rescan. Rows edited during the gap get cursors above `top` and arrive afterwards. Three partial indexes (migration 0004) keep each gap page to about one page of rows read. Once the day a page stopped in runs out, that page also passes over the older rows the device already has. That is about twice per gap, plus once per page that ends on an attachment of a new day. A relay without `head` ignores `top` and `before` and answers with the stream, which the device then reads in order. `record {id,nonce}` returns that version while it is current, so a client can retry one change it set aside. `blob` answers 409 for a superseded version and 410 for a lost object.
* Nothing expires until a device sets the policy, and a policy of zero days keeps everything. Pinned and labelled items never expire. Another item falls due at its capture date plus the policy, the end of its unpin grace period or its receive time, whichever is latest, so a policy change applies to every item at once and a slow client clock cannot shorten the grace. Items written by protocol v1 keep the expiry they were written with. A receipt (up to 64 per request) must match the current version and only follows a verified archive write. Every 15 minutes a bounded sweep expires due preserved items and items 14 days past due. Manual deletes bypass receipt checks and immediately hide content. R2 cleanup removes detached objects and abandoned uploads once a second reservation period has passed. Backlog, provider backups, and offline devices may delay physical removal.

## Upgrading from protocol v1

There is no rolling upgrade: protocol v2 changes what every version is encrypted with. Upgrade every device in one sitting.

1. `npm test`, then `npm run migrate`. Use the final 0003 migration including the nullable `history.metadata` column. Verify it is present with `PRAGMA table_info(history)` before deploying. The migration first checks that every manual deletion carries a proof and stops, changing nothing, if one does not. Such a deletion predates proofs: turn it into an expiry with `UPDATE history SET expired=1 WHERE deleted_at>0 AND expired=0 AND proof IS NULL`, then migrate again.
2. `npm run deploy`.
3. Update the apps, the archiving device first. The first updated device publishes the retention policy and the account key check. A device paired from a configuration copy can join only after that.

| | Previous Worker | Current Worker |
| --- | --- | --- |
| Previous app | as before | Every request answers HTTP 426 `{"ok":false,"error":"update_required"}`. The app shows a sync error and keeps its history and queued changes, which upload once it is updated. |
| Current app | Refuses to sync with `worker_outdated`; local history and queued changes stay intact | Full protocol |

Rolling the Worker back after an updated app synced is not supported: the previous Worker never expires items written by protocol v2, and previous apps cannot read them.
