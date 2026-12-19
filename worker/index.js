import { AwsV4Signer } from "aws4fetch";
import { DELETION_ROWS, HISTORY, LIVE_ROWS, PAGE, gapRows, gapStatements, position } from "./gap.js";

const INLINE = 32 * 1024;
const MAX_SIZE = 48 * 1024 * 1024;
const DAY = 86_400;
// Unpreserved items expire this long after they fall due. Clients assume at
// most this plus a day of rounding before they stop waiting for the relay.
const GRACE = 14 * DAY;
// Items normally gain a receipt long before they are due. Only a backlog older
// than this is reported, so the health check does not flap while the archiving
// device sleeps.
const OVERDUE_AFTER = 2 * DAY;
const TOMBSTONE_LIFETIME = 60 * DAY;
const TICKET_LIFETIME = 600;
const OPEN_TICKETS = 4;
// Upload leases scale with size at an assumed minimum throughput, so slow
// links finish within the lease. Clients use a shorter budget at the same rate.
const LEASE = 600;
const MIN_RATE = 32 * 1024;
const RETRY_AFTER = 10;
const LAST_SEEN_STEP = 3600;
const RECEIPTS = 64;
const LABEL = 256;
const MAX_DAYS = 36500;
const DAYS = "(SELECT days FROM policy WHERE id=1)";
// When a live row falls due under the account retention policy, so a policy
// change applies to every item at once. A row written by protocol v1 has no
// anchor and keeps the expiry it was written with.
const V1_DUE = "max(expires, received)";
const RETENTION = `${DAYS} * ${DAY}`;
const FLOOR = "max(grace, received)";
const V2_DUE = `max(anchor + ${RETENTION}, ${FLOOR})`;
const DUE = `CASE WHEN anchor IS NULL THEN ${V1_DUE} ELSE ${V2_DUE} END`;
const EXPIRABLE = `deleted_at=0 AND ${DAYS} > 0
  AND CASE WHEN anchor IS NULL THEN expires > 0 ELSE keep = 0 END`;

// Each arm can contribute at most one page to the earliest deadlines.
// Keep ORDER BY and LIMIT inside each arm: a MIN aggregate inside UNION ALL
// can scan an entire index. The minimum enabled retention is one day, so
// only delayed captures need to compare their floor to the current policy.
function dueRows(preserved, cutoff, limit) {
  const live = `deleted_at=0 AND preserved=${preserved}`;
  const dated = `${live} AND keep=0 AND anchor IS NOT NULL`;
  return `SELECT * FROM (
      SELECT id, nonce, ${V1_DUE} AS due_at FROM history INDEXED BY expiry_v1
      WHERE ${live} AND anchor IS NULL AND expires>0 AND ${V1_DUE}<=${cutoff}
      ORDER BY ${V1_DUE} LIMIT ${limit})
    UNION ALL SELECT * FROM (
      SELECT id, nonce, anchor + ${RETENTION} AS due_at FROM history INDEXED BY expiry_capture
      WHERE ${dated} AND ${FLOOR}<=anchor+${DAY} AND anchor<=${cutoff}-${RETENTION}
      ORDER BY anchor LIMIT ${limit})
    UNION ALL SELECT * FROM (
      SELECT id, nonce, ${V2_DUE} AS due_at FROM history INDEXED BY expiry_delayed
      WHERE ${dated} AND ${FLOOR}>anchor+${DAY} AND ${FLOOR}<=${cutoff}
        AND anchor<=${cutoff}-${RETENTION}
      ORDER BY due_at LIMIT ${limit})`;
}

// Gate both searches before entering any index. A policy check in each
// WHERE clause can still walk all matching rows when retention is off.
const OVERDUE = `CASE WHEN ${DAYS}>0 THEN
  (SELECT min(due_at) FROM (${dueRows(0, `unixepoch()-${OVERDUE_AFTER}`, 1)})) END`;
const SWEEP_LIMIT = 25;
// Group by receipt state to stay within D1's compound SELECT limit.
// https://developers.cloudflare.com/d1/platform/limits/
const SWEEP = `SELECT * FROM (${dueRows(1, "?1", SWEEP_LIMIT)})
  UNION ALL SELECT * FROM (${dueRows(0, "?1-?2", SWEEP_LIMIT)})
  ORDER BY due_at LIMIT CASE WHEN ${DAYS}>0 THEN ${SWEEP_LIMIT} ELSE 0 END`;

const ROUTES = new Set(["join", "upload", "push", "pull", "record", "blob", "receipt", "label",
  "devices", "ticket", "revoke", "policy", "keycheck", "stream"]);
const noStore = { "Cache-Control": "no-store" };
const json = (body, status = 200) => Response.json(body, { status, headers: noStore });
const empty = () => new Response(null, { status: 204, headers: noStore });

class Rejected extends Error {
  constructor(status) {
    super();
    this.status = status;
  }
}
function requireThat(condition, status = 400) {
  if (!condition) throw new Rejected(status);
}

function uuid(value) {
  return typeof value === "string" && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(value);
}

// Standard padded Base64 of exactly 32 bytes: tokens, tickets, digests, MACs.
function key32(value) {
  return typeof value === "string" && /^[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=$/.test(value);
}

// Exactly the encoding clients produce, so no row decodes differently there.
function canonical(value) {
  return typeof value === "string" && value.length > 0 && value.length % 4 === 0
    && /^[A-Za-z0-9+/]+={0,2}$/.test(value) && btoa(atob(value)) === value;
}

function label(value) {
  return value === null || (canonical(value) && value.length <= LABEL);
}

function day(value) {
  return Number.isSafeInteger(value) && value >= 0 && value % DAY === 0;
}

async function digest(token) {
  const bytes = new TextEncoder().encode(token);
  const hash = await crypto.subtle.digest("SHA-256", bytes);
  return btoa(String.fromCharCode(...new Uint8Array(hash)));
}

async function authenticate(request, env) {
  const device = request.headers.get("X-Device");
  const auth = request.headers.get("Authorization");
  requireThat(uuid(device) && auth?.startsWith("Bearer ") && key32(auth.slice(7)), 401);
  const known = await env.DB.prepare("SELECT 1 FROM devices WHERE id=? AND digest=? AND revoked=0")
    .bind(device, await digest(auth.slice(7))).first();
  requireThat(known, 401);
  requireThat((await env.RATE.limit({ key: device })).success, 429);
  return device;
}

async function reserve(env, device, { nonce, size }) {
  requireThat(uuid(nonce) && Number.isSafeInteger(size) && size > INLINE && size <= MAX_SIZE);
  const key = crypto.randomUUID();
  let url = null;
  if (env.R2_ACCESS_KEY_ID || env.R2_SECRET_ACCESS_KEY || env.ACCOUNT_ID) {
    requireThat(env.R2_ACCESS_KEY_ID && env.R2_SECRET_ACCESS_KEY && env.ACCOUNT_ID, 503);
    const signer = new AwsV4Signer({
      service: "s3", region: "auto", method: "PUT", signQuery: true, allHeaders: true,
      url: `https://${env.ACCOUNT_ID}.r2.cloudflarestorage.com/${env.R2_BUCKET}/${key}?X-Amz-Expires=300`,
      headers: { "If-None-Match": "*", "Content-Length": String(size) },
      accessKeyId: env.R2_ACCESS_KEY_ID, secretAccessKey: env.R2_SECRET_ACCESS_KEY,
    });
    const signed = await signer.sign();
    url = signed.url.toString();
  }
  await env.DB.prepare("INSERT INTO uploads VALUES(?,?,?,?,unixepoch()+?)")
    .bind(key, device, nonce, size, LEASE + Math.ceil(size / MIN_RATE)).run();
  return json({ key, url });
}

async function push({ DB, BLOBS }, device, body) {
  const { id, nonce, deleted, keep, anchor, grace } = body;
  const { cipher = null, key = null, proof = null, expected = null, metadata = null } = body;
  let size = 0;
  requireThat(uuid(id) && uuid(nonce) && typeof deleted === "boolean" && typeof keep === "boolean");
  // Retention inputs, each rounded to a day. The relay applies the policy.
  requireThat(day(anchor) && day(grace));
  requireThat(expected === null || uuid(expected));
  requireThat(deleted ? key32(proof) : proof === null);
  if (metadata !== null) {
    requireThat(!deleted && expected !== null && cipher === null && key === null);
    requireThat(canonical(metadata) && metadata.length <= 2048);
    // If R2 lost the base, ask the writer for a full repair. The write
    // below still checks expected at commit, even after this object read.
    const base = await DB.prepare(`SELECT h.object_key,u.size FROM history h
      LEFT JOIN uploads u ON u.object_key=h.object_key WHERE h.id=? AND h.nonce=? AND h.deleted_at=0`)
      .bind(id, expected).first();
    if (base?.object_key) {
      const object = await BLOBS.head(base.object_key);
      requireThat(object && (base.size === null || object.size === base.size), 410);
    }
  } else if (deleted) {
    requireThat(cipher === null && key === null && !keep && anchor === 0 && grace === 0);
  } else if (key !== null) {
    requireThat(uuid(key) && cipher === null);
    const object = await BLOBS.head(key);
    requireThat(object && object.size > INLINE && object.size <= MAX_SIZE, 409);
    size = object.size;
  } else {
    requireThat(canonical(cipher) && cipher.length <= Math.ceil(INLINE / 3) * 4);
  }

  // All admission predicates must hold at the write, including the upload
  // lease. A put needs the current version as `expected` and never revives a
  // tombstone or a retired ID. A signed deletion replaces anything, including
  // an earlier deletion, so a deletion whose proof peers rejected can still be
  // followed by one they accept, and an expired item is still purged from
  // every archive.
  const [, , , result] = await DB.batch([
    DB.prepare(`INSERT INTO history(id,nonce,expires,keep,anchor,grace,cipher,object_key,deleted_at,proof,received,metadata)
      SELECT ?1,?2,0,?3,?4,?5,
        CASE WHEN ?13 IS NULL THEN ?6 ELSE (SELECT cipher FROM history WHERE id=?1) END,
        CASE WHEN ?13 IS NULL THEN ?7 ELSE (SELECT object_key FROM history WHERE id=?1) END,
        CASE WHEN ?8 THEN unixepoch() ELSE 0 END,?9,unixepoch(),?13
      WHERE NOT EXISTS (SELECT 1 FROM operations WHERE nonce=?2)
        AND (?8 OR (NOT EXISTS (SELECT 1 FROM deletions WHERE id=?1)
          AND NOT EXISTS (SELECT 1 FROM retired WHERE id=?1)
          AND NOT EXISTS (SELECT 1 FROM history WHERE id=?1 AND deleted_at>0)
          AND ?10 IS (SELECT nonce FROM history WHERE id=?1)))
        AND (?7 IS NULL OR EXISTS (SELECT 1 FROM uploads
          WHERE object_key=?7 AND nonce=?2 AND device=?11 AND size=?12 AND deadline>unixepoch()))
      ON CONFLICT(id) DO UPDATE SET cursor=excluded.cursor, nonce=excluded.nonce, expires=0,
        keep=excluded.keep, anchor=excluded.anchor, grace=excluded.grace,
        cipher=excluded.cipher, object_key=excluded.object_key, metadata=excluded.metadata,
        deleted_at=excluded.deleted_at, proof=excluded.proof, received=excluded.received,
        expired=0, preserved=0`)
      // A deletion has no retention inputs, like the deletions it replaces.
      .bind(id, nonce, deleted ? null : keep ? 1 : 0, deleted ? null : anchor, grace, cipher, key,
        deleted ? 1 : 0, proof, expected, device, size, metadata),
    DB.prepare("INSERT OR IGNORE INTO operations SELECT nonce,id FROM history WHERE nonce=?").bind(nonce),
    // The new deletion is the one snapshots deliver from now on.
    DB.prepare("DELETE FROM deletions WHERE id=?1 AND EXISTS(SELECT 1 FROM history WHERE id=?1 AND nonce=?2)")
      .bind(id, nonce),
    DB.prepare(`SELECT (SELECT id FROM operations WHERE nonce=?1) AS owner,
      EXISTS(SELECT 1 FROM history WHERE id=?2 AND deleted_at>0 AND expired=0)
        OR EXISTS(SELECT 1 FROM deletions WHERE id=?2) AS manual,
      EXISTS(SELECT 1 FROM retired WHERE id=?2) OR EXISTS(SELECT 1 FROM deletions WHERE id=?2)
        OR EXISTS(SELECT 1 FROM history WHERE id=?2 AND deleted_at>0) AS dead,
      coalesce((SELECT nonce FROM history WHERE id=?2), (SELECT nonce FROM deletions WHERE id=?2)) AS current`)
      .bind(nonce, id),
  ]);
  const { owner, dead, manual, current } = result.results[0];
  // Pull the signed delete before discarding a concurrent edit. Only an
  // expiry or pruned ID can trigger recovery of an offline pin.
  requireThat(deleted || !manual, 409);
  requireThat(owner === id || (owner === null && dead), 409);
  // `current` differs from `nonce` when this operation was committed earlier
  // and a later version has replaced it since.
  return json({ accepted: deleted || !dead, current });
}

// Live versions and tombstones in history, plus signed deletions whose
// tombstones were pruned. Snapshots below the tombstone floor include them.
// Limit each side before merging so a restore never sorts the entire tail.
const STREAM = `SELECT * FROM (
    SELECT ${LIVE_ROWS} FROM ${HISTORY} WHERE h.cursor>?1 ORDER BY h.cursor LIMIT ${PAGE})
  UNION ALL SELECT * FROM (
    SELECT ${DELETION_ROWS} FROM deletions WHERE cursor>?1 ORDER BY cursor LIMIT ${PAGE})
  ORDER BY cursor LIMIT ${PAGE}`;

function change({ rank, ...row }) {
  return { ...row, keep: !!row.keep, expired: !!row.expired, blob: !!row.blob, deleted: !!row.deleted };
}

async function pull({ DB }, device, { cursor, top, before = null }) {
  requireThat(Number.isSafeInteger(cursor));
  const from = Math.abs(cursor);
  const gap = top !== undefined;
  requireThat(!gap || (Number.isSafeInteger(top) && top > from && (before === null || position(before))));
  const pages = gap
    ? gapStatements(DB, from, top, before)
    : [DB.prepare(STREAM).bind(from)];
  const [, status, ...parts] = await DB.batch([
    DB.prepare("UPDATE devices SET last_seen=unixepoch() WHERE id=? AND last_seen<=unixepoch()-?")
      .bind(device, LAST_SEEN_STEP),
    // Only the stream reports overdue items.
    // Devices keep a positive report until a caught-up poll clears it.
    DB.prepare(`SELECT (SELECT coalesce(max(cursor),0) FROM retired) AS floor,
      max((SELECT coalesce(max(cursor),0) FROM history), (SELECT coalesce(max(cursor),0) FROM retired)) AS head,
      CASE WHEN ?1 THEN NULL ELSE ${OVERDUE} END AS overdueSince,
      (SELECT v FROM meta WHERE k='epoch') AS epoch, (SELECT v FROM meta WHERE k='keycheck') AS keycheck,
      p.days, p.at, p.nonce, p.mac, unixepoch() AS time
      FROM (SELECT 1) LEFT JOIN policy p ON p.id=1`).bind(gap ? 1 : 0),
    ...pages,
  ]);
  const state = status.results[0];
  // A cursor beyond everything this database ever issued means it was
  // restored or replaced: clients rescan and republish what it lost. A
  // cursor below the tombstone floor only missed pruned tombstones.
  const restore = (cursor !== 0 && from > state.head) || (gap && top > state.head);
  const reset = restore || (cursor > 0 && cursor < state.floor);
  const changes = [];
  if (!reset) {
    for (const row of gap ? gapRows(parts) : parts[0].results) {
      if (row.blob && changes.length) break;
      changes.push(change(row));
      if (row.blob) break;
    }
  }
  const policy = state.nonce === null ? null : { days: state.days, at: state.at, nonce: state.nonce, mac: state.mac };
  // `head` is the gap's top: everything this database issued, retired
  // cursors included, so a snapshot that covers it is never below the floor.
  return json({
    changes, reset, restore, overdueSince: state.overdueSince, policy, keycheck: state.keycheck,
    epoch: state.epoch, serverTime: state.time, head: state.head,
    cursor: reset ? 0 : gap ? cursor : continuation(changes, from, state.floor),
  });
}

// Where the next forward page starts. A gap page leaves the cursor alone
// instead: the device moves it to the top once the gap is filled. A negative
// continuation resumes a snapshot that still has older live rows to read
// below the tombstone floor. Never skip those rows on reset.
function continuation(changes, from, floor) {
  const next = changes.at(-1)?.cursor ?? Math.max(floor, from);
  return next < floor ? -next : next;
}

async function receipt(DB, body) {
  const items = body.items;
  requireThat(Array.isArray(items) && items.length > 0 && items.length <= RECEIPTS
    && items.every(item => uuid(item?.id) && uuid(item?.nonce)));
  await DB.batch(items.map(({ id, nonce }) => DB
    .prepare("UPDATE history SET preserved=1 WHERE id=? AND nonce=? AND deleted_at=0").bind(id, nonce)));
  return empty();
}

// The account retention policy, with a MAC under the account root so devices
// adopt only a policy one of them set, and `at` so they adopt only a newer
// one. The relay applies it in the sweep.
async function policy(DB, { days, at, nonce, mac }) {
  requireThat(Number.isSafeInteger(days) && days >= 0 && days <= MAX_DAYS
    && Number.isSafeInteger(at) && at >= 0 && uuid(nonce) && key32(mac));
  const [, stored] = await DB.batch([
    DB.prepare(`INSERT INTO policy(id,days,at,nonce,mac) VALUES(1,?,?,?,?)
      ON CONFLICT(id) DO UPDATE SET days=excluded.days, at=excluded.at,
        nonce=excluded.nonce, mac=excluded.mac
      WHERE (excluded.at,excluded.nonce) > (policy.at,policy.nonce)`).bind(days, at, nonce, mac),
    DB.prepare("SELECT days,at,nonce,mac FROM policy WHERE id=1"),
  ]);
  const current = stored.results[0];
  return current.at === at && current.nonce === nonce && current.days === days && current.mac === mac
    ? empty() : json(current, 409);
}

// A MAC under the account root that a joining device checks its root against.
// The first device that holds a verified root writes it; it never changes.
async function keycheck(DB, { check }) {
  requireThat(key32(check));
  const [, stored] = await DB.batch([
    DB.prepare("INSERT OR IGNORE INTO meta VALUES('keycheck',?)").bind(check),
    DB.prepare("SELECT v FROM meta WHERE k='keycheck'"),
  ]);
  return json({ check: stored.results[0].v });
}

async function ticket(DB, device, { digest: hash, check }) {
  requireThat(key32(hash) && key32(check));
  // The issuer must still be active when the ticket is written: a revocation
  // that commits after authentication leaves nothing redeemable.
  const [insert, row] = await DB.batch([
    DB.prepare(`INSERT INTO tickets(digest,issuer,check_value,expires)
      SELECT ?1,?2,?3,unixepoch()+?4 WHERE EXISTS(SELECT 1 FROM devices WHERE id=?2 AND revoked=0)
        AND (SELECT count(*) FROM tickets WHERE issuer=?2 AND device IS NULL AND expires>unixepoch()) < ?5`)
      .bind(hash, device, check, TICKET_LIFETIME, OPEN_TICKETS),
    DB.prepare("SELECT expires FROM tickets WHERE digest=? AND issuer=?").bind(hash, device),
  ]);
  requireThat(insert.meta.changes, 409);
  return json({ expires: row.results[0].expires });
}

// The joiner proves possession of the ticket and of the account root (through
// the MAC) and registers only the digest of a credential it generated itself.
// One ticket transition decides expiry and the issuer's standing; the device
// is admitted only through it. Retrying a successful join succeeds again.
async function join(DB, { ticket: secret, check, device, digest: hash, label: name = null }) {
  requireThat(key32(secret) && key32(check) && uuid(device) && key32(hash) && label(name));
  const id = await digest(secret);
  const [, , joined] = await DB.batch([
    DB.prepare(`UPDATE tickets SET device=?1 WHERE digest=?2 AND check_value=?3
      AND device IS NULL AND expires>unixepoch()
      AND EXISTS(SELECT 1 FROM devices WHERE id=tickets.issuer AND revoked=0)
      AND NOT EXISTS(SELECT 1 FROM devices WHERE id=?1)`)
      .bind(device, id, check),
    DB.prepare(`INSERT OR IGNORE INTO devices(id,digest,created,last_seen,label)
      SELECT ?1,?2,unixepoch(),unixepoch(),?3 WHERE EXISTS(SELECT 1 FROM tickets WHERE digest=?4 AND device=?1)`)
      .bind(device, hash, name, id),
    DB.prepare(`SELECT 1 FROM tickets t JOIN devices d ON d.id=t.device
      WHERE t.digest=?1 AND t.check_value=?2 AND d.id=?3 AND d.digest=?4 AND d.revoked=0`)
      .bind(id, check, device, hash),
  ]);
  requireThat(joined.results.length, 403);
  return empty();
}

async function health(env) {
  const state = await env.DB.prepare(`SELECT last_success, unixepoch() AS time,
    ${OVERDUE} AS overdueSince
    FROM maintenance WHERE id=1`).first();
  await env.BLOBS.head("probe");
  const configured = [env.ACCOUNT_ID, env.R2_ACCESS_KEY_ID, env.R2_SECRET_ACCESS_KEY].filter(Boolean).length;
  const ok = !!(state && state.overdueSince === null
    && state.last_success > state.time - 3600 && [0, 3].includes(configured));
  return json({ ok }, ok ? 200 : 503);
}

async function handle(request, env, pathname) {
  // Bound DB and R2 work before parsing credentials. The edge sets this
  // header. A rotating self-asserted device ID must not reset the budget.
  const source = request.headers.get("CF-Connecting-IP") || "unknown";
  requireThat((await env.RATE.limit({ key: "ip:" + source })).success, 429);
  const { DB, BLOBS } = env;
  if (pathname === "/health" && request.method === "GET") return health(env);
  // Protocol v1 clients cannot be served safely. They keep their history and
  // queue until they are updated.
  if (pathname.startsWith("/v1/")) return json({ ok: false, error: "update_required" }, 426);

  const length = Number(request.headers.get("Content-Length"));
  if (request.method === "PUT" && pathname === "/v2/stream") {
    const device = await authenticate(request, env);
    const key = request.headers.get("X-Object");
    requireThat(uuid(key) && length > INLINE && length <= MAX_SIZE && request.body);
    const valid = await DB.prepare(`SELECT 1 FROM uploads
      WHERE object_key=? AND device=? AND size=? AND deadline>unixepoch()`).bind(key, device, length).first();
    requireThat(valid, 409);
    const saved = await BLOBS.put(key, request.body, { onlyIf: { etagDoesNotMatch: "*" } });
    requireThat(saved, 409);
    return empty();
  }
  requireThat(request.method === "POST", 405);
  // The only unauthenticated write. The ticket stands in for a credential.
  const device = pathname === "/v2/join" ? null : await authenticate(request, env);
  requireThat(length > 0 && length <= 48 * 1024, 413);
  let body;
  try {
    body = await request.json();
  } catch (error) {
    if (error instanceof SyntaxError) throw new Rejected(400);
    throw error;
  }
  requireThat(body && typeof body === "object");
  switch (pathname) {
    case "/v2/join": return join(DB, body);
    case "/v2/upload": return reserve(env, device, body);
    case "/v2/push": return push(env, device, body);
    case "/v2/pull": return pull(env, device, body);
    case "/v2/record": {
      requireThat(uuid(body.id) && uuid(body.nonce));
      const row = await DB.prepare(`SELECT ${LIVE_ROWS} FROM ${HISTORY} WHERE h.id=?1 AND h.nonce=?2
        UNION ALL SELECT ${DELETION_ROWS} FROM deletions WHERE id=?1 AND nonce=?2`).bind(body.id, body.nonce).first();
      return json({ change: row && change(row) });
    }
    case "/v2/blob": {
      requireThat(uuid(body.id) && uuid(body.nonce));
      const row = await DB.prepare("SELECT object_key FROM history WHERE id=? AND nonce=?")
        .bind(body.id, body.nonce).first();
      requireThat(row?.object_key, 409);
      const object = await BLOBS.get(row.object_key);
      // A missing object is permanent. Clients set the record aside.
      requireThat(object, 410);
      return new Response(object.body, { headers: { ...noStore, "Content-Type": "application/octet-stream" } });
    }
    case "/v2/receipt": return receipt(DB, body);
    case "/v2/policy": return policy(DB, body);
    case "/v2/keycheck": return keycheck(DB, body);
    case "/v2/label":
      requireThat(label(body.label));
      await DB.prepare("UPDATE devices SET label=? WHERE id=?").bind(body.label, device).run();
      return empty();
    case "/v2/devices": {
      const { results } = await DB.prepare(`SELECT id,label,created,last_seen AS lastSeen
        FROM devices WHERE revoked=0 ORDER BY created,id`).all();
      return json({ devices: results });
    }
    case "/v2/ticket": return ticket(DB, device, body);
    case "/v2/revoke": {
      requireThat(uuid(body.device));
      const [result] = await DB.batch([
        DB.prepare("UPDATE devices SET revoked=1 WHERE id=?").bind(body.device),
        DB.prepare("DELETE FROM tickets WHERE issuer=? AND device IS NULL").bind(body.device),
      ]);
      requireThat(result.meta.changes, 404);
      return empty();
    }
    default: throw new Rejected(404);
  }
}

// Only fixed route names, never the request path.
function route(pathname) {
  const name = pathname.split("/").at(-1);
  return pathname === "/health" ? "health" : pathname === "/v2/" + name && ROUTES.has(name) ? name : "unknown";
}

// Keep provider detail for diagnosis, without URLs or credential-like runs.
function redact(message) {
  return String(message ?? "")
    .replace(/https?:\/\/\S+/g, "<url>")
    .replace(/[A-Za-z0-9+/=_-]{32,}/g, "<redacted>")
    .slice(0, 200);
}

function kind(error) {
  return ["TypeError", "RangeError", "SyntaxError"].includes(error?.name) ? error.name : "Error";
}

export default {
  async fetch(request, env) {
    const { pathname } = new URL(request.url);
    try {
      return await handle(request, env, pathname);
    } catch (error) {
      if (error instanceof Rejected) {
        const response = json({ ok: false }, error.status);
        if (error.status === 429) response.headers.set("Retry-After", String(RETRY_AFTER));
        return response;
      }
      console.error("Sync request failed", request.method, route(pathname), kind(error), redact(error?.message));
      return json({ ok: false }, 503);
    }
  },

  async scheduled(_event, { DB, BLOBS }) {
    const { time } = await DB.prepare("SELECT unixepoch() AS time").first();
    const doomed = await DB.prepare(SWEEP).bind(time, GRACE).all();
    // A pin changes the nonce. An intervening policy change does not,
    // so the write must also check that the row is still due.
    const writes = doomed.results.map(({ id, nonce }) => DB.prepare(`
      INSERT INTO history(id,nonce,deleted_at)
      SELECT id,?1,?2 FROM history WHERE id=?3 AND nonce=?4 AND ${EXPIRABLE}
        AND ${DUE} <= ?2 - CASE WHEN preserved THEN 0 ELSE ?5 END
      ON CONFLICT(id) DO UPDATE SET cursor=excluded.cursor, nonce=excluded.nonce,
        deleted_at=excluded.deleted_at, expired=1, expires=0, keep=NULL, anchor=NULL, grace=0,
        preserved=0, cipher=NULL, metadata=NULL, object_key=NULL`)
      .bind(crypto.randomUUID(), time, id, nonce, GRACE));
    const cutoff = time - TOMBSTONE_LIFETIME;
    writes.push(
      DB.prepare(`INSERT OR REPLACE INTO deletions(id,cursor,nonce,proof) SELECT id,cursor,nonce,proof
        FROM history WHERE deleted_at>0 AND deleted_at<=? AND expired=0`).bind(cutoff),
      DB.prepare(`INSERT OR REPLACE INTO retired(id,cursor) SELECT id,cursor
        FROM history WHERE deleted_at>0 AND deleted_at<=?`).bind(cutoff),
      DB.prepare("DELETE FROM history WHERE deleted_at>0 AND deleted_at<=?").bind(cutoff),
      // Keep redeemed tickets a day so a joiner can retry a lost response.
      DB.prepare("DELETE FROM tickets WHERE expires<=?").bind(time - DAY),
    );
    await DB.batch(writes);
    // A PUT may start until its lease ends and run for a size-scaled time.
    // Collect only after a second full lease, so no upload finishes later.
    // DELETE binds one parameter per object. Leave room below D1's 100.
    const garbage = await DB.prepare(`SELECT object_key FROM uploads
      WHERE deadline<=?1-?2-size/?3
      AND NOT EXISTS(SELECT 1 FROM history WHERE history.object_key=uploads.object_key)
      ORDER BY deadline LIMIT 50`).bind(time, LEASE, MIN_RATE).all();
    if (garbage.results.length) {
      const keys = garbage.results.map(row => row.object_key);
      await BLOBS.delete(keys);
      await DB.prepare(`DELETE FROM uploads WHERE object_key IN (${keys.map(() => "?").join(",")})`)
        .bind(...keys).run();
    }
    await DB.prepare("UPDATE maintenance SET last_success=? WHERE id=1").bind(time).run();
  },
};
