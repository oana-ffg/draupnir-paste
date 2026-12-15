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

The check is a local bundle dry run. Configure looks up the database by name and creates an ignored `.env.production.json` with its ID. It refuses to overwrite an existing file. Subsequent code-only deployments need just the tests, migration and deploy commands, in that order. Migrations are additive: the previous Worker keeps serving correctly between `migrate` and `deploy`. If project bindings change, regenerate the private configuration after moving the previous copy aside.

Point an HTTPS monitor at `/health`. Expect HTTP 200 and `{"ok":true}`. A stale sweep (over one hour), an unpreserved item more than two days past due, a missing binding or a partial signing configuration degrades it. A POST to `/v1/pull` without credentials must return 401. Keep monitoring account-wide usage and billing independently. The 120-request/minute limit per source IP and per device is approximate per Cloudflare location. Limited responses carry `Retry-After`.

After restoring D1 with Time Travel or importing a backup, rotate the database epoch so every client rescans:

```sh
npx wrangler d1 execute draupnir-paste --remote --command "UPDATE meta SET v=lower(hex(randomblob(16))) WHERE k='epoch'"
```

Clients also rescan when their cursor lies beyond anything the database issued.

### First device

1. Choose **First Device** in Settings and confirm the exact HTTPS Worker origin. Save the private configuration securely. Only the device UUID and enrollment fingerprint are needed on the operator machine.
2. On the authenticated Wrangler host in this directory run `npm run enroll -- DEVICE_UUID`, substituting the displayed UUID. When prompted paste the **enrollment fingerprint**. This looks up D1 by name and needs no private deployment config. Do not enter the token, configuration, or encryption root. This command can only initialize an empty account or confirm the identical first registration.
3. Confirm sync in Settings. Pair each additional device from a trusted active device.

### Pairing and devices

An active device issues a pairing code: compact JSON `{"url","root","ticket"}`. The ticket is 32 random bytes, valid once for 10 minutes. The relay stores only its SHA-256 digest and a MAC of the ticket under the account root. Each device may hold four open tickets. The joining device generates its own credential, proves the root by reproducing the MAC, and registers only the credential's SHA-256 digest. A wrong root, an expired or a used ticket fails without registering anything. The code still carries the root key, which end-to-end encryption requires. Transfer it privately and verify the destination before joining.

The device list shows every active credential with its creation time, last use (hourly resolution, 0 when unknown) and a label each device encrypts under a key derived from the root. Any device can revoke any device, including itself. Revoking a device also cancels its open tickets. Revocation blocks new authenticated requests and cannot erase cached content, recover a compromised root key, or recall an upload already in progress. If all devices are lost, recover secure device credentials from backup. No unauthenticated recovery endpoint exists.

## Storage and protocol

* All operations use HTTPS with redirects disabled. The bearer is a random 32-byte device credential. D1 stores only its SHA-256 fingerprint. The Worker sees random IDs, operation order, sizes, expiry rounded to the day, receive times, preservation state, and transport metadata. E2EE protects content and device labels. Clients verify keyed proofs for explicit deletions. The relay and other devices are trusted for ordering, availability, expiry and preservation signals.
* POST under `/v1/` with `X-Device` and `Authorization: Bearer`, except `join`, which the ticket authorizes. The client in [transport.rs](../core/src/transport.rs) defines wire fields. Times use Unix seconds from D1's clock. Puts require the previous nonce in `expected` (null for creation). A stale update or a put conflicting with a signed delete returns HTTP 409. Pull and resolve it before retrying. A new nonce replaces metadata and resets the receipt. An identical operation is safe to retry, including after a later edit. An offline pin, label or repeated copy whose previous ID expired is reissued under an account-keyed replacement UUID, so concurrent recovery converges. An explicit deletion requires a Base64-encoded 32-byte keyed proof bound to ID and nonce. It wins over all updates to that capture ID and also replaces an expiry, so archives purge the item.
* Up to 32 KiB of ciphertext goes inline. Larger envelopes up to 48 MiB use an upload reservation, an immutable PUT, then a size-checked commit. The reservation lasts 10 minutes plus one second per 32 KiB. By default the authenticated Worker streams the PUT into its R2 binding. For direct [presigned R2 uploads](https://developers.cloudflare.com/r2/api/s3/presigned-urls/), create object read/write credentials restricted to this bucket. Supply `ACCOUNT_ID`, `R2_ACCESS_KEY_ID` and `R2_SECRET_ACCESS_KEY` separately through `npx wrangler secret put` on this Worker. Use a standard unjurisdictioned bucket for direct signing. Signed requests require exact Content-Length and `If-None-Match: *`. No client bearer is sent to R2.
* Pull pages include at most 16 changes or one blob, with the blob's size. Each page also carries the database `epoch`, `serverTime` and `overdueSince` (the oldest unpreserved due time once it is two days late, else null; `overdue` mirrors it for older clients). Save the returned **signed** cursor after applying the entire page. A reset demands a full scan from zero before uploads. Negative cursors continue a snapshot below the tombstone floor. Remove unseen versions only at the end of the scan. Live records are compacted by capture ID. Tombstones last 60 days. Signed deletions stay in snapshots afterwards. Minimal opaque operation and retired-ID guards remain to reject stale replay. `record {id,nonce}` returns that version while it is current, so a client can retry one change it set aside. `blob` answers 409 for a superseded version and 410 for a lost object.
* Expiry zero keeps pins, labels, policy and indefinite history. An item falls due at its expiry or at its receive time, whichever is later, so a slow client clock cannot shorten the grace. A receipt (single or up to 64 per request) must match the current version and only follows a verified archive write. Every 15 minutes a bounded sweep expires due preserved items and items 14 days past due. Manual deletes bypass receipt checks and immediately hide content. R2 cleanup removes detached objects and abandoned uploads once a second reservation period has passed. Backlog, provider backups, and offline devices may delay physical removal.

## Upgrading from protocol v1

Order: `npm test`, `npm run migrate`, `npm run deploy`, then update the apps one at a time, the archiving device first. Existing credentials, cursors and history stay valid.

| | Previous Worker | Current Worker |
| --- | --- | --- |
| Previous app | as before | Sync, uploads, blobs, receipts and revocation work unchanged. Overdue warnings appear only past two days. Pairing fails (HTTP 410): pair from an updated app. |
| Current app | Refuses to sync with "update the sync Worker"; local history and queued changes stay intact | Full protocol |
