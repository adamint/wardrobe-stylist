import { test, beforeEach } from "node:test";
import assert from "node:assert/strict";
import { cacheable, claim, recall, remember, savedOwner, setCacheClock, useMemoryStore } from "../../src/web/wwwroot/js/cache.js";

globalThis.window ??= new EventTarget();
globalThis.CustomEvent ??= class extends Event { constructor(type, init) { super(type); this.detail = init?.detail; } };
const { api, get, post, setAccount, showSaved } = await import("../../src/web/wwwroot/js/api.js");

let now = 1_000_000;
setCacheClock(() => now);
let replies;
let calls;
globalThis.fetch = async () => {
  calls += 1;
  const r = replies.shift();
  if (r === "network") throw new TypeError("Failed to fetch");
  return new Response(JSON.stringify(r.body), { status: r.status });
};

beforeEach(() => {
  useMemoryStore();
  showSaved(false);
  setAccount(null);
  replies = [];
  calls = 0;
});

test("only the main screens' reads are kept, never shares or other people's things", () => {
  for (const p of ["/api/me", "/api/today?occasion=work", "/api/garments/abc", "/api/packing-lists/x", "/api/profile"]) assert.ok(cacheable(p), p);
  for (const p of ["/api/shared", "/api/shared/outfits/x", "/api/admin/accounts", "/api/tokens", "/api/media/x", "/api/mean"]) assert.ok(!cacheable(p), p);
});

test("a saved answer comes back only for the account that saved it", async () => {
  await claim("adam");
  await remember("adam", "/api/today", { day: 1 });
  assert.deepEqual(await recall("adam", "/api/today"), { day: 1 });
  assert.equal(await recall("mum", "/api/today"), undefined);
  // Someone who isn't the device's current account can't write into it either.
  await remember("mum", "/api/today", { day: 2 });
  assert.deepEqual(await recall("adam", "/api/today"), { day: 1 });
});

test("signing in as someone else, or signing out, wipes what was saved", async () => {
  await claim("adam");
  await remember("adam", "/api/today", { day: 1 });
  await claim("adam");
  assert.deepEqual(await recall("adam", "/api/today"), { day: 1 });
  await claim("mum");
  assert.equal(savedOwner(), "mum");
  assert.equal(await recall("adam", "/api/today"), undefined);
  await remember("mum", "/api/today", { day: 2 });
  await claim(null);
  assert.equal(savedOwner(), null);
  await claim("mum");
  assert.equal(await recall("mum", "/api/today"), undefined);
});

test("answers older than a sign-in cookie lasts are ignored", async () => {
  await claim("adam");
  await remember("adam", "/api/today", { day: 1 });
  now += 61 * 24 * 60 * 60_000;
  assert.equal(await recall("adam", "/api/today"), undefined);
});

test("while showing the saved copy, kept reads come from it and others still go to the api", async () => {
  setAccount("adam");
  replies = [{ status: 200, body: { day: "fresh" } }];
  await get("/api/today");
  showSaved(true);
  replies = [{ status: 200, body: { day: "newer" } }];
  assert.deepEqual(await get("/api/today"), { day: "fresh" });
  assert.equal(calls, 1);
  assert.deepEqual(await get("/api/today", { fresh: true }), { day: "newer" });
  assert.equal(calls, 2);
  replies = [{ status: 200, body: [] }];
  assert.deepEqual(await get("/api/shared"), []);
  assert.equal(calls, 3);
});

test("a change the api accepts goes back to reading from it", async () => {
  setAccount("adam");
  replies = [{ status: 200, body: { day: "old" } }];
  await get("/api/today");
  showSaved(true);
  replies = [{ status: 200, body: { id: "t" } }, { status: 200, body: { day: "new" } }];
  await post("/api/trips", { name: "Lisbon" });
  assert.deepEqual(await get("/api/today"), { day: "new" });
});

test("being signed out wipes what was saved", async () => {
  setAccount("adam");
  replies = [{ status: 200, body: { day: 1 } }];
  await get("/api/today");
  replies = [{ status: 401, body: { error: "Sign in" } }];
  await assert.rejects(api("GET", "/api/garments"), (e) => e.status === 401);
  await new Promise((r) => setTimeout(r, 0));
  assert.equal(await recall("adam", "/api/today"), undefined);
  assert.equal(savedOwner(), null);
});
