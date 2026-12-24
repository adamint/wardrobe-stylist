import { test, beforeEach } from "node:test";
import assert from "node:assert/strict";
import { api, get, post, upload, setClock, isRetryable, isTransient, retryDelay, RETRY_BUDGET_MS } from "../../src/web/wwwroot/js/api.js";

globalThis.window = new EventTarget();
globalThis.CustomEvent ??= class extends Event { constructor(type, init) { super(type); this.detail = init?.detail; } };

// A fake clock: sleeping moves time on instantly, and the slow-start timer fires when time passes it.
let now = 0;
let timers = [];
const waits = [];
setClock({
  now: () => now,
  sleep: async (ms) => { waits.push(ms); advance(ms); },
  timer: (fn, ms) => { const t = { at: now + ms, fn }; timers.push(t); return t; },
  cancel: (t) => { timers = timers.filter((x) => x !== t); },
});
function advance(ms) {
  now += ms;
  for (const t of timers.filter((x) => x.at <= now)) { timers = timers.filter((x) => x !== t); t.fn(); }
}

const states = [];
window.addEventListener("cloakroom:wake", (e) => states.push(e.detail.state));

// Each fetch takes the next reply; "network" throws like an unreachable server.
let replies;
let calls;
globalThis.fetch = async (path, init) => {
  calls += 1;
  const r = replies.length > 1 ? replies.shift() : replies[0];
  if (r === "network") throw new TypeError("Failed to fetch");
  if (r.slow) advance(r.slow);
  if (init.signal?.aborted) throw new DOMException("The operation was aborted.", "AbortError");
  return new Response(r.body === undefined ? null : typeof r.body === "string" ? r.body : JSON.stringify(r.body), { status: r.status, headers: r.headers });
};

beforeEach(() => {
  replies = [];
  calls = 0;
  waits.length = 0;
  states.length = 0;
  // Long enough after the last answer that the next call might be a cold start.
  now += 60 * 60_000;
});

const ok = { status: 200, body: { fine: true } };
const waking = { status: 503, body: { error: "Cloakroom is waking up. Try again in a moment.", code: "waking-up" }, headers: { "Retry-After": "5" } };

test("reads try again through gateway errors and the api's waking-up until it answers", async () => {
  replies = ["network", { status: 502 }, { status: 504 }, { status: 503, body: "upstream connect error" }, waking, { status: 500, body: { error: "x", code: "waking-up" } }, ok];
  assert.deepEqual(await get("/api/me"), { fine: true });
  assert.equal(calls, 7);
  assert.deepEqual(waits, [1000, 2000, 4000, 8000, 5000, 8000]);
  assert.deepEqual(states, ["waking", "awake"]);
});

test("writes with a requestId the api dedupes try again, as JSON or as a photo upload", async () => {
  replies = [{ status: 502 }, ok];
  await post("/api/trips", { name: "Lisbon", requestId: "r-1" });
  assert.equal(calls, 2);

  replies = [{ status: 502 }, ok];
  calls = 0;
  const form = new FormData();
  form.append("requestId", "r-2");
  await upload("/api/garments", form);
  assert.equal(calls, 2);
});

test("writes without a requestId aren't sent twice, since the first may have landed", async () => {
  for (const method of ["POST", "PATCH", "DELETE"]) {
    replies = [{ status: 502 }, ok];
    calls = 0;
    await assert.rejects(api(method, "/api/outfits", method === "DELETE" ? undefined : { name: "x" }), (e) => e.status === 502);
    assert.equal(calls, 1, method);
  }
  replies = ["network", ok];
  calls = 0;
  await assert.rejects(post("/api/outfits", {}), (e) => e.status === 0);
  assert.equal(calls, 1);
});

test("refusals and real errors aren't retried", async () => {
  for (const reply of [{ status: 400, body: { error: "Bad" } }, { status: 404 }, { status: 409, body: { error: "Changed" } },
    { status: 500 }, { status: 503, body: { error: "Photo processing is paused right now." } }]) {
    replies = [reply, ok];
    calls = 0;
    await assert.rejects(get("/api/garments"), (e) => e.status === reply.status);
    assert.equal(calls, 1, String(reply.status));
  }
});

test("a read waits out a rate limit without showing the waking state", async () => {
  replies = [{ status: 429, headers: { "Retry-After": "10" }, body: { title: "That didn't load", detail: "You are being rate-limited by the website owner's configuration." } }, ok];
  calls = 0;
  states.length = 0;
  await get("/api/garments");
  assert.equal(calls, 2);
  assert.deepEqual(states, []);
  replies = [{ status: 429, body: { detail: "You are being rate-limited by the website owner's configuration." } }];
  calls = 0;
  await assert.rejects(post("/api/outfits", { name: "x" }), (e) => e.status === 429 && /Wait a minute/.test(e.message));
  assert.equal(calls, 1);
});

test("Cloudflare's rate-limit wording never reaches the page, whatever the status", async () => {
  for (const reply of [
    { status: 403, body: { title: "Error 1015", detail: "You are being rate-limited by the website owner's configuration." } },
    { status: 400, body: "error code: 1015" },
  ]) {
    replies = [reply];
    calls = 0;
    await assert.rejects(post("/api/outfits", { name: "x" }), (e) => !/website owner|error code/i.test(e.message) && /Wait a minute|went wrong/.test(e.message));
  }
});

test("a read gives up after about 90 seconds and says so", async () => {
  replies = [{ status: 502 }];
  await assert.rejects(get("/api/me"), (e) => e.status === 502 && /waking up/.test(e.message));
  assert.ok(waits.reduce((a, b) => a + b, 0) <= RETRY_BUDGET_MS);
  assert.ok(Math.max(...waits) <= 8000);
  assert.deepEqual(states, ["waking", "failed"]);
});

test("a read the gateway holds onto is abandoned when the 90 seconds are up", async () => {
  replies = [{ ...ok, slow: 200_000 }];
  await assert.rejects(get("/api/me"), (e) => e.status === 0);
  assert.equal(calls, 1);
  assert.deepEqual(states, ["waking", "failed"]);
  assert.equal(timers.length, 0);
});

test("a slow write without a requestId is left to finish", async () => {
  replies = [{ ...ok, slow: 200_000 }];
  assert.deepEqual(await post("/api/stylist", {}), { fine: true });
});

test("a slow first call shows the waking state after two seconds, and an answer clears it", async () => {
  replies = [{ ...ok, slow: 3000 }];
  await get("/api/me");
  assert.deepEqual(states, ["waking", "awake"]);
});

test("a slow call soon after an answer doesn't, because Cloakroom is already awake", async () => {
  replies = [ok];
  await get("/api/me");
  replies = [{ ...ok, slow: 20_000 }];
  await post("/api/stylist", {});
  await get("/api/me");
  assert.deepEqual(states, []);
});

test("the retry policy in isolation", () => {
  assert.equal(isRetryable("GET"), true);
  assert.equal(isRetryable("POST", { requestId: "" }), false);
  assert.equal(isRetryable("POST", {}), false);
  assert.equal(isTransient(503, { error: "Photo processing is paused right now." }), false);
  assert.equal(isTransient(503, null), true);
  assert.equal(isTransient(500, null), false);
  assert.equal(isTransient(404, null), false);
  assert.deepEqual([1, 2, 3, 4, 5, 9].map((n) => retryDelay(n)), [1000, 2000, 4000, 8000, 8000, 8000]);
  assert.equal(retryDelay(1, "120"), 15_000);
  assert.equal(retryDelay(1, "nonsense"), 1000);
});
