# Private history relay

Host one Worker, one private R2 bucket and one D1 database per sync account. A fresh deployment has **no enrolled devices**. The only public endpoint is a coarse health check. Cloud sync remains off until confirmed in the native UI. No E2EE root key belongs on the server.

## Deploy

Use Node 22.13 or newer (CI uses Node 24), Wrangler authentication on the intended account, and a new bucket and database. Check the names and rate-limit namespace in `wrangler.json` for collisions first. Keep the bucket private and give it no lifecycle rule.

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

The check is a local bundle dry run. Configure looks up the database by name and creates an ignored `.env.production.json` with its ID. It refuses to overwrite an existing file. Subsequent code-only deployments need just the tests, migration and deploy commands. If project bindings change, regenerate the private configuration after moving the previous copy aside.

Point an HTTPS monitor at `/health`. Expect HTTP 200 and `{"ok":true}`. A stale sweep (over one hour), overdue preservation, missing binding or partial signing configuration degrades it. A POST to `/v1/pull` without credentials must return 401. Keep monitoring account-wide usage and billing independently. The 120-request/minute limit per source IP and per device is approximate per Cloudflare location.

### First device

1. Choose **First Device** in Settings and confirm the exact HTTPS Worker origin. Save the private configuration securely. Only the device UUID and enrollment fingerprint are needed on the operator machine.
2. On the authenticated Wrangler host in this directory run `npm run enroll -- DEVICE_UUID`, substituting the displayed UUID. When prompted paste the **enrollment fingerprint**. This looks up D1 by name and needs no private deployment config. Do not enter the token, configuration, or encryption root. This command can only initialize an empty account or confirm the identical first registration.
3. Confirm sync in Settings. Pair each additional device from a trusted active device. Transfer the resulting one-device pairing code privately and verify the destination before joining. Treat that code as a secret.

Every enrolled device can pair or revoke another. Revocation blocks new authenticated requests and cannot erase cached content, recover a compromised root key, or recall already issued 5-minute PUT grants. If all devices are lost, recover secure device credentials from backup. No unauthenticated recovery endpoint exists.

## Storage and protocol

* All operations use HTTPS with redirects disabled. The bearer is a random 32-byte device credential. D1 stores only its SHA-256 fingerprint. The Worker sees random IDs, operation order, sizes, expiry, preservation state, and transport metadata. E2EE protects content. Clients verify keyed proofs for explicit deletions. The relay and other devices are trusted for ordering, availability, expiry and preservation signals.
* POST under `/v1/` with `X-Device` and `Authorization: Bearer`. The client in [transport.rs](../core/src/transport.rs) defines wire fields. Times use Unix seconds. Puts require the previous nonce in `expected` (null for creation). A stale update or a put conflicting with a signed delete returns HTTP 409. Pull and resolve it before retrying. A new nonce replaces metadata and resets the receipt. An identical operation is safe to retry, including after a later edit. An offline pin or label whose previous ID expired is reissued under an account-keyed replacement UUID, so concurrent recovery converges. An explicit deletion requires a Base64-encoded 32-byte keyed proof bound to ID and nonce, and wins over all updates to that capture ID.
* Up to 32 KiB of ciphertext goes inline. Larger envelopes up to 48 MiB use an upload reservation, an immutable PUT, then a size-checked commit. By default the authenticated Worker streams the PUT into its R2 binding. For direct [presigned R2 uploads](https://developers.cloudflare.com/r2/api/s3/presigned-urls/), create object read/write credentials restricted to this bucket. Supply `ACCOUNT_ID`, `R2_ACCESS_KEY_ID` and `R2_SECRET_ACCESS_KEY` separately through `npx wrangler secret put` on this Worker. Use a standard unjurisdictioned bucket for direct signing. Signed requests require exact Content-Length and `If-None-Match: *`. No client bearer is sent to R2.
* Pull pages include at most 16 changes or one blob. Save the returned **signed** cursor after applying the entire page. A reset demands a full scan from zero before uploads. Negative cursors continue a snapshot below the tombstone floor. Remove unseen versions only at the end of the scan. Live records are compacted by capture ID. Tombstones last 60 days. Minimal opaque operation and retired-ID guards remain to reject stale replay.
* Expiry zero keeps pins, labels, policy and indefinite history. A receipt must match the current version and only follows a verified archive write. Every 15 minutes a bounded sweep expires due preserved items and items overdue by 14 days. The relay flags overdue unpreserved items during this grace period. Manual deletes bypass receipt checks and immediately hide content. R2 cleanup removes detached objects and abandoned uploads after their 10-minute reservation expires. Backlog, provider backups, and offline devices may delay physical removal.
