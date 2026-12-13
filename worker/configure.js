import { execFileSync } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";
import { relative, resolve, dirname } from "node:path";

// Keep account-specific bindings outside tracked Worker sources.
const destination = resolve(process.argv[2] || ".env.production.json");
const config = JSON.parse(readFileSync("wrangler.json", "utf8"));
const [{ database_name }] = config.d1_databases;
const list = JSON.parse(execFileSync("wrangler", ["d1", "list", "--json"], { encoding: "utf8" }));
const db = list.find(entry => entry.name === database_name);
if (!db?.uuid) throw new Error("Missing D1 database. Create it on the target account first.");
config.d1_databases[0].database_id = db.uuid;
const fromConfig = name => relative(dirname(destination), resolve(name));
config.main = fromConfig(config.main);
config.d1_databases[0].migrations_dir = fromConfig("migrations");
writeFileSync(destination, JSON.stringify(config, null, 2) + "\n", { mode: 0o600, flag: "wx" });
