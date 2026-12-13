import { test } from "node:test";
import assert from "node:assert/strict";
import { readFile, readdir } from "node:fs/promises";
import { createHash, randomBytes, randomUUID } from "node:crypto";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";

const { outputFiles } = await build({ entryPoints: ["index.js"], write: false, format: "esm", bundle: true });
const migration = (await Promise.all((await readdir("migrations")).sort()
  .map(name => readFile("migrations/" + name, "utf8")))).join("\n");
const id = randomUUID;
const credential = () => ({ device: id(), token: randomBytes(32).toString("base64") });
const text = () => ({ id: id(), nonce: id(), expires: 0, deleted: false, cipher: randomBytes(64).toString("base64") });
const deletion = (id) => ({ id, nonce: randomUUID(), expires: 0, deleted: true, proof: randomBytes(32).toString("base64") });
const time = Math.floor(Date.now() / 1000);

async function fixture(t, bindings = {}, limit = 120) {
  const mf = new Miniflare(convertV4MiniflareOptions({
    script: outputFiles[0].text, modules: true, compatibilityDate: "2026-12-01",
    d1Databases: ["DB"], r2Buckets: ["BLOBS"], bindings,
    ratelimits: { RATE: { namespace_id: "1", simple: { limit, period: 60 } } },
  }));
  t.after(() => mf.dispose());
  const db = await mf.getD1Database("DB");
  for (const sql of migration.replace(/--.*/g, "").split(";").filter(s => s.trim())) {
    await db.prepare(sql).run();
  }
  const owner = credential();
  await db.prepare("INSERT INTO devices(id,digest) VALUES(?,?)")
    .bind(owner.device, createHash("sha256").update(owner.token).digest("base64")).run();
  const client = (auth = owner) => async (path, body = {}, status = 200) => {
    const headers = { Authorization: "Bearer " + auth.token, "X-Device": auth.device };
    const stream = path === "stream";
    if (stream) headers["X-Object"] = body.key;
    const reply = await mf.dispatchFetch("https://example.org/v1/" + path, {
      method: stream ? "PUT" : "POST", headers,
      body: stream ? body.bytes : JSON.stringify(body),
    });
    assert.equal(reply.status, status, path);
    if (status === 204) return;
    if (path === "blob" && status === 200) return Buffer.from(await reply.arrayBuffer());
    return reply.json();
  };
  return {
    db, owner, client, call: client(), bucket: await mf.getR2Bucket("BLOBS"),
    sweep: async () => (await mf.getWorker()).scheduled(),
    health: async () => (await mf.dispatchFetch("https://example.org/health")).status,
  };
}

test("rotating unknown credentials cannot evade the pre-authentication limit", async t => {
  const { client, health } = await fixture(t, {}, 2);
  await client(credential())("pull", { cursor: 0 }, 401);
  await client(credential())("pull", { cursor: 0 }, 401);
  assert.equal(await health(), 429);
});

test("pairing binds credentials to device, revocation is irreversible", async t => {
  const { client, call, owner } = await fixture(t);
  const peer = credential();
  await client(peer)("pull", { cursor: 0 }, 401);
  await call("pair", peer, 204);
  await call("pair", peer, 204);
  await client(peer)("pull", { cursor: 0 });
  await client({ ...peer, device: owner.device })("pull", { cursor: 0 }, 401);
  await call("revoke", { device: peer.device }, 204);
  await client(peer)("pull", { cursor: 0 }, 401);
  await call("pair", peer, 409);
  await call("revoke", { device: owner.device }, 400);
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
  const next = await call("pull", { cursor: snapshot.cursor });
  assert.equal(next.changes.length, 1);
  const end = await call("pull", { cursor: next.cursor });
  assert.equal(end.cursor, changes[0].cursor);
  assert.equal((await call("push", { ...b, nonce: id() })).accepted, false);
});

test("receipts cover exact version, grace is bounded, pinned items survive", async t => {
  const { call, sweep, health } = await fixture(t);
  assert.equal(await health(), 200);
  const due = { ...text(), expires: time-1 };
  const lost = { ...text(), expires: time-15*86400 };
  const pinned = text();
  await call("push", due);
  await call("push", lost);
  await call("push", pinned);
  await call("receipt", { id: due.id, nonce: id() }, 204);
  await sweep();
  assert.equal(await health(), 503);
  const before = await call("pull", { cursor: 0 });
  assert.equal(before.overdue, true);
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
});

test("streamed R2 reservations are single-use, orphan cleanup protects live objects", async t => {
  const { call, db, bucket, sweep } = await fixture(t);
  const bytes = randomBytes(2*1024*1024+1);
  const nonce = id();
  const { key, url } = await call("upload", { nonce, size: bytes.length });
  assert.equal(url, null);
  const abandoned = await call("upload", { nonce: id(), size: bytes.length });
  await call("stream", { key: abandoned.key, bytes }, 204);
  await call("stream", { key, bytes }, 204);
  await call("stream", { key, bytes }, 409);
  const row = { id: id(), nonce, expires: 0, deleted: false, key };
  await call("push", { ...row, nonce: id() }, 409);
  await call("push", row);
  assert.deepEqual(await call("blob", row), bytes);
  await db.prepare("UPDATE uploads SET deadline=1").run();
  await sweep();
  assert.ok(await bucket.head(key));
  assert.equal(await bucket.head(abandoned.key), null);
  await call("push", deletion(row.id));
  await sweep();
  assert.equal(await bucket.head(key), null);
});

test("direct S3 presign binds size and prevents overwrite", async t => {
  const { call } = await fixture(t, {
    ACCOUNT_ID: randomBytes(16).toString("hex"), R2_BUCKET: "test",
    R2_ACCESS_KEY_ID: id(), R2_SECRET_ACCESS_KEY: id(),
  });
  const result = await call("upload", { nonce: id(), size: 1024*1024 });
  const url = new URL(result.url);
  assert.equal(url.searchParams.get("X-Amz-SignedHeaders"), "content-length;host;if-none-match");
  assert.equal(url.searchParams.get("X-Amz-Expires"), "300");
  assert.equal(url.pathname, "/test/" + result.key);
});
