// Self-check with a fake CurseForge: node proxy/test.mjs
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
const source = readFileSync(new URL("worker.js", import.meta.url));
const { default: worker } = await import("data:text/javascript;base64," + source.toString("base64"));

let sent, allowed = true;
globalThis.fetch = async (url, options) => { sent = { url, ...options }; return Response.json({ data: [] }); };
const env = { CURSEFORGE_API_KEY: "secret", LIMITER: { limit: async () => ({ success: allowed }) } };
const call = (path, options) => { sent = null; return worker.fetch(new Request("https://proxy.test" + path, options), env); };

for (const path of ["/v1/categories", "/v1/mods/search", "/v1/mods/1", "/v1/mods/1/description?stripped=true", "/v1/mods/1/files", "/v1/mods/1/files/2"]) {
  const response = await call(path, { headers: { "x-api-key": "from the mod" } });
  assert.equal(response.status, 200, path);
  assert.equal(sent.headers["x-api-key"], "secret");
  assert.ok(![...response.headers.values()].includes("secret"));
}
await call("/v1/mods/search?gameId=432&searchFilter=a%26b");
assert.equal(sent.url, "https://api.curseforge.com/v1/mods/search?gameId=99704&searchFilter=a%26b");
await call("/v1/mods", { method: "POST", body: '{"modIds":[1]}' });
assert.equal(sent.body, '{"modIds":[1]}');

for (const [path, method] of [["/", "GET"], ["/v1/games", "GET"], ["/v1/mods/1/../../games", "GET"], ["/v1/mods/1", "DELETE"], ["/v1/mods/1", "POST"]]) {
  assert.equal((await call(path, { method })).status, 404, path);
  assert.equal(sent, null);
}
assert.equal((await call("/v1/mods", { method: "OPTIONS" })).status, 200);
allowed = false;
assert.equal((await call("/v1/mods/1")).status, 429);
assert.equal(sent, null);
console.log("Proxy self-check passed");
