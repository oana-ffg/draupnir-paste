import { test } from "node:test";
import assert from "node:assert/strict";
import { readFile, readdir } from "node:fs/promises";
import { createHash, randomBytes, randomUUID } from "node:crypto";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";

const { outputFiles } = await build({ entryPoints: ["index.js"], write: false, format: "esm", bundle: true });
const migrations = await Promise.all((await readdir("migrations")).sort()
  .map(async name => ({ name, sql: await readFile("migrations/" + name, "utf8") })));
const id = randomUUID;
const key32 = () => randomBytes(32).toString("base64");
const sha256 = value => createHash("sha256").update(value).digest("base64");
const credential = () => ({ device: id(), token: key32() });
const text = () => ({ id: id(), nonce: id(), expires: 0, deleted: false, cipher: randomBytes(64).toString("base64") });
const deletion = (id) => ({ id, nonce: randomUUID(), expires: 0, deleted: true, proof: key32() });
const time = Math.floor(Date.now() / 1000);
const DAY = 86400;
const INLINE_PLUS = 32 * 1024 + 1;

async function migrate(db, names) {
  for (const { sql } of migrations.filter(m => names(m.name))) {
    for (const statement of sql.replace(/--.*/g, "").split(";").filter(s => s.trim())) {
      await db.prepare(statement).run();
    }
  }
}

async function fixture(t, { bindings = {}, limit = 120, upgrade = true } = {}) {
  const mf = new Miniflare(convertV4MiniflareOptions({
    script: outputFiles[0].text, modules: true, compatibilityDate: "2026-12-01",
    d1Databases: ["DB"], r2Buckets: ["BLOBS"], bindings,
    ratelimits: { RATE: { namespace_id: "1", simple: { limit, period: 60 } } },
  }));
  t.after(() => mf.dispose());
  const db = await mf.getD1Database("DB");
  await migrate(db, name => upgrade || name < "0003");
  // The same statement enroll.js runs for the first device.
  const enroll = async (auth = credential()) => {
    await db.prepare("INSERT INTO devices(id,digest) VALUES(?,?)").bind(auth.device, sha256(auth.token)).run();
    return auth;
  };
  const owner = await enroll();
  const fetch = (path, init) => mf.dispatchFetch("https://example.org/v1/" + path, init);
  const client = (auth = owner) => async (path, body = {}, status = 200) => {
    const headers = auth ? { Authorization: "Bearer " + auth.token, "X-Device": auth.device } : {};
    const stream = path === "stream";
    if (stream) headers["X-Object"] = body.key;
    const reply = await fetch(path, { method: stream ? "PUT" : "POST", headers, body: stream ? body.bytes : JSON.stringify(body) });
    assert.equal(reply.status, status, path);
    if (status === 204) return;
    if (path === "blob" && status === 200) return Buffer.from(await reply.arrayBuffer());
    return reply.json();
  };
  return {
    mf, db, owner, enroll, client, call: client(), bucket: await mf.getR2Bucket("BLOBS"),
    migrate: names => migrate(db, names),
    sweep: async () => (await mf.getWorker()).scheduled(),
    health: async () => (await mf.dispatchFetch("https://example.org/health")).status,
  };
}

test("rotating unknown credentials cannot evade the pre-authentication limit", async t => {
  const { client, health, mf } = await fixture(t, { limit: 2 });
  await client(credential())("pull", { cursor: 0 }, 401);
  await client(credential())("pull", { cursor: 0 }, 401);
  const limited = await mf.dispatchFetch("https://example.org/health");
  assert.equal(limited.status, 429);
  assert.equal(limited.headers.get("Retry-After"), "10");
  assert.equal(await health(), 429);
});

test("pairing tickets are single use, expire, need the root MAC and store only digests", async t => {
  const { call, client, db, owner, enroll } = await fixture(t);
  const ticket = key32();
  const check = key32();
  const { expires } = await call("ticket", { digest: sha256(ticket), check });
  assert.ok(expires >= time + 590 && expires <= time + 700);
  const joiner = credential();
  const request = { ticket, check, device: joiner.device, digest: sha256(joiner.token), label: null };
  const anonymous = client(null);
  await anonymous("join", { ...request, check: key32() }, 403);
  await anonymous("join", { ...request, token: joiner.token, digest: undefined }, 400);
  await anonymous("join", request, 204);
  await anonymous("join", request, 204);
  await client(joiner)("pull", { cursor: 0 });
  const thief = credential();
  await anonymous("join", { ...request, device: thief.device, digest: sha256(thief.token) }, 403);
  await client(thief)("pull", { cursor: 0 }, 401);
  const stored = JSON.stringify((await db.prepare("SELECT * FROM tickets").all()).results)
    + JSON.stringify((await db.prepare("SELECT * FROM devices").all()).results);
  for (const secret of [ticket, joiner.token, owner.token]) assert.ok(!stored.includes(secret));

  const late = key32();
  await call("ticket", { digest: sha256(late), check });
  await db.prepare("UPDATE tickets SET expires=unixepoch()-1 WHERE digest=?").bind(sha256(late)).run();
  await anonymous("join", { ...request, ticket: late, device: thief.device, digest: sha256(thief.token) }, 403);

  const issuer = await enroll();
  for (let i = 0; i < 4; i++) await client(issuer)("ticket", { digest: sha256(key32()), check });
  await client(issuer)("ticket", { digest: sha256(key32()), check }, 409);
  await call("revoke", { device: issuer.device }, 204);
  const open = await db.prepare("SELECT count(*) AS n FROM tickets WHERE issuer=?").bind(issuer.device).first();
  assert.equal(open.n, 0);
  await call("pair", { device: id(), token: key32() }, 410);
});

test("device registry lists encrypted labels and last use, self-revocation works", async t => {
  const { call, client, enroll, owner } = await fixture(t);
  const peer = await enroll();
  const name = randomBytes(60).toString("base64");
  await client(peer)("label", { label: name }, 204);
  await client(peer)("label", { label: "x".repeat(300) }, 400);
  await client(peer)("pull", { cursor: 0 });
  const { devices } = await call("devices");
  assert.deepEqual(devices.map(d => d.id).sort(), [owner.device, peer.device].sort());
  const listed = devices.find(d => d.id === peer.device);
  assert.equal(listed.label, name);
  assert.ok(listed.lastSeen >= time - 5);
  assert.equal(devices.find(d => d.id === owner.device).lastSeen, 0);
  await client(peer)("revoke", { device: peer.device }, 204);
  await client(peer)("pull", { cursor: 0 }, 401);
  assert.deepEqual((await call("devices")).devices.map(d => d.id), [owner.device]);
  await call("revoke", { device: id() }, 404);
});

test("idempotence, delete wins, snapshot continuation and tombstone pruning", async t => {
  const { call, sweep, db } = await fixture(t);
  const a = text();
  const b = { ...text(), id: a.id, expected: a.nonce };
  await call("push", a);
  const first = await call("pull", { cursor: 0 });
  await call("push", { ...b, expected: null }, 409);
  await call("push", b);
  await call("push", { ...b, nonce: id() }, 409);
  await call("push", a);
  const second = await call("pull", { cursor: first.cursor });
  assert.equal(second.changes.length, 1);
  assert.equal(second.changes[0].cipher, b.cipher);
  assert.ok(second.cursor > first.cursor);
  for (let i=0; i<17; i++) await call("push", text());
  const remove = deletion(a.id);
  await call("push", { ...remove, proof: null }, 400);
  await call("push", remove);
  const { changes } = await call("pull", { cursor: second.cursor+17 });
  assert.equal(changes[0].deleted, true);
  assert.equal(changes[0].expired, false);
  assert.equal(changes[0].proof, remove.proof);
  await call("push", b, 409);
  await db.prepare("UPDATE history SET deleted_at=1 WHERE deleted_at>0").run();
  await sweep();
  assert.equal((await call("pull", { cursor: first.cursor })).reset, true);
  const snapshot = await call("pull", { cursor: 0 });
  assert.equal(snapshot.changes.length, 16);
  assert.ok(snapshot.cursor < 0);
  // The pruned signed deletion is still part of the snapshot.
  const next = await call("pull", { cursor: snapshot.cursor });
  assert.equal(next.changes.length, 2);
  assert.deepEqual(next.changes[1], { ...changes[0], size: null });
  const end = await call("pull", { cursor: next.cursor });
  assert.equal(end.cursor, changes[0].cursor);
  assert.equal(end.changes.length, 0);
  await call("push", b, 409);
  assert.equal((await call("push", { ...remove, nonce: id() })).accepted, true);
  assert.equal((await call("pull", { cursor: end.cursor })).changes.length, 0);
});

test("health stays up in the normal archive window, overdue only past the threshold", async t => {
  const { call, sweep, health, db } = await fixture(t);
  await sweep();
  const due = { ...text(), expires: time - 60 };
  const day = { ...text(), expires: time - DAY };
  await call("push", due);
  await call("push", day);
  await db.prepare("UPDATE history SET received=0").run();
  assert.equal(await health(), 200);
  let page = await call("pull", { cursor: 0 });
  assert.equal(page.overdue, false);
  assert.equal(page.overdueSince, null);
  const late = { ...text(), expires: time - 3 * DAY };
  await call("push", late);
  await db.prepare("UPDATE history SET received=0").run();
  assert.equal(await health(), 503);
  page = await call("pull", { cursor: 0 });
  assert.equal(page.overdue, true);
  assert.equal(page.overdueSince, late.expires);
  await call("receipt", { items: [due, day, late].map(({ id, nonce }) => ({ id, nonce })) }, 204);
  assert.equal(await health(), 200);
  await sweep();
  page = await call("pull", { cursor: page.cursor });
  assert.deepEqual(page.changes.map(c => c.expired), [true, true, true]);
});

test("receipts cover exact version, grace is bounded from receipt time, pinned items survive", async t => {
  const { call, sweep, health, db } = await fixture(t);
  const due = { ...text(), expires: time - 1 };
  const lost = { ...text(), expires: time - 15 * DAY };
  const pinned = text();
  await call("push", due);
  await call("push", lost);
  await call("push", pinned);
  // A slow device clock cannot shorten the grace: it starts at receipt.
  await sweep();
  let page = await call("pull", { cursor: 0 });
  assert.ok(page.changes.every(row => !row.deleted));
  assert.equal(page.overdue, false);
  await db.prepare("UPDATE history SET received=expires WHERE id=?").bind(lost.id).run();
  await call("receipt", { id: due.id, nonce: id() }, 204);
  await sweep();
  assert.equal(await health(), 200);
  const before = await call("pull", { cursor: 0 });
  assert.equal(before.overdue, false);
  assert.ok(before.changes.find(row => row.id === lost.id).expired);
  assert.equal((await call("push", { ...lost, nonce: id(), expires: 0 })).accepted, false);
  assert.ok(before.changes.find(row => row.id === due.id).cipher);
  await call("receipt", { id: due.id, nonce: due.nonce }, 204);
  await sweep();
  const after = await call("pull", { cursor: before.cursor });
  assert.equal(after.overdue, false);
  assert.deepEqual(after.changes.map(row => row.id), [due.id]);
  assert.equal(after.changes[0].expired, true);
  assert.equal(await health(), 200);
  await call("receipt", { items: [] }, 400);
  await call("receipt", { items: Array.from({ length: 65 }, () => ({ id: id(), nonce: id() })) }, 400);
});

test("a signed delete replaces an expiry so every archive purges the item", async t => {
  const { call, client, enroll, sweep, db } = await fixture(t);
  const archiver = client(await enroll());
  const item = { ...text(), expires: time - 60 };
  const retired = { ...text(), expires: time - 60 };
  await call("push", item);
  await call("push", retired);
  const seen = await archiver("pull", { cursor: 0 });
  await archiver("receipt", { items: [item, retired].map(({ id, nonce }) => ({ id, nonce })) }, 204);
  await sweep();
  const expired = await archiver("pull", { cursor: seen.cursor });
  assert.deepEqual(expired.changes.map(c => [c.expired, c.deleted]), [[true, true], [true, true]]);
  const remove = deletion(item.id);
  assert.equal((await call("push", remove)).accepted, true);
  const purge = await archiver("pull", { cursor: expired.cursor });
  assert.deepEqual(purge.changes.map(({ id, deleted, expired, proof }) => ({ id, deleted, expired, proof })),
    [{ id: item.id, deleted: true, expired: false, proof: remove.proof }]);
  assert.equal((await call("push", deletion(item.id))).accepted, true);
  assert.equal((await archiver("pull", { cursor: purge.cursor })).changes.length, 0);
  // Also after the expiry tombstone itself was pruned.
  await db.prepare("UPDATE history SET deleted_at=1 WHERE id=?").bind(retired.id).run();
  await sweep();
  const late = deletion(retired.id);
  assert.equal((await call("push", late)).accepted, true);
  const pruned = await archiver("pull", { cursor: purge.cursor });
  assert.deepEqual(pruned.changes.map(c => [c.id, c.expired, c.proof]), [[retired.id, false, late.proof]]);
  await call("push", { ...text(), id: retired.id }, 409);
});

test("the epoch is stable and a restored database forces a rescan", async t => {
  const { call, db } = await fixture(t);
  const first = await call("pull", { cursor: 0 });
  assert.match(first.epoch, /^[0-9a-f]{32}$/);
  assert.ok(Math.abs(first.serverTime - time) < 5);
  for (let i = 0; i < 3; i++) await call("push", text());
  const page = await call("pull", { cursor: 0 });
  assert.equal(page.epoch, first.epoch);
  assert.equal(page.reset, false);
  await db.prepare("DELETE FROM history WHERE cursor=?").bind(page.cursor).run();
  const restored = await call("pull", { cursor: page.cursor });
  assert.equal(restored.reset, true);
  assert.equal(restored.cursor, 0);
});

test("a missing R2 object is gone, a superseded version conflicts, records resolve by version", async t => {
  const { call, bucket } = await fixture(t);
  const bytes = randomBytes(INLINE_PLUS);
  const nonce = id();
  const { key } = await call("upload", { nonce, size: bytes.length });
  await call("stream", { key, bytes }, 204);
  const row = { id: id(), nonce, expires: 0, deleted: false, key };
  await call("push", row);
  const { changes: [blob] } = await call("pull", { cursor: 0 });
  assert.equal(blob.blob, true);
  assert.equal(blob.size, bytes.length);
  assert.deepEqual((await call("record", { id: row.id, nonce })).change, blob);
  await bucket.delete(key);
  await call("blob", row, 410);
  const edit = { ...text(), id: row.id, expected: nonce };
  await call("push", edit);
  await call("blob", row, 409);
  assert.equal((await call("record", { id: row.id, nonce })).change, null);
  assert.equal((await call("record", { id: row.id, nonce: edit.nonce })).change.cipher, edit.cipher);
});
test("streamed R2 reservations are single-use, orphan cleanup protects live objects", async t => {
  const { call, db, bucket, sweep } = await fixture(t);
  const bytes = randomBytes(2*1024*1024+1);
  const nonce = id();
  const { key, url } = await call("upload", { nonce, size: bytes.length });
  assert.equal(url, null);
  const lease = await db.prepare("SELECT deadline - unixepoch() AS left FROM uploads WHERE object_key=?").bind(key).first();
  assert.ok(lease.left >= 600 + 64 - 2 && lease.left <= 600 + 65);
  const abandoned = await call("upload", { nonce: id(), size: bytes.length });
  await call("stream", { key: abandoned.key, bytes }, 204);
  await call("stream", { key, bytes }, 204);
  await call("stream", { key, bytes }, 409);
  const row = { id: id(), nonce, expires: 0, deleted: false, key };
  await call("push", { ...row, nonce: id() }, 409);
  await call("push", row);
  assert.deepEqual(await call("blob", row), bytes);
  // A lease that only just ended may still have an upload in flight.
  await db.prepare("UPDATE uploads SET deadline=unixepoch()-60").run();
  await sweep();
  assert.ok(await bucket.head(abandoned.key));
  await db.prepare("UPDATE uploads SET deadline=1").run();
  await sweep();
  assert.ok(await bucket.head(key));
  assert.equal(await bucket.head(abandoned.key), null);
  await call("push", deletion(row.id));
  await sweep();
  assert.equal(await bucket.head(key), null);
});

test("direct S3 presign binds size and prevents overwrite", async t => {
  const { call } = await fixture(t, { bindings: {
    ACCOUNT_ID: randomBytes(16).toString("hex"), R2_BUCKET: "test",
    R2_ACCESS_KEY_ID: id(), R2_SECRET_ACCESS_KEY: id(),
  } });
  const result = await call("upload", { nonce: id(), size: 1024*1024 });
  const url = new URL(result.url);
  assert.equal(url.searchParams.get("X-Amz-SignedHeaders"), "content-length;host;if-none-match");
  assert.equal(url.searchParams.get("X-Amz-Expires"), "300");
  assert.equal(url.pathname, "/test/" + result.key);
});

test("the v2 migration upgrades a populated database without losing rows or credentials", async t => {
  const { call, client, db, migrate, enroll, sweep, bucket, health } = await fixture(t, { upgrade: false });
  const peer = await enroll();
  // Rows exactly as the previous Worker wrote them.
  const live = text();
  const timed = { ...text(), expires: time + 10 * DAY };
  const manual = deletion(id());
  const blob = { id: id(), nonce: id(), key: id(), size: 40000 };
  const write = (row, deletedAt = 0, expired = 0, key = null) => db.prepare(`INSERT INTO history
    (id,nonce,expires,cipher,object_key,deleted_at,expired,proof) VALUES(?,?,?,?,?,?,?,?)`)
    .bind(row.id, row.nonce, row.expires ?? 0, deletedAt || key ? null : row.cipher, key, deletedAt, expired, row.proof ?? null).run();
  await write(live);
  await write(timed);
  await write(manual, time);
  await write({ id: id(), nonce: id() }, time, 1);
  await db.prepare("INSERT INTO uploads VALUES(?,?,?,?,?)").bind(blob.key, peer.device, blob.nonce, blob.size, time + 600).run();
  await bucket.put(blob.key, randomBytes(blob.size));
  await write(blob, 0, 0, blob.key);
  await db.prepare("INSERT INTO operations SELECT nonce,id FROM history").run();
  await db.prepare("INSERT INTO retired VALUES(?,?)").bind(id(), 1).run();
  const before = (await db.prepare("SELECT * FROM history ORDER BY cursor").all()).results;

  await migrate(name => name >= "0003");
  const after = (await db.prepare("SELECT * FROM history ORDER BY cursor").all()).results;
  assert.deepEqual(after.map(({ received, due_at, ...row }) => row), before);
  assert.deepEqual(after.map(row => row.due_at), [0, timed.expires, 0, 0, 0]);
  const { devices } = await call("devices");
  assert.deepEqual(devices.map(d => [d.created, d.lastSeen, d.label]), [[0, 0, null], [0, 0, null]]);
  const page = await client(peer)("pull", { cursor: 1 });
  assert.equal(page.reset, false);
  assert.deepEqual(page.changes.map(c => [c.id, c.deleted, c.expired]).slice(0, 2), [[timed.id, false, false], [manual.id, true, false]]);
  assert.equal(page.changes[2].expired, true);
  assert.match(page.epoch, /^[0-9a-f]{32}$/);
  const rest = await call("pull", { cursor: page.cursor });
  assert.deepEqual(rest.changes.map(c => [c.blob, c.size]), [[true, blob.size]]);
  assert.equal((await call("blob", blob)).length, blob.size);
  assert.equal((await call("push", { ...text(), id: timed.id, expected: timed.nonce })).accepted, true);
  await sweep();
  assert.equal(await health(), 200);
});

test("previous clients keep their wire format for pull, push, blob, receipt and revoke", async t => {
  const { call, client: as, enroll, sweep } = await fixture(t);
  const old = as(await enroll());
  const item = { ...text(), expires: time - 60 };
  const update = { ...text(), id: item.id, expected: item.nonce, expires: time - 30 };
  assert.deepEqual(await old("push", item), { accepted: true });
  assert.deepEqual(await old("push", update), { accepted: true });
  const page = await old("pull", { cursor: 0 });
  for (const field of ["changes", "cursor", "reset", "overdue"]) assert.ok(field in page, field);
  assert.equal(typeof page.overdue, "boolean");
  assert.deepEqual(Object.keys(page.changes[0]).filter(k => k !== "size").sort(),
    ["blob", "cipher", "cursor", "deleted", "expired", "expires", "id", "nonce", "proof"]);
  assert.equal(page.changes[0].expires, update.expires);
  await old("receipt", { id: update.id, nonce: update.nonce }, 204);
  await sweep();
  const expired = await old("pull", { cursor: page.cursor });
  assert.deepEqual(expired.changes.map(c => [c.deleted, c.expired, c.proof]), [[true, true, null]]);
  await call("blob", { id: id(), nonce: id() }, 409);
  const other = await enroll();
  await old("revoke", { device: other.device }, 204);
});
