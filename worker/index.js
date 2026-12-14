import { AwsV4Signer } from "aws4fetch";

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

function label(value) {
  return value === null || (typeof value === "string" && value.length <= LABEL
    && value.length % 4 === 0 && /^[A-Za-z0-9+/]+={0,2}$/.test(value));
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
  const { id, nonce, expires, deleted, cipher = null, key = null, proof = null, expected = null } = body;
  let size = 0;
  requireThat(uuid(id) && uuid(nonce) && typeof deleted === "boolean");
  requireThat(Number.isSafeInteger(expires) && expires >= 0);
  requireThat(expected === null || uuid(expected));
  requireThat(deleted ? key32(proof) : proof === null);
  if (deleted) {
    requireThat(cipher === null && key === null && expires === 0);
  } else if (key !== null) {
    requireThat(uuid(key) && cipher === null);
    const object = await BLOBS.head(key);
    requireThat(object && object.size > INLINE && object.size <= MAX_SIZE, 409);
    size = object.size;
  } else {
    requireThat(typeof cipher === "string" && cipher.length > 0 && cipher.length <= Math.ceil(INLINE / 3) * 4);
    requireThat(cipher.length % 4 === 0 && /^[A-Za-z0-9+/]+={0,2}$/.test(cipher));
    requireThat(atob(cipher).length <= INLINE);
  }

  // All admission predicates must hold at the write, including the upload
  // lease. An old operation may never overwrite a later edit or a deletion.
  // A signed deletion may still replace an expiry, so an item that the relay
  // already expired can be purged from every archive.
  const statements = [
    DB.prepare(`INSERT INTO history(id,nonce,expires,cipher,object_key,deleted_at,proof,received)
      SELECT ?1,?2,?3,?4,?5,CASE WHEN ?6 THEN unixepoch() ELSE 0 END,?9,unixepoch()
      WHERE NOT EXISTS (SELECT 1 FROM deletions WHERE id=?1)
        AND (?6 OR NOT EXISTS (SELECT 1 FROM retired WHERE id=?1))
        AND NOT EXISTS (SELECT 1 FROM history WHERE id=?1 AND deleted_at>0 AND (expired=0 OR NOT ?6))
        AND NOT EXISTS (SELECT 1 FROM operations WHERE nonce=?2)
        AND (?6 OR ?10 IS (SELECT nonce FROM history WHERE id=?1))
        AND (?5 IS NULL OR EXISTS (SELECT 1 FROM uploads
          WHERE object_key=?5 AND nonce=?2 AND device=?7 AND size=?8 AND deadline>unixepoch()))
      ON CONFLICT(id) DO UPDATE SET cursor=excluded.cursor, nonce=excluded.nonce,
        expires=excluded.expires, cipher=excluded.cipher, object_key=excluded.object_key,
        deleted_at=excluded.deleted_at, proof=excluded.proof, received=excluded.received,
        expired=0, preserved=0`)
      .bind(id, nonce, expires, cipher, key, deleted ? 1 : 0, device, size, proof, expected),
    DB.prepare(`INSERT OR IGNORE INTO operations SELECT nonce,id FROM history WHERE nonce=?`).bind(nonce),
    DB.prepare(`SELECT (SELECT id FROM operations WHERE nonce=?1) AS owner,
      EXISTS(SELECT 1 FROM history WHERE id=?2 AND deleted_at>0 AND expired=0)
        OR EXISTS(SELECT 1 FROM deletions WHERE id=?2) AS manual,
      EXISTS(SELECT 1 FROM retired WHERE id=?2) OR EXISTS(SELECT 1 FROM deletions WHERE id=?2)
        OR EXISTS(SELECT 1 FROM history WHERE id=?2 AND deleted_at>0) AS dead`).bind(nonce, id),
  ];
  const [, , result] = await DB.batch(statements);
  const { owner, dead, manual } = result.results[0];
  // Pull the signed delete before discarding a concurrent edit. Only an
  // expiry or pruned ID can trigger recovery of an offline pin.
  requireThat(deleted || !manual, 409);
  requireThat(owner === id || (owner === null && dead), 409);
  return json({ accepted: deleted || !dead });
}

// Live versions and tombstones in history, plus signed deletions whose
// tombstones were pruned. Snapshots below the tombstone floor include them.
const CHANGES = `SELECT * FROM (
    SELECT h.cursor, h.id, h.nonce, h.expires, h.expired, h.proof, h.cipher,
      h.object_key IS NOT NULL AS blob, h.deleted_at>0 AS deleted, u.size
    FROM history h LEFT JOIN uploads u ON u.object_key=h.object_key
    UNION ALL
    SELECT cursor, id, nonce, 0, 0, proof, NULL, 0, 1, NULL FROM deletions)`;

function change(row) {
  return { ...row, expired: !!row.expired, blob: !!row.blob, deleted: !!row.deleted };
}

async function pull({ DB }, device, { cursor }) {
  requireThat(Number.isSafeInteger(cursor));
  const from = Math.abs(cursor);
  const [, status, rows] = await DB.batch([
    DB.prepare("UPDATE devices SET last_seen=unixepoch() WHERE id=? AND last_seen<=unixepoch()-?")
      .bind(device, LAST_SEEN_STEP),
    DB.prepare(`SELECT (SELECT coalesce(max(cursor),0) FROM retired) AS floor,
      max((SELECT coalesce(max(cursor),0) FROM history), (SELECT coalesce(max(cursor),0) FROM retired)) AS head,
      (SELECT min(due_at) FROM history WHERE expires>0 AND preserved=0) AS due,
      (SELECT v FROM meta WHERE k='epoch') AS epoch, unixepoch() AS time`),
    DB.prepare(`${CHANGES} WHERE cursor>? ORDER BY cursor LIMIT 16`).bind(from),
  ]);
  const state = status.results[0];
  // A cursor beyond everything this database ever issued means it was
  // restored or replaced. Clients must rescan, exactly as after pruning.
  const reset = cursor !== 0 && (from > state.head || (cursor > 0 && cursor < state.floor));
  const changes = [];
  if (!reset) {
    for (const row of rows.results) {
      if (row.blob && changes.length) break;
      changes.push(change(row));
      if (row.blob) break;
    }
  }
  // A negative continuation resumes a snapshot that still has older live
  // rows to read below the tombstone floor. Never skip those rows on reset.
  const next = changes.at(-1)?.cursor ?? Math.max(state.floor, from);
  const overdueSince = state.due !== null && state.due <= state.time - OVERDUE_AFTER ? state.due : null;
  return json({
    changes, reset, overdue: overdueSince !== null, overdueSince,
    epoch: state.epoch, serverTime: state.time,
    cursor: reset ? 0 : (next < state.floor ? -next : next),
  });
}

async function receipt(DB, body) {
  const items = body.items ?? [{ id: body.id, nonce: body.nonce }];
  requireThat(Array.isArray(items) && items.length > 0 && items.length <= RECEIPTS
    && items.every(item => uuid(item?.id) && uuid(item?.nonce)));
  await DB.batch(items.map(({ id, nonce }) => DB
    .prepare("UPDATE history SET preserved=1 WHERE id=? AND nonce=? AND deleted_at=0").bind(id, nonce)));
  return empty();
}

async function ticket(DB, device, { digest: hash, check }) {
  requireThat(key32(hash) && key32(check));
  const [insert, row] = await DB.batch([
    DB.prepare(`INSERT INTO tickets(digest,issuer,check_value,expires)
      SELECT ?1,?2,?3,unixepoch()+?4 WHERE (SELECT count(*) FROM tickets
        WHERE issuer=?2 AND device IS NULL AND expires>unixepoch()) < ?5`)
      .bind(hash, device, check, TICKET_LIFETIME, OPEN_TICKETS),
    DB.prepare("SELECT expires FROM tickets WHERE digest=? AND issuer=?").bind(hash, device),
  ]);
  requireThat(insert.meta.changes, 409);
  return json({ expires: row.results[0].expires });
}

// The joiner proves possession of the ticket and of the account root (through
// the MAC) and registers only the digest of a credential it generated itself.
// Retrying a successful join with the same credential succeeds again.
async function join(DB, { ticket: secret, check, device, digest: hash, label: name = null }) {
  requireThat(key32(secret) && key32(check) && uuid(device) && key32(hash) && label(name));
  const id = await digest(secret);
  const [, , joined] = await DB.batch([
    DB.prepare(`INSERT OR IGNORE INTO devices(id,digest,created,last_seen,label)
      SELECT ?1,?2,unixepoch(),unixepoch(),?3 WHERE EXISTS(SELECT 1 FROM tickets
        WHERE digest=?4 AND check_value=?5 AND expires>unixepoch() AND device IS NULL)`)
      .bind(device, hash, name, id, check),
    DB.prepare(`UPDATE tickets SET device=?1 WHERE digest=?2 AND check_value=?3
      AND expires>unixepoch() AND device IS NULL
      AND EXISTS(SELECT 1 FROM devices WHERE id=?1 AND digest=?4 AND revoked=0)`)
      .bind(device, id, check, hash),
    DB.prepare(`SELECT 1 FROM tickets t JOIN devices d ON d.id=t.device
      WHERE t.digest=?1 AND t.check_value=?2 AND d.id=?3 AND d.digest=?4 AND d.revoked=0`)
      .bind(id, check, device, hash),
  ]);
  requireThat(joined.results.length, 403);
  return empty();
}

async function health(env) {
  const state = await env.DB.prepare(`SELECT last_success, unixepoch() AS time,
    (SELECT min(due_at) FROM history WHERE expires>0 AND preserved=0) AS due
    FROM maintenance WHERE id=1`).first();
  await env.BLOBS.head("probe");
  const configured = [env.ACCOUNT_ID, env.R2_ACCESS_KEY_ID, env.R2_SECRET_ACCESS_KEY].filter(Boolean).length;
  const ok = !!(state && (state.due === null || state.due > state.time - OVERDUE_AFTER)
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

  const length = Number(request.headers.get("Content-Length"));
  if (request.method === "PUT" && pathname === "/v1/stream") {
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
  const device = pathname === "/v1/join" ? null : await authenticate(request, env);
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
    case "/v1/join": return join(DB, body);
    case "/v1/upload": return reserve(env, device, body);
    case "/v1/push": return push(env, device, body);
    case "/v1/pull": return pull(env, device, body);
    case "/v1/record": {
      requireThat(uuid(body.id) && uuid(body.nonce));
      const row = await DB.prepare(`${CHANGES} WHERE id=? AND nonce=?`).bind(body.id, body.nonce).first();
      return json({ change: row && change(row) });
    }
    case "/v1/blob": {
      requireThat(uuid(body.id) && uuid(body.nonce));
      const row = await DB.prepare("SELECT object_key FROM history WHERE id=? AND nonce=?")
        .bind(body.id, body.nonce).first();
      requireThat(row?.object_key, 409);
      const object = await BLOBS.get(row.object_key);
      // A missing object is permanent. Clients set the record aside.
      requireThat(object, 410);
      return new Response(object.body, { headers: { ...noStore, "Content-Type": "application/octet-stream" } });
    }
    case "/v1/receipt": return receipt(DB, body);
    case "/v1/label":
      requireThat(label(body.label));
      await DB.prepare("UPDATE devices SET label=? WHERE id=?").bind(body.label, device).run();
      return empty();
    case "/v1/devices": {
      const { results } = await DB.prepare(`SELECT id,label,created,last_seen AS lastSeen
        FROM devices WHERE revoked=0 ORDER BY created,id`).all();
      return json({ devices: results });
    }
    case "/v1/ticket": return ticket(DB, device, body);
    case "/v1/revoke": {
      requireThat(uuid(body.device));
      const [result] = await DB.batch([
        DB.prepare("UPDATE devices SET revoked=1 WHERE id=?").bind(body.device),
        DB.prepare("DELETE FROM tickets WHERE issuer=? AND device IS NULL").bind(body.device),
      ]);
      requireThat(result.meta.changes, 404);
      return empty();
    }
    // Replaced by tickets: it registered a permanent credential for a device
    // that did not exist yet.
    case "/v1/pair": throw new Rejected(410);
    default: throw new Rejected(404);
  }
}

// Keep provider detail for diagnosis, without URLs or credential-like runs.
function redact(message) {
  return String(message ?? "")
    .replace(/https?:\/\/\S+/g, "<url>")
    .replace(/[A-Za-z0-9+/=_-]{32,}/g, "<redacted>")
    .slice(0, 200);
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
      console.error("Sync request failed", request.method, pathname, error?.name, redact(error?.message));
      return json({ ok: false }, 503);
    }
  },

  async scheduled(_event, { DB, BLOBS }) {
    const { time } = await DB.prepare("SELECT unixepoch() AS time").first();
    const doomed = await DB.prepare(`
      SELECT id,nonce,due_at FROM history WHERE expires>0 AND preserved=1 AND due_at<=?1
      UNION ALL
      SELECT id,nonce,due_at FROM history WHERE expires>0 AND preserved=0 AND due_at<=?1-?2
      ORDER BY due_at LIMIT 25`).bind(time, GRACE).all();
    // An intervening metadata change (including a pin) invalidates the nonce.
    const writes = doomed.results.map(({ id, nonce }) => DB.prepare(`
      INSERT INTO history(id,nonce,deleted_at)
      SELECT id,?,? FROM history WHERE id=? AND nonce=?
      ON CONFLICT(id) DO UPDATE SET cursor=excluded.cursor, nonce=excluded.nonce,
        deleted_at=excluded.deleted_at, expired=1, expires=0, preserved=0, cipher=NULL, object_key=NULL`)
      .bind(crypto.randomUUID(), time, id, nonce));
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
    const garbage = await DB.prepare(`SELECT object_key FROM uploads
      WHERE deadline<=?1-?2-size/?3
      AND NOT EXISTS(SELECT 1 FROM history WHERE history.object_key=uploads.object_key)
      ORDER BY deadline LIMIT 100`).bind(time, LEASE, MIN_RATE).all();
    if (garbage.results.length) {
      const keys = garbage.results.map(row => row.object_key);
      await BLOBS.delete(keys);
      await DB.prepare(`DELETE FROM uploads WHERE object_key IN (${keys.map(() => "?").join(",")})`)
        .bind(...keys).run();
    }
    await DB.prepare("UPDATE maintenance SET last_success=? WHERE id=1").bind(time).run();
  },
};
