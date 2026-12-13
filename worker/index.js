import { AwsV4Signer } from "aws4fetch";

const INLINE = 32 * 1024;
const MAX_SIZE = 48 * 1024 * 1024;
const DAY = 86_400;
const noStore = { "Cache-Control": "no-store" };
const json = (body, status = 200) => Response.json(body, { status, headers: noStore });
const empty = () => new Response(null, { status: 204, headers: noStore });
const now = () => Math.floor(Date.now() / 1000);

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

function base64Digest(value) {
  return typeof value === "string" && /^[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=$/.test(value);
}

async function digest(token) {
  requireThat(base64Digest(token), 401);
  const bytes = new TextEncoder().encode(token);
  const hash = await crypto.subtle.digest("SHA-256", bytes);
  return btoa(String.fromCharCode(...new Uint8Array(hash)));
}

async function authenticate(request, env) {
  const device = request.headers.get("X-Device");
  const auth = request.headers.get("Authorization");
  requireThat(uuid(device) && auth?.startsWith("Bearer "), 401);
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
  await env.DB.prepare("INSERT INTO uploads VALUES(?,?,?,?,?)")
    .bind(key, device, nonce, size, now() + 600).run();
  return json({ key, url });
}

async function push({ DB, BLOBS }, device, body) {
  const { id, nonce, expires, deleted, cipher = null, key = null, proof = null, expected = null } = body;
  let size = 0;
  requireThat(uuid(id) && uuid(nonce) && typeof deleted === "boolean");
  requireThat(Number.isSafeInteger(expires) && expires >= 0);
  requireThat(expected === null || uuid(expected));
  requireThat(deleted ? base64Digest(proof) : proof === null);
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
  const statements = [
    DB.prepare(`INSERT INTO history(id,nonce,expires,cipher,object_key,deleted_at,proof)
      SELECT ?1,?2,?3,?4,?5,?6,?9
      WHERE NOT EXISTS (SELECT 1 FROM retired WHERE id=?1)
        AND NOT EXISTS (SELECT 1 FROM history WHERE id=?1 AND deleted_at>0)
        AND NOT EXISTS (SELECT 1 FROM operations WHERE nonce=?2)
        AND (?6>0 OR ?10 IS (SELECT nonce FROM history WHERE id=?1))
        AND (?5 IS NULL OR EXISTS (SELECT 1 FROM uploads
          WHERE object_key=?5 AND nonce=?2 AND device=?7 AND size=?8 AND deadline>unixepoch()))
      ON CONFLICT(id) DO UPDATE SET cursor=excluded.cursor, nonce=excluded.nonce,
        expires=excluded.expires, cipher=excluded.cipher, object_key=excluded.object_key,
        deleted_at=excluded.deleted_at, proof=excluded.proof, preserved=0`)
      .bind(id, nonce, expires, cipher, key, deleted ? now() : 0, device, size, proof, expected),
    DB.prepare(`INSERT OR IGNORE INTO operations SELECT nonce,id FROM history WHERE nonce=?`).bind(nonce),
    DB.prepare(`SELECT (SELECT id FROM operations WHERE nonce=?1) AS owner,
      EXISTS(SELECT 1 FROM history WHERE id=?2 AND deleted_at>0 AND expired=0) AS manual,
      EXISTS(SELECT 1 FROM retired WHERE id=?2) OR
      EXISTS(SELECT 1 FROM history WHERE id=?2 AND deleted_at>0) AS dead`).bind(nonce,id),
  ];
  const [, , result] = await DB.batch(statements);
  const { owner, dead, manual } = result.results[0];
  // Pull the signed delete before discarding a concurrent edit. Only an
  // expiry or pruned ID can trigger recovery of an offline pin.
  requireThat(deleted || !manual, 409);
  requireThat(owner === id || (owner === null && dead), 409);
  return json({ accepted: deleted || !dead });
}

const overdue = "EXISTS(SELECT 1 FROM history WHERE expires>0 AND expires<=unixepoch() AND preserved=0)";

async function pull(DB, cursor) {
  requireThat(Number.isSafeInteger(cursor));
  const [status, rows] = await DB.batch([
    DB.prepare(`SELECT coalesce(max(cursor),0) AS floor, ${overdue} AS overdue FROM retired`),
    DB.prepare(`SELECT cursor,id,nonce,expires,expired,proof,cipher,object_key IS NOT NULL AS blob, deleted_at>0 AS deleted
      FROM history WHERE cursor>? ORDER BY cursor LIMIT 16`).bind(Math.abs(cursor)),
  ]);
  const state = status.results[0];
  const reset = cursor > 0 && cursor < state.floor;
  const changes = [];
  if (!reset) {
    for (const row of rows.results) {
      if (row.blob && changes.length) break;
      changes.push({ ...row, expired: !!row.expired, blob: !!row.blob, deleted: !!row.deleted });
      if (row.blob) break;
    }
  }
  // A negative continuation resumes a snapshot that still has older live
  // rows to read below the tombstone floor. Never skip those rows on reset.
  const next = changes.at(-1)?.cursor ?? Math.max(state.floor, Math.abs(cursor));
  return json({
    changes, reset, overdue: !!state.overdue,
    cursor: reset ? 0 : (next < state.floor ? -next : next),
  });
}

async function handle(request, env) {
  // Bound DB and R2 work before parsing credentials. The edge sets this
  // header. A rotating self-asserted device ID must not reset the budget.
  const source = request.headers.get("CF-Connecting-IP") || "unknown";
  requireThat((await env.RATE.limit({ key: "ip:" + source })).success, 429);
  const { pathname } = new URL(request.url);
  const { DB, BLOBS } = env;
  if (pathname === "/health" && request.method === "GET") {
    const state = await DB.prepare(`SELECT last_success, ${overdue} AS overdue FROM maintenance WHERE id=1`).first();
    await BLOBS.head("probe");
    const configured = [env.ACCOUNT_ID, env.R2_ACCESS_KEY_ID, env.R2_SECRET_ACCESS_KEY].filter(Boolean).length;
    const ok = !!(state && !state.overdue && state.last_success > now() - 3600 && [0,3].includes(configured));
    return json({ ok }, ok ? 200 : 503);
  }

  const device = await authenticate(request, env);
  const length = Number(request.headers.get("Content-Length"));
  if (request.method === "PUT" && pathname === "/v1/stream") {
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
    case "/v1/upload": return reserve(env, device, body);
    case "/v1/push": return push(env, device, body);
    case "/v1/pull": return pull(DB, body.cursor);
    case "/v1/blob": {
      requireThat(uuid(body.id) && uuid(body.nonce));
      const row = await DB.prepare("SELECT object_key FROM history WHERE id=? AND nonce=?")
        .bind(body.id, body.nonce).first();
      requireThat(row?.object_key, 409);
      const object = await BLOBS.get(row.object_key);
      requireThat(object, 503);
      return new Response(object.body, { headers: { ...noStore, "Content-Type": "application/octet-stream" } });
    }
    case "/v1/receipt":
      requireThat(uuid(body.id) && uuid(body.nonce));
      await DB.prepare("UPDATE history SET preserved=1 WHERE id=? AND nonce=? AND deleted_at=0")
        .bind(body.id, body.nonce).run();
      return empty();
    case "/v1/pair": {
      requireThat(uuid(body.device));
      const hash = await digest(body.token);
      const [, check] = await DB.batch([
        DB.prepare("INSERT OR IGNORE INTO devices(id,digest) VALUES(?,?)").bind(body.device, hash),
        DB.prepare("SELECT 1 FROM devices WHERE id=? AND digest=? AND revoked=0").bind(body.device, hash),
      ]);
      requireThat(check.results.length, 409);
      return empty();
    }
    case "/v1/revoke": {
      requireThat(uuid(body.device) && device !== body.device);
      const result = await DB.prepare("UPDATE devices SET revoked=1 WHERE id=?").bind(body.device).run();
      requireThat(result.meta.changes, 404);
      return empty();
    }
    default: throw new Rejected(404);
  }
}

export default {
  async fetch(request, env) {
    try {
      return await handle(request, env);
    } catch (error) {
      if (error instanceof Rejected) return json({ ok: false }, error.status);
      // Do not leak signed URLs, credentials or bindings in error reports.
      console.error("Sync request failed", error.name);
      return json({ ok: false }, 503);
    }
  },

  async scheduled(_event, { DB, BLOBS }) {
    const time = now();
    const doomed = await DB.prepare(`SELECT id,nonce FROM history WHERE expires>0 AND expires<=?
      AND (preserved=1 OR expires<=?) ORDER BY expires LIMIT 25`)
      .bind(time, time - 14 * DAY).all();
    // An intervening metadata change (including a pin) invalidates the nonce.
    const writes = doomed.results.map(({ id, nonce }) => DB.prepare(`
      INSERT INTO history(id,nonce,deleted_at)
      SELECT id,?,? FROM history WHERE id=? AND nonce=?
      ON CONFLICT(id) DO UPDATE SET cursor=excluded.cursor, nonce=excluded.nonce,
        deleted_at=excluded.deleted_at, expired=1, expires=0, preserved=0, cipher=NULL, object_key=NULL`)
      .bind(crypto.randomUUID(), time, id, nonce));
    const cutoff = time - 60 * DAY;
    writes.push(
      DB.prepare("INSERT INTO retired SELECT id,cursor FROM history WHERE deleted_at>0 AND deleted_at<=?").bind(cutoff),
      DB.prepare("DELETE FROM history WHERE deleted_at>0 AND deleted_at<=?").bind(cutoff),
    );
    await DB.batch(writes);
    const garbage = await DB.prepare(`SELECT object_key FROM uploads WHERE deadline<=?
      AND NOT EXISTS(SELECT 1 FROM history WHERE history.object_key=uploads.object_key)
      ORDER BY deadline LIMIT 100`).bind(time).all();
    if (garbage.results.length) {
      const keys = garbage.results.map(row => row.object_key);
      await BLOBS.delete(keys);
      await DB.prepare(`DELETE FROM uploads WHERE object_key IN (${keys.map(() => "?").join(",")})`)
        .bind(...keys).run();
    }
    await DB.prepare("UPDATE maintenance SET last_success=? WHERE id=1").bind(time).run();
  },
};
