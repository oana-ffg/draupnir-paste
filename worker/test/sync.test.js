import { test } from "node:test";
import assert from "node:assert/strict";
import { readFile, readdir } from "node:fs/promises";
import { createHash, randomBytes, randomUUID } from "node:crypto";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import relay from "../index.js";
import { PAGE, gapRows, gapStatements } from "../gap.js";

const bundle = async options => (await build({ ...options, write: false, format: "esm", bundle: true })).outputFiles[0].text;
const worker = await bundle({ entryPoints: ["index.js"] });
const migrations = await Promise.all((await readdir("migrations")).sort()
  .map(async name => ({ name, sql: await readFile("migrations/" + name, "utf8") })));
const id = randomUUID;
const key32 = () => randomBytes(32).toString("base64");
const sha256 = value => createHash("sha256").update(value).digest("base64");
const credential = () => ({ device: id(), token: key32() });
const time = Math.floor(Date.now() / 1000);
const DAY = 86400;
const today = Math.floor(time / DAY) * DAY;
const INLINE_PLUS = 32 * 1024 + 1;
// Versions as v2 clients send them: retention inputs instead of an expiry.
const text = (anchor = today) => ({
  id: id(), nonce: id(), keep: false, anchor, grace: 0, deleted: false, cipher: randomBytes(64).toString("base64"),
});
const deletion = id => ({ id, nonce: randomUUID(), keep: false, anchor: 0, grace: 0, deleted: true, proof: key32() });
const policy = days => ({ days, at: time, nonce: id(), mac: key32() });
const POLICY_RECORD = "00000000-0000-4000-8000-000000000001";

async function migrate(db, names) {
  for (const { sql } of migrations.filter(m => names(m.name))) {
    for (const statement of sql.replace(/--.*/g, "").split(";").filter(s => s.trim())) {
      await db.prepare(statement).run();
    }
  }
}

async function fixture(t, { bindings = {}, limit = 120, upgrade = true, script = worker } = {}) {
  const logs = [];
  const mf = new Miniflare(convertV4MiniflareOptions({
    script, modules: true, compatibilityDate: "2026-12-01", handleStructuredLogs: log => logs.push(log),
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
  const fetch = (path, init) => mf.dispatchFetch("https://example.org/" + path, init);
  const headers = auth => auth ? { Authorization: "Bearer " + auth.token, "X-Device": auth.device } : {};
  const client = (auth = owner) => async (path, body = {}, status = 200) => {
    const stream = path === "stream";
    const extra = stream ? { "X-Object": body.key } : {};
    const reply = await fetch("v2/" + path, {
      method: stream ? "PUT" : "POST", headers: { ...headers(auth), ...extra },
      body: stream ? body.bytes : JSON.stringify(body),
    });
    assert.equal(reply.status, status, path);
    if (status === 204) return;
    if (path === "blob" && status === 200) return Buffer.from(await reply.arrayBuffer());
    return reply.json();
  };
  return {
    mf, db, owner, enroll, client, call: client(), bucket: await mf.getR2Bucket("BLOBS"), fetch, headers, logs,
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

  // A ticket never admits a device ID that is already registered.
  const taken = key32();
  await call("ticket", { digest: sha256(taken), check });
  await anonymous("join", { ticket: taken, check, device: owner.device, digest: sha256(key32()), label: null }, 403);

  const issuer = await enroll();
  for (let i = 0; i < 4; i++) await client(issuer)("ticket", { digest: sha256(key32()), check });
  await client(issuer)("ticket", { digest: sha256(key32()), check }, 409);
  await call("revoke", { device: issuer.device }, 204);
  const open = await db.prepare("SELECT count(*) AS n FROM tickets WHERE issuer=?").bind(issuer.device).first();
  assert.equal(open.n, 0);
});

test("a ticket of an issuer revoked after authentication is never written", async t => {
  // Revoke the issuer between its authentication and the ticket write.
  const source = (await readFile("index.js", "utf8")).replace("const [insert, row] = await DB.batch([", `await DB.batch([
      DB.prepare("UPDATE devices SET revoked=1 WHERE id=?").bind(device),
      DB.prepare("DELETE FROM tickets WHERE issuer=? AND device IS NULL").bind(device),
    ]);
    const [insert, row] = await DB.batch([`);
  const script = await bundle({ stdin: { contents: source, resolveDir: process.cwd() } });
  const { call, client, db } = await fixture(t, { script });
  const ticket = key32(), check = key32();
  await call("ticket", { digest: sha256(ticket), check }, 409);
  assert.equal((await db.prepare("SELECT count(*) AS n FROM tickets").first()).n, 0);
  const peer = credential();
  await client(null)("join", { ticket, check, device: peer.device, digest: sha256(peer.token) }, 403);
  await client(peer)("pull", { cursor: 0 }, 401);
});

test("a ticket of a revoked issuer is not redeemable, and one expiry decision admits a device", async t => {
  const { call, client, db } = await fixture(t);
  const issuer = credential();
  await db.prepare("INSERT INTO devices(id,digest) VALUES(?,?)").bind(issuer.device, sha256(issuer.token)).run();
  const stale = key32(), check = key32();
  await client(issuer)("ticket", { digest: sha256(stale), check });
  // Revoked without the ticket cleanup, as by a concurrent request.
  await db.prepare("UPDATE devices SET revoked=1 WHERE id=?").bind(issuer.device).run();
  const peer = credential();
  await client(null)("join", { ticket: stale, check, device: peer.device, digest: sha256(peer.token) }, 403);
  await client(peer)("pull", { cursor: 0 }, 401);

  // A ticket that expires while the device is admitted still admits it.
  const ticket = key32();
  await call("ticket", { digest: sha256(ticket), check });
  await db.prepare(`CREATE TRIGGER expire_during_admission AFTER INSERT ON devices
    BEGIN UPDATE tickets SET expires=unixepoch()-1; END`).run();
  await client(null)("join", { ticket, check, device: peer.device, digest: sha256(peer.token) }, 204);
  await client(peer)("pull", { cursor: 0 });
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

test("idempotence reports the current version, delete wins, snapshots continue past pruning", async t => {
  const { call, sweep, db } = await fixture(t);
  const a = text();
  const b = { ...text(), id: a.id, expected: a.nonce };
  assert.deepEqual(await call("push", a), { accepted: true, current: a.nonce });
  const first = await call("pull", { cursor: 0 });
  await call("push", { ...b, expected: null }, 409);
  await call("push", b);
  await call("push", { ...b, nonce: id() }, 409);
  // A replay of an operation that a later version replaced says so.
  assert.deepEqual(await call("push", { ...a, expected: b.nonce }), { accepted: true, current: b.nonce });
  const second = await call("pull", { cursor: first.cursor });
  assert.equal(second.changes.length, 1);
  assert.equal(second.changes[0].cipher, b.cipher);
  assert.ok(second.cursor > first.cursor);
  for (let i = 0; i < 17; i++) await call("push", text());
  const remove = deletion(a.id);
  await call("push", { ...remove, proof: null }, 400);
  await call("push", { ...remove, anchor: today }, 400);
  await call("push", remove);
  const { changes } = await call("pull", { cursor: second.cursor + 17 });
  assert.equal(changes[0].deleted, true);
  assert.equal(changes[0].expired, false);
  assert.equal(changes[0].proof, remove.proof);
  await call("push", b, 409);
  await db.prepare("UPDATE history SET deleted_at=1 WHERE deleted_at>0").run();
  await sweep();
  const below = await call("pull", { cursor: first.cursor });
  assert.deepEqual([below.reset, below.restore], [true, false]);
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
});

// The [rank, cursor] a device continues a gap from after this row.
const continueAfter = row => row.deleted ? [-2, -row.cursor] : [row.anchor ?? -1, row.cursor];

async function fillGap(call, cursor, top) {
  const seen = [];
  let before = null;
  for (;;) {
    const page = await call("pull", { cursor, top, before });
    assert.equal(page.cursor, cursor);
    if (!page.changes.length) return seen;
    seen.push(...page.changes);
    before = continueAfter(page.changes.at(-1));
  }
}

const insertV1 = (db, row) => db.prepare("INSERT INTO history(id,nonce,expires,cipher) VALUES(?,?,0,?)")
  .bind(row.id, row.nonce, row.cipher).run();

test("a gap fills newest capture day first, then undated v1 clips, then tombstones and signed deletions in stream order", async t => {
  const { call, sweep, db } = await fixture(t);
  const v1 = [text(), text()];
  for (const row of v1) await insertV1(db, row);
  const days = [3, 1, 2, 0, 1].map(back => text(today - back * DAY));
  for (const row of days) await call("push", row);
  const expired = text(today - 20 * DAY);
  await call("push", expired);
  const removed = text(today);
  await call("push", removed);
  const remove = deletion(removed.id);
  await call("push", remove);
  await call("policy", policy(1), 204);
  await db.prepare("UPDATE history SET received=0").run();
  await sweep();
  // The signed deletion is pruned from history but stays in the stream.
  await db.prepare("UPDATE history SET deleted_at=1 WHERE deleted_at>0 AND expired=0").run();
  await sweep();
  const { head, changes } = await call("pull", { cursor: 0 });
  assert.equal(head, Math.max(...changes.map(c => c.cursor)));
  // Rows after the top belong to the forward stream, not the gap.
  await call("push", text(today));
  const seen = await fillGap(call, 0, head);
  assert.deepEqual(seen.slice(0, 5).map(c => c.id), [3, 4, 1, 2, 0].map(i => days[i].id));
  assert.deepEqual(seen.slice(5, 7).map(c => c.id), [v1[1].id, v1[0].id]);
  assert.deepEqual(new Set(seen.slice(7).map(c => c.id)), new Set([expired.id, removed.id]));
  // They come as the stream has them: by cursor, ascending.
  assert.ok(seen.slice(7).every(c => c.deleted) && seen[7].cursor < seen[8].cursor);
  assert.equal(seen.find(c => c.id === removed.id).proof, remove.proof);
  assert.equal(seen.length, 9);
  // The page carries the same fields as the forward stream.
  const forward = (await call("pull", { cursor: 0 })).changes.find(c => c.id === days[0].id);
  assert.deepEqual(seen.find(c => c.id === days[0].id), forward);
});

test("a gap page holds at most one blob and sixteen rows, checks its bounds and detects a restore", async t => {
  const { call, db } = await fixture(t);
  const bytes = randomBytes(INLINE_PLUS);
  const nonce = id();
  const { key } = await call("upload", { nonce, size: bytes.length });
  await call("stream", { key, bytes }, 204);
  for (let i = 0; i < 20; i++) await call("push", text(today - DAY));
  const blob = { id: id(), nonce, keep: false, anchor: today - DAY, grace: 0, deleted: false, key };
  await call("push", blob);
  for (let i = 0; i < 3; i++) await call("push", text(today));
  const { head } = await call("pull", { cursor: 0 });
  // Today first. The blob, newest of its day, gets a page of its own.
  const first = await call("pull", { cursor: 0, top: head, before: null });
  assert.equal(first.changes.length, 3);
  const alone = await call("pull", { cursor: 0, top: head, before: continueAfter(first.changes.at(-1)) });
  assert.deepEqual(alone.changes.map(c => [c.id, c.size]), [[blob.id, bytes.length]]);
  const second = await call("pull", { cursor: 0, top: head, before: continueAfter(alone.changes[0]) });
  assert.equal(second.changes.length, 16);
  // A catch-up gap starts after the device's cursor.
  const after = await call("pull", { cursor: second.changes[0].cursor, top: head, before: null });
  assert.ok(after.changes.every(c => c.cursor > second.changes[0].cursor));
  for (const bad of [{ top: 0 }, { top: head, before: [1] }, { top: head, before: [1, "2"] }, { top: "1" }]) {
    await call("pull", { cursor: 0, ...bad }, 400);
  }
  // The gap's top lies beyond what a replaced database ever issued.
  await db.prepare("DELETE FROM history WHERE cursor>?").bind(head - 5).run();
  const restored = await call("pull", { cursor: 0, top: head, before: null });
  assert.deepEqual([restored.restore, restored.reset, restored.changes.length, restored.cursor], [true, true, 0, 0]);
});

test("only the stream scans for overdue items", async t => {
  const { call, db } = await fixture(t);
  await call("policy", policy(1), 204);
  await call("push", text(today - 10 * DAY));
  await call("push", text(today - 10 * DAY));
  await db.prepare("UPDATE history SET received=0").run();
  const stream = await call("pull", { cursor: 0 });
  assert.ok(stream.overdueSince !== null);
  const gap = await call("pull", { cursor: 0, top: stream.head, before: null });
  assert.equal(gap.overdueSince, null);
});

// Keep real D1 query plans and count the whole request, including auth,
// first() calls (which normally discard metadata), and every batch part.
function meteredRelay(t, { db, owner, headers, bucket }) {
  let reads = 0;
  function count(part) {
    reads += part.meta.rows_read;
    return part;
  }
  function statement(raw) {
    return {
      raw,
      bind: (...args) => statement(raw.bind(...args)),
      all: async () => count(await raw.all()),
      run: async () => count(await raw.run()),
      first: async () => count(await raw.all()).results[0] ?? null,
    };
  }
  const DB = {
    prepare: sql => statement(db.prepare(sql)),
    batch: async parts => (await db.batch(parts.map(part => part.raw))).map(count),
  };
  const env = { DB, BLOBS: bucket, RATE: { limit: () => ({ success: true }) } };
  function check(name, budget) {
    t.diagnostic(`${name} read ${reads} rows`);
    assert.ok(reads > 0 && reads <= budget, `${name} read ${reads} rows`);
    reads = 0;
  }
  return {
    async poll(params, budget = 32) {
      const body = JSON.stringify(params);
      const request = new Request("https://example.org/v2/pull", {
        method: "POST", headers: { ...headers(owner), "Content-Length": String(body.length) }, body,
      });
      const reply = await relay.fetch(request, env);
      assert.equal(reply.status, 200);
      check(`pull ${body}`, budget);
      return reply.json();
    },
    async health(status) {
      const reply = await relay.fetch(new Request("https://example.org/health"), env);
      assert.equal(reply.status, status);
      check("health", 20);
    },
    async sweep(budget) {
      await relay.scheduled(null, env);
      check("sweep", budget);
    },
  };
}

test("polls, restore pages and health skip archived, kept and recent history", async t => {
  const f = await fixture(t);
  const { call, db } = f;
  const { poll, health } = meteredRelay(t, f);
  await call("policy", policy(7), 204);
  await db.prepare(`WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<10000)
    INSERT INTO history(id,nonce,cipher,anchor,keep,preserved,received,grace)
    SELECT 'id-'||i,'nonce-'||i,'clip',CASE WHEN i%5=0 THEN ?1 ELSE 0 END,
      i%5=1,i%5=2,CASE WHEN i%5=3 THEN ?1 ELSE 0 END,CASE WHEN i%5=4 THEN ?1 ELSE 0 END FROM seq`)
    .bind(today).run();
  const late = text(today - 12 * DAY);
  await call("push", late);
  await db.prepare("UPDATE history SET received=0 WHERE id=?").bind(late.id).run();
  const { head } = await call("pull", { cursor: 0 });
  for (const analyze of [false, true]) {
    if (analyze) await db.prepare("ANALYZE").run();
    const idle = await poll({ cursor: head });
    assert.deepEqual(idle.changes, []);
    assert.equal(idle.overdueSince, late.anchor + 7 * DAY);
    assert.equal((await poll({ cursor: head - 1 })).changes[0].id, late.id);
    assert.equal((await poll({ cursor: 0, top: head }, 200)).overdueSince, null);
    assert.equal((await poll({ cursor: 0 }, 100)).changes.length, PAGE);
    await health(503);
  }
  await call("receipt", { items: [{ id: late.id, nonce: late.nonce }] }, 204);
  assert.equal((await poll({ cursor: head })).overdueSince, null);
  await health(200);
});

test("legacy and dated deadlines seek the first warning and sweep only a page", async t => {
  const f = await fixture(t);
  const { db, call } = f;
  const { poll, health, sweep } = meteredRelay(t, f);
  await call("policy", policy(7), 204);
  await db.prepare(`WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<10000)
    INSERT INTO history(id,nonce,cipher,anchor,keep,expires)
    SELECT 'id-'||i,'nonce-'||i,'clip',CASE WHEN i%2 THEN ?1 END,0,?2 FROM seq`)
    .bind(today, today + DAY).run();
  for (const overdue of [false, true]) {
    if (overdue) await db.prepare(`UPDATE history SET expires=?,
      anchor=CASE WHEN anchor IS NOT NULL THEN ? END`).bind(today - 30 * DAY, today - 35 * DAY).run();
    for (const analyze of [false, true]) {
      if (analyze) await db.prepare("ANALYZE").run();
      assert.equal((await poll({ cursor: 10000 })).overdueSince, overdue ? today - 30 * DAY : null);
      await health(overdue ? 503 : 200);
    }
    await sweep(overdue ? 500 : 40);
    const expired = await db.prepare("SELECT count(*) AS n FROM history WHERE expired=1").first();
    assert.equal(expired.n, overdue ? 25 : 0);
  }
});

for (const mode of ["unset", "Never"]) {
  test(`${mode} policy bypasses deadline scans but still runs maintenance`, async t => {
    const f = await fixture(t);
    const { db, call } = f;
    const { poll, health, sweep } = meteredRelay(t, f);
    await db.prepare(`WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<10000)
      INSERT INTO history(id,nonce,cipher,anchor,keep,expires,received,preserved)
      SELECT 'id-'||i,'nonce-'||i,'clip',CASE WHEN i%3!=0 THEN 0 END,
        0,1,CASE WHEN i%3=2 THEN ? ELSE 0 END,i%2 FROM seq`).bind(today - 30 * DAY).run();
    if (mode === "Never") await call("policy", policy(0), 204);
    for (const analyze of [false, true]) {
      if (analyze) await db.prepare("ANALYZE").run();
      assert.equal((await poll({ cursor: 10000 })).overdueSince, null);
      await db.prepare("UPDATE maintenance SET last_success=0").run();
      await sweep(40);
      await health(200);
    }
    assert.equal((await db.prepare("SELECT count(*) AS n FROM history WHERE expired=1").first()).n, 0);
  });
}

test("stream pages merge signed deletions and live versions in cursor order", async t => {
  const f = await fixture(t);
  const { poll } = meteredRelay(t, f);
  await f.db.prepare(`WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<1000)
    INSERT INTO history(cursor,id,nonce,cipher,anchor,keep)
    SELECT 2*i,'id-'||i,'nonce-'||i,'clip',0,1 FROM seq`).run();
  await f.db.prepare(`INSERT INTO deletions(id,cursor,nonce,proof)
    SELECT 'removed-'||id,cursor-1,'removed-'||nonce,'proof' FROM history`).run();
  for (const cursor of [0, PAGE, 999, 2000 - PAGE]) {
    const page = await poll({ cursor }, 100);
    assert.deepEqual(page.changes.map(c => c.cursor), Array.from({ length: PAGE }, (_, i) => cursor + i + 1));
    assert.ok(page.changes.every(c => c.deleted === (c.cursor % 2 === 1)));
  }
});

test("each gap page reads about a page of rows, however long the history", async t => {
  const { call, db } = await fixture(t, { limit: 10_000 });
  // One busy day, older days, undated v1 clips and tombstones.
  for (let i = 0; i < 300; i++) await call("push", text(today - (i < 200 ? 0 : (i % 10) + 1) * DAY));
  // Captured on the Unix epoch day, the earliest a clip can carry.
  for (let i = 0; i < 20; i++) await call("push", { ...text(0), keep: true });
  for (let i = 0; i < 60; i++) await insertV1(db, text());
  for (let i = 0; i < 60; i++) {
    const row = text(today - 2 * DAY);
    await call("push", row);
    await call("push", deletion(row.id));
  }
  const { head } = await call("pull", { cursor: 0 });
  let before = null, rows = 0, last = [Infinity, Infinity];
  const below = (a, b) => a[0] < b[0] || (a[0] === b[0] && a[1] < b[1]);
  for (let page = 0; ; page++) {
    const parts = await db.batch(gapStatements(db, 0, head, before));
    const read = parts.reduce((sum, part) => sum + part.meta.rows_read, 0);
    // Five parts, each about a page, its LIMIT probe and the uploads lookup.
    assert.ok(read <= 5 * 2 * (PAGE + 1), `page ${page} read ${read} rows`);
    const rowsOfPage = gapRows(parts);
    if (!rowsOfPage.length) break;
    rows += rowsOfPage.length;
    // Every row follows the one before, across pages too.
    for (const row of rowsOfPage) {
      const position = continueAfter({ ...row, deleted: !!row.deleted });
      assert.ok(below(position, last), `page ${page} out of order`);
      last = position;
    }
    before = continueAfter(rowsOfPage.at(-1));
  }
  assert.equal(rows, 300 + 20 + 60 + 60);
});

// Rows read and pages taken to fill the gap (from, top].
async function gapReads(db, from, top) {
  let before = null, rows = 0, total = 0, pages = 0, most = 0;
  for (;;) {
    const parts = await db.batch(gapStatements(db, from, top, before));
    const read = parts.reduce((sum, part) => sum + part.meta.rows_read, 0);
    total += read;
    most = Math.max(most, read);
    pages++;
    // A blob ends a page, as in the Worker's response.
    const all = gapRows(parts);
    const blob = all.findIndex(row => row.blob);
    const page = blob < 0 ? all : all.slice(0, Math.max(blob, 1));
    if (!page.length) return { rows, total, pages, most };
    rows += page.length;
    before = continueAfter(page.at(-1));
  }
}

test("a gap over a long synced history reads the history it skips about twice", async t => {
  const { call, db } = await fixture(t, { limit: 10_000 });
  const synced = 1_000;
  for (let i = 0; i < synced; i++) await call("push", text(today - DAY));
  const { head: from } = await call("pull", { cursor: 0 });
  for (let i = 0; i < 100; i++) await call("push", text(today));
  const { head } = await call("pull", { cursor: from });
  const plain = await gapReads(db, from, head);
  assert.equal(plain.rows, 100);
  // The skipped history is read only once the newest day runs out.
  assert.ok(plain.total <= 2 * synced + plain.pages * 5 * 2 * (PAGE + 1), JSON.stringify(plain));
  // A blob fills a page alone, so the day above still leaves no room.
  await db.prepare("UPDATE history SET object_key='blob-'||cursor,cipher=NULL WHERE cursor>?").bind(from).run();
  const blobs = await gapReads(db, from, head);
  assert.equal(blobs.rows, 100);
  assert.ok(blobs.total <= 2 * synced + blobs.pages * 5 * 2 * (PAGE + 1), JSON.stringify(blobs));
});

test("gap pages keep their index plans once the database has statistics", async t => {
  const { call, db } = await fixture(t, { limit: 10_000 });
  for (let i = 0; i < 600; i++) await call("push", text(today));
  for (let i = 0; i < 100; i++) await call("push", text(today - (i % 5 + 1) * DAY));
  const { head: from } = await call("pull", { cursor: 0 });
  for (let i = 0; i < 40; i++) await call("push", text(today));
  const { head } = await call("pull", { cursor: from });
  await db.prepare("ANALYZE").run();
  const snapshot = await gapReads(db, 0, head);
  assert.equal(snapshot.rows, 740);
  assert.ok(snapshot.most <= 5 * 2 * (PAGE + 1), JSON.stringify(snapshot));
  const news = await gapReads(db, from, head);
  assert.equal(news.rows, 40);
  assert.ok(news.total <= 2 * 700 + news.pages * 5 * 2 * (PAGE + 1), JSON.stringify(news));
});

test("a later signed deletion replaces an earlier one, also after pruning", async t => {
  const { call, sweep, db } = await fixture(t);
  const a = text();
  const bad = deletion(a.id);
  await call("push", a);
  await call("push", bad);
  const page = await call("pull", { cursor: 0 });
  // Peers rejected the first proof. A genuine deletion still reaches them.
  const good = deletion(a.id);
  assert.deepEqual(await call("push", good), { accepted: true, current: good.nonce });
  const repaired = await call("pull", { cursor: page.cursor });
  assert.deepEqual(repaired.changes.map(c => [c.id, c.proof]), [[a.id, good.proof]]);
  await db.prepare("UPDATE history SET deleted_at=1 WHERE deleted_at>0").run();
  await sweep();
  const later = deletion(a.id);
  assert.equal((await call("push", later)).accepted, true);
  const rows = (await call("pull", { cursor: 0 })).changes.filter(c => c.id === a.id);
  assert.deepEqual(rows.map(c => c.proof), [later.proof]);
  // A put still never revives the ID.
  await call("push", { ...text(), id: a.id }, 409);
});

test("records must use canonical Base64", async t => {
  const { call, client } = await fixture(t);
  const a = text();
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
  const at = a.cipher.length - 3;
  const cipher = a.cipher.slice(0, at) + alphabet[alphabet.indexOf(a.cipher[at]) + 1] + a.cipher.slice(at + 1);
  assert.equal(Buffer.from(cipher, "base64").toString("base64"), a.cipher);
  await call("push", { ...a, cipher }, 400);
  await call("push", { ...a, cipher: a.cipher.replace(/=*$/, "") }, 400);
  await call("push", { ...a, anchor: today + 1 }, 400);
  await call("push", a);
  // 31 zero bytes end in "A=": "B=" decodes the same but is not canonical.
  const label = Buffer.alloc(31).toString("base64");
  await client()("label", { label: label.slice(0, -2) + "B=" }, 400);
  await client()("label", { label }, 204);
});

test("nothing expires before a device sets the policy, which then applies to every row", async t => {
  const { call, sweep } = await fixture(t);
  const old = text(today - 60 * DAY);
  const kept = { ...text(today - 60 * DAY), keep: true };
  const graced = { ...text(today - 60 * DAY), grace: today + DAY };
  for (const row of [old, kept, graced]) await call("push", row);
  await call("receipt", { items: [old, kept, graced].map(({ id, nonce }) => ({ id, nonce })) }, 204);
  await sweep();
  const before = await call("pull", { cursor: 0 });
  assert.equal(before.policy, null);
  assert.ok(before.changes.every(row => !row.deleted));
  await call("policy", { ...policy(0), mac: "short" }, 400);
  await call("policy", policy(0), 204);
  await sweep();
  assert.equal((await call("pull", { cursor: before.cursor })).changes.length, 0);
  const month = { ...policy(30), at: time + 1 };
  await call("policy", month, 204);
  await sweep();
  const after = await call("pull", { cursor: before.cursor });
  assert.deepEqual(after.policy, month);
  assert.deepEqual(after.changes.map(c => [c.id, c.expired]), [[old.id, true]]);
  const row = (await call("pull", { cursor: 0 })).changes.find(c => c.id === kept.id);
  assert.deepEqual([row.keep, row.anchor, row.grace], [true, kept.anchor, 0]);
});

test("health stays up in the normal archive window, overdue only past the threshold", async t => {
  const { call, sweep, health, db } = await fixture(t);
  await call("policy", policy(1), 204);
  await sweep();
  // Due today and yesterday: inside the window an archive needs.
  const due = text(today - DAY);
  const day = text(today - 2 * DAY);
  await call("push", due);
  await call("push", day);
  await db.prepare("UPDATE history SET received=0").run();
  assert.equal(await health(), 200);
  let page = await call("pull", { cursor: 0 });
  assert.equal(page.overdueSince, null);
  const late = text(today - 3 * DAY);
  await call("push", late);
  await db.prepare("UPDATE history SET received=0").run();
  assert.equal(await health(), 503);
  page = await call("pull", { cursor: 0 });
  assert.equal(page.overdueSince, late.anchor + DAY);
  await call("receipt", { items: [due, day, late].map(({ id, nonce }) => ({ id, nonce })) }, 204);
  assert.equal(await health(), 200);
  await sweep();
  page = await call("pull", { cursor: page.cursor });
  assert.deepEqual(page.changes.map(c => c.expired), [true, true, true]);
});

test("receipts cover exact version, grace is bounded from receipt time, kept items survive", async t => {
  const { call, sweep, health, db } = await fixture(t);
  await call("policy", policy(1), 204);
  const due = text(today - DAY);
  const lost = text(today - 16 * DAY);
  const pinned = { ...text(today - 16 * DAY), keep: true };
  await call("push", due);
  await call("push", lost);
  await call("push", pinned);
  // A slow device clock cannot shorten the grace: it starts at receipt.
  await sweep();
  let page = await call("pull", { cursor: 0 });
  assert.ok(page.changes.every(row => !row.deleted));
  assert.equal(page.overdueSince, null);
  await db.prepare("UPDATE history SET received=0 WHERE id=?").bind(lost.id).run();
  await call("receipt", { items: [{ id: due.id, nonce: id() }] }, 204);
  await sweep();
  assert.equal(await health(), 200);
  const before = await call("pull", { cursor: 0 });
  assert.equal(before.overdueSince, null);
  assert.ok(before.changes.find(row => row.id === lost.id).expired);
  assert.deepEqual(await call("push", { ...lost, nonce: id() }), { accepted: false, current: before.changes.find(row => row.id === lost.id).nonce });
  assert.ok(before.changes.find(row => row.id === due.id).cipher);
  await call("receipt", { items: [{ id: due.id, nonce: due.nonce }] }, 204);
  await sweep();
  const after = await call("pull", { cursor: before.cursor });
  assert.equal(after.overdueSince, null);
  assert.deepEqual(after.changes.map(row => row.id), [due.id]);
  assert.equal(after.changes[0].expired, true);
  assert.equal(await health(), 200);
  await call("receipt", { items: [] }, 400);
  await call("receipt", { id: due.id, nonce: due.nonce }, 400);
  await call("receipt", { items: Array.from({ length: 65 }, () => ({ id: id(), nonce: id() })) }, 400);
});

test("a signed delete replaces an expiry so every archive purges the item", async t => {
  const { call, client, enroll, sweep, db } = await fixture(t);
  await call("policy", policy(1), 204);
  const archiver = client(await enroll());
  const item = text(today - 2 * DAY);
  const retired = text(today - 2 * DAY);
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
  // Also after the expiry tombstone itself was pruned.
  await db.prepare("UPDATE history SET deleted_at=1 WHERE id=?").bind(retired.id).run();
  await sweep();
  const late = deletion(retired.id);
  assert.equal((await call("push", late)).accepted, true);
  const pruned = await archiver("pull", { cursor: purge.cursor });
  assert.deepEqual(pruned.changes.map(c => [c.id, c.expired, c.proof]), [[retired.id, false, late.proof]]);
  await call("push", { ...text(), id: retired.id }, 409);
});

test("the epoch and key check are stable, and a cursor beyond the head is a restore", async t => {
  const { call, db } = await fixture(t);
  const first = await call("pull", { cursor: 0 });
  assert.match(first.epoch, /^[0-9a-f]{32}$/);
  assert.ok(Math.abs(first.serverTime - Date.now() / 1000) < 5);
  assert.equal(first.keycheck, null);
  const check = key32();
  assert.deepEqual(await call("keycheck", { check }), { check });
  assert.deepEqual(await call("keycheck", { check: key32() }), { check });
  await call("keycheck", { check: "short" }, 400);
  for (let i = 0; i < 3; i++) await call("push", text());
  const page = await call("pull", { cursor: 0 });
  assert.deepEqual([page.epoch, page.keycheck, page.reset, page.restore], [first.epoch, check, false, false]);
  // Restored from a copy older than this client's cursor, same epoch.
  await db.prepare("DELETE FROM history WHERE cursor=?").bind(page.cursor).run();
  const restored = await call("pull", { cursor: page.cursor });
  assert.deepEqual([restored.reset, restored.restore, restored.cursor], [true, true, 0]);
});

test("a missing R2 object is gone, a superseded version conflicts, records resolve by version", async t => {
  const { call, bucket } = await fixture(t);
  const bytes = randomBytes(INLINE_PLUS);
  const nonce = id();
  const { key } = await call("upload", { nonce, size: bytes.length });
  await call("stream", { key, bytes }, 204);
  const row = { id: id(), nonce, keep: false, anchor: today, grace: 0, deleted: false, key };
  await call("push", row);
  const { changes: [blob] } = await call("pull", { cursor: 0 });
  assert.equal(blob.blob, true);
  assert.equal(blob.size, bytes.length);
  assert.deepEqual((await call("record", { id: row.id, nonce })).change, blob);
  await bucket.delete(key);
  await call("blob", row, 410);
  await call("push", { ...row, key: undefined, nonce: id(), expected: nonce, metadata: key32() }, 410);
  const edit = { ...text(), id: row.id, expected: nonce };
  await call("push", edit);
  await call("blob", row, 409);
  assert.equal((await call("record", { id: row.id, nonce })).change, null);
  assert.equal((await call("record", { id: row.id, nonce: edit.nonce })).change.cipher, edit.cipher);
});

test("streamed R2 reservations are single-use, orphan cleanup protects live objects", async t => {
  const { call, db, bucket, sweep } = await fixture(t);
  const bytes = randomBytes(2 * 1024 * 1024 + 1);
  const nonce = id();
  const { key, url } = await call("upload", { nonce, size: bytes.length });
  assert.equal(url, null);
  const lease = await db.prepare("SELECT deadline - unixepoch() AS left FROM uploads WHERE object_key=?").bind(key).first();
  assert.ok(lease.left >= 600 + 64 - 2 && lease.left <= 600 + 65);
  const abandoned = await call("upload", { nonce: id(), size: bytes.length });
  await call("stream", { key: abandoned.key, bytes }, 204);
  await call("stream", { key, bytes }, 204);
  await call("stream", { key, bytes }, 409);
  const row = { id: id(), nonce, keep: false, anchor: today, grace: 0, deleted: false, key };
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
  const result = await call("upload", { nonce: id(), size: 1024 * 1024 });
  const url = new URL(result.url);
  assert.equal(url.searchParams.get("X-Amz-SignedHeaders"), "content-length;host;if-none-match");
  assert.equal(url.searchParams.get("X-Amz-Expires"), "300");
  assert.equal(url.pathname, "/test/" + result.key);
});

// Rows exactly as the v1 Worker wrote them.
const writeV1 = db => (row, deletedAt = 0, expired = 0, key = null) => db.prepare(`INSERT INTO history
  (id,nonce,expires,cipher,object_key,deleted_at,expired,proof) VALUES(?,?,?,?,?,?,?,?)`)
  .bind(row.id, row.nonce, row.expires ?? 0, deletedAt || key ? null : row.cipher, key, deletedAt, expired, row.proof ?? null).run();

test("archive warnings choose the oldest effective deadline across both protocols", async t => {
  const { call, db, health } = await fixture(t);
  const legacy = { ...text(), expires: today - 5 * DAY };
  await writeV1(db)(legacy);
  const late = { ...text(today - 20 * DAY), grace: today - 4 * DAY };
  await call("push", late);
  await db.prepare("UPDATE history SET received=0 WHERE id=?").bind(late.id).run();
  const status = async (due) => {
    assert.equal((await call("pull", { cursor: 0 })).overdueSince, due);
    assert.equal(await health(), due === null ? 200 : 503);
  };
  await status(null); // No policy yet.
  await call("policy", policy(7), 204);
  await status(legacy.expires);
  await call("receipt", { items: [{ id: legacy.id, nonce: legacy.nonce }] }, 204);
  await status(late.grace);
  await call("policy", { ...policy(30), at: time + 1 }, 204);
  await status(null);
  await call("policy", { ...policy(0), at: time + 2 }, 204);
  await status(null);
});

test("the v2 migration upgrades a populated database without losing rows or credentials", async t => {
  const { call, client, db, migrate, enroll, sweep, bucket, health } = await fixture(t, { upgrade: false });
  const peer = await enroll();
  const write = writeV1(db);
  const live = text();
  const timed = { ...text(), expires: time + 10 * DAY };
  const manual = deletion(id());
  const blob = { id: id(), nonce: id(), key: id(), size: 40000 };
  await write({ ...text(), id: POLICY_RECORD });
  await write(live);
  await write(timed);
  await write(manual, time);
  await write({ id: id(), nonce: id() }, time, 1);
  await db.prepare("INSERT INTO uploads VALUES(?,?,?,?,?)").bind(blob.key, peer.device, blob.nonce, blob.size, time + 600).run();
  await bucket.put(blob.key, randomBytes(blob.size));
  await write(blob, 0, 0, blob.key);
  await db.prepare("INSERT INTO operations SELECT nonce,id FROM history").run();
  await db.prepare("INSERT INTO retired VALUES(?,?)").bind(id(), 1).run();
  const before = (await db.prepare("SELECT * FROM history WHERE id!=? ORDER BY cursor").bind(POLICY_RECORD).all()).results;

  await migrate(name => name >= "0003");
  const after = (await db.prepare("SELECT * FROM history ORDER BY cursor").all()).results;
  assert.deepEqual(after.map(({ received, keep, anchor, grace, metadata, ...row }) => row), before);
  assert.ok(after.every(row => row.received === 0 && row.keep === null && row.anchor === null && row.grace === 0 && row.metadata === null));
  // The v1 policy record is retired, so its cursor stays issued.
  assert.ok(await db.prepare("SELECT 1 FROM retired WHERE id=?").bind(POLICY_RECORD).first());
  const { devices } = await call("devices");
  assert.deepEqual(devices.map(d => [d.created, d.lastSeen, d.label]), [[0, 0, null], [0, 0, null]]);
  const page = await client(peer)("pull", { cursor: 2 });
  assert.deepEqual([page.reset, page.restore], [false, false]);
  assert.deepEqual(page.changes.map(c => [c.id, c.deleted, c.expired, c.anchor, c.expires]).slice(0, 2),
    [[timed.id, false, false, null, timed.expires], [manual.id, true, false, null, 0]]);
  assert.equal(page.changes[2].expired, true);
  assert.match(page.epoch, /^[0-9a-f]{32}$/);
  const rest = await call("pull", { cursor: page.cursor });
  assert.deepEqual(rest.changes.map(c => [c.blob, c.size]), [[true, blob.size]]);
  assert.equal((await call("blob", blob)).length, blob.size);
  assert.equal((await call("push", { ...text(), id: timed.id, expected: timed.nonce })).accepted, true);
  // A v1 row keeps the expiry it was written with.
  await call("policy", policy(1), 204);
  await db.prepare("UPDATE history SET expires=? WHERE id=?").bind(time - 15 * DAY, live.id).run();
  await sweep();
  assert.equal((await db.prepare("SELECT expired FROM history WHERE id=?").bind(live.id).first()).expired, 1);
  assert.equal(await health(), 200);
});

test("the v2 migration refuses a manual deletion without a proof before changing anything", async t => {
  const { db, migrate, call } = await fixture(t, { upgrade: false });
  const proofless = { id: id(), nonce: id() };
  await writeV1(db)(proofless, time);
  await assert.rejects(migrate(name => name >= "0003"), /CHECK constraint/);
  const columns = (await db.prepare("PRAGMA table_info(history)").all()).results.map(c => c.name);
  assert.ok(!columns.includes("received"));
  // The recovery in the README: such a deletion becomes an expiry.
  await db.prepare("UPDATE history SET expired=1 WHERE deleted_at>0 AND expired=0 AND proof IS NULL").run();
  await migrate(name => name >= "0003");
  const { changes } = await call("pull", { cursor: 0 });
  assert.deepEqual(changes.map(c => [c.id, c.deleted, c.expired, c.proof]), [[proofless.id, true, true, null]]);
});

test("the last protocol v1 client is told to update and nothing changes", async t => {
  // The requests of the protocol v1 client (e7ad4fc), byte for byte in shape.
  // It turns any non-2xx answer into an error before touching its store, so
  // it keeps its history and queue and retries after it is updated.
  const { db, fetch, headers, owner } = await fixture(t);
  const before = JSON.stringify(await Promise.all(["history", "devices", "operations", "uploads", "tickets"]
    .map(async table => (await db.prepare(`SELECT * FROM ${table}`).all()).results)));
  const item = { id: id(), nonce: id(), expires: time + 30 * DAY, deleted: false, proof: null, expected: null,
    cipher: randomBytes(64).toString("base64") };
  const requests = [
    ["pull", { cursor: 0 }],
    ["push", item],
    ["push", { ...item, nonce: id(), deleted: true, cipher: undefined, proof: key32() }],
    ["upload", { nonce: id(), size: INLINE_PLUS }],
    ["blob", { id: item.id, nonce: item.nonce }],
    ["receipt", { id: item.id, nonce: item.nonce }],
    ["pair", { device: id(), token: key32() }],
    ["revoke", { device: owner.device }],
  ];
  for (const [route, body] of requests) {
    for (const auth of [owner, null]) {
      const reply = await fetch("v1/" + route, {
        method: "POST", headers: { ...headers(auth), "Content-Type": "application/json" }, body: JSON.stringify(body),
      });
      assert.equal(reply.status, 426, route);
      assert.deepEqual(await reply.json(), { ok: false, error: "update_required" });
    }
  }
  const stream = await fetch("v1/stream", {
    method: "PUT", headers: { ...headers(owner), "X-Object": id() }, body: randomBytes(INLINE_PLUS),
  });
  assert.equal(stream.status, 426);
  const after = JSON.stringify(await Promise.all(["history", "devices", "operations", "uploads", "tickets"]
    .map(async table => (await db.prepare(`SELECT * FROM ${table}`).all()).results)));
  assert.equal(after, before);
});

test("failures are logged by route name, never by the request path", async t => {
  const { db, fetch, headers, owner, logs } = await fixture(t);
  await db.prepare("DROP TABLE devices").run();
  const secret = randomBytes(24).toString("hex");
  for (const path of ["v2/pull", "v2/" + secret, "v1x/" + secret]) {
    const reply = await fetch(path, { method: "POST", headers: headers(owner), body: "{}" });
    assert.equal(reply.status, 503, path);
  }
  const lines = logs.map(log => JSON.stringify(log));
  assert.equal(lines.filter(line => line.includes("Sync request failed")).length, 3);
  assert.ok(lines.some(line => line.includes("POST pull")));
  assert.equal(lines.filter(line => line.includes("POST unknown")).length, 2);
  assert.ok(lines.every(line => !line.includes(secret)));
});

test("metadata edits keep exactly the current object, reset preservation and never revive a delete", async t => {
  const { call, db, bucket, sweep } = await fixture(t);
  const bytes = randomBytes(INLINE_PLUS);
  const nonce = id();
  const { key } = await call("upload", { nonce, size: bytes.length });
  await call("stream", { key, bytes }, 204);
  const row = { id: id(), nonce, keep: false, anchor: today, grace: 0, deleted: false, key };
  await call("push", row);
  await db.prepare("UPDATE history SET preserved=1").run();
  const edit = { id: row.id, nonce: id(), expected: nonce, keep: true, anchor: today, grace: 0,
    deleted: false, metadata: randomBytes(160).toString("base64") };
  await call("push", { ...edit, id: id() }, 409);
  await call("push", { ...edit, expected: null }, 400);
  await call("push", { ...edit, key }, 400);
  await call("push", { ...edit, cipher: key32() }, 400);
  await call("push", { ...edit, metadata: "bad!" }, 400);
  await bucket.put(key, bytes.subarray(1));
  await call("push", edit, 410);
  assert.equal((await db.prepare("SELECT nonce FROM history").first()).nonce, nonce);
  await bucket.put(key, bytes);
  await call("push", edit);
  await call("push", edit);
  await call("push", { ...edit, nonce: id() }, 409);
  const { changes: [current] } = await call("pull", { cursor: 0 });
  assert.equal(current.metadata, edit.metadata);
  assert.equal(current.keep, true);
  assert.equal(current.nonce, edit.nonce);
  assert.equal((await db.prepare("SELECT preserved FROM history").first()).preserved, 0);
  await db.prepare("UPDATE uploads SET deadline=1").run();
  await sweep();
  assert.ok(await bucket.head(key));
  assert.deepEqual(await call("blob", edit), bytes);
  await call("push", deletion(row.id));
  await call("push", { ...edit, nonce: id(), expected: edit.nonce }, 409);
  await sweep();
  assert.equal(await bucket.head(key), null);
  assert.equal((await call("pull", { cursor: 0 })).changes[0].metadata, null);
});

test("older or tied policy writes cannot replace a newer Never before a sweep", async t => {
  const { call, sweep, db } = await fixture(t);
  const old = text(today - 20 * DAY);
  await call("push", old);
  await db.prepare("UPDATE history SET received=0").run();
  await call("receipt", { items: [{ id: old.id, nonce: old.nonce }] }, 204);
  const [low, high] = [id(), id()].sort();
  const winner = { ...policy(0), at: time + 100, nonce: high };
  const tied = { ...policy(1), at: winner.at, nonce: low };
  await call("policy", tied, 204);
  await call("policy", winner, 204);
  await call("policy", winner, 204);
  assert.deepEqual(await call("policy", policy(1), 409), winner);
  assert.deepEqual(await call("policy", tied, 409), winner);
  await sweep();
  assert.equal((await db.prepare("SELECT expired FROM history WHERE id=?").bind(old.id).first()).expired, 0);
});

test("the sweep rechecks retention when Never is committed after selection", async t => {
  const { call, db, bucket } = await fixture(t);
  const old = text(today - 20 * DAY);
  await call("push", old);
  await db.prepare("UPDATE history SET received=0").run();
  await call("policy", policy(1), 204);
  await relay.scheduled(null, { BLOBS: bucket, DB: {
    prepare: sql => db.prepare(sql),
    async batch(writes) {
      await call("policy", { ...policy(0), at: time + 1 }, 204);
      return db.batch(writes);
    },
  } });
  assert.equal((await db.prepare("SELECT expired FROM history WHERE id=?").bind(old.id).first()).expired, 0);
});

test("upload garbage collection limits each D1 delete to fifty keys", async t => {
  const { db, owner, sweep } = await fixture(t);
  await db.batch(Array.from({ length: 51 }, () =>
    db.prepare("INSERT INTO uploads VALUES(?,?,?,?,?)").bind(id(), owner.device, id(), 256, 1)));
  const remaining = () => db.prepare("SELECT count(*) AS n FROM uploads").first("n");
  await sweep();
  assert.equal(await remaining(), 1);
  await sweep();
  assert.equal(await remaining(), 0);
});
