import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { createInterface } from "node:readline/promises";

const device = process.argv[2];
if (!/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(device)) {
  throw new Error("Pass the device UUID from First Device.");
}
const input = createInterface({ input: process.stdin, output: process.stderr });
const digest = (await input.question("Enrollment fingerprint from First Device: ")).trim();
input.close();
if (!/^[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=$/.test(digest)) {
  throw new Error("Expected the Base64 enrollment fingerprint.");
}

// Only public identifiers. The first token and encryption root never leave
// secure local storage during operator enrollment. Pair further devices in-app.
const sql = `INSERT INTO devices(id,digest,created)
  SELECT '${device}','${digest}',unixepoch() WHERE NOT EXISTS(SELECT 1 FROM devices);
  SELECT EXISTS(SELECT 1 FROM devices
    WHERE id='${device}' AND digest='${digest}' AND revoked=0) AS enrolled;`;
const config = JSON.parse(readFileSync("wrangler.json", "utf8"));
const result = JSON.parse(execFileSync("wrangler", [
  "d1", "execute", config.d1_databases[0].database_name, "--remote", "--json", "--command", sql,
], { encoding: "utf8" }));
if (!result.at(-1)?.results?.[0]?.enrolled) {
  throw new Error("Account already enrolled. Pair from an active device.");
}
console.log("First device enrolled.");
