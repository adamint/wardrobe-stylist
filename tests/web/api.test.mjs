import { test, beforeEach } from "node:test";
import assert from "node:assert/strict";
import { api, get, post, setAccount, filenameOf } from "../../src/web/wwwroot/js/api.js";

const A = "11111111-1111-1111-1111-111111111111";
let sent;
let reply;
const events = [];
globalThis.window = new EventTarget();
globalThis.CustomEvent ??= class extends Event { constructor(type, init) { super(type); this.detail = init?.detail; } };
window.addEventListener("cloakroom:accountchanged", (e) => events.push(e.detail));
globalThis.fetch = async (path, init) => {
  sent = { path, headers: init.headers };
  return new Response(reply.body === undefined ? null : JSON.stringify(reply.body), { status: reply.status, headers: reply.headers });
};

beforeEach(() => {
  setAccount(A);
  reply = { status: 200, body: {} };
  events.length = 0;
});

test("reads name the tab's account, so another tab's sign-in can't show its wardrobe here", async () => {
  await get("/api/garments");
  assert.equal(sent.headers["X-Cloakroom-Account"], A);
});

test("signing out, here or everywhere, names the account so a stale tab can't end someone else's sessions", async () => {
  for (const path of ["/api/auth/signout", "/api/auth/signout-everywhere"]) {
    setAccount(A);
    reply = { status: 204 };
    await post(path);
    assert.equal(sent.headers["X-Cloakroom-Account"], A, path);
  }
});

test("signing in, signing up and password resets come before a session, so they don't name one", async () => {
  for (const path of ["/api/auth/signin", "/api/auth/signup", "/api/auth/forgot", "/api/auth/reset"]) {
    await post(path, {});
    assert.equal(sent.headers["X-Cloakroom-Account"], undefined, path);
  }
});

test("an account mismatch on a read is flagged and announced with the server's message", async () => {
  reply = { status: 409, body: { error: "You're signed in as someone else in another tab. Reload to continue.", code: "account-mismatch" } };
  await assert.rejects(api("GET", "/api/me"), (e) => e.accountMismatch === true);
  assert.deepEqual(events, [{ message: reply.body.error }]);
});

test("other conflicts aren't mistaken for an account change", async () => {
  reply = { status: 409, body: { error: "Changed elsewhere." } };
  await assert.rejects(post("/api/garments/x", {}), (e) => !e.accountMismatch);
  assert.equal(events.length, 0);
});

const B = "22222222-2222-2222-2222-222222222222";

test("signing in, joining or resetting as someone else adopts the new account, so the next read isn't refused", async () => {
  for (const path of ["/api/auth/signin", "/api/auth/signup", "/api/auth/reset"]) {
    setAccount(A);
    reply = { status: 200, body: { id: B, displayName: "Bea" } };
    await post(path, {});
    reply = { status: 200, body: {} };
    await get("/api/me");
    assert.equal(sent.headers["X-Cloakroom-Account"], B, path);
  }
});

test("a failed sign-in keeps the account the tab already had", async () => {
  reply = { status: 401, body: { error: "Email or password is incorrect." } };
  await assert.rejects(post("/api/auth/signin", {}));
  reply = { status: 200, body: {} };
  await get("/api/me");
  assert.equal(sent.headers["X-Cloakroom-Account"], A);
});

test("signing out, here or everywhere, forgets the account", async () => {
  for (const path of ["/api/auth/signout", "/api/auth/signout-everywhere"]) {
    setAccount(A);
    reply = { status: 204 };
    await post(path);
    reply = { status: 200, body: {} };
    await get("/api/me");
    assert.equal(sent.headers["X-Cloakroom-Account"], undefined, path);
  }
});

test("downloads name the account like any other read and come back as a file", async () => {
  reply = { status: 200, body: "zip", headers: { "Content-Disposition": 'attachment; filename="cloakroom-2026-12-23.zip"' } };
  const res = await api("GET", "/api/export", undefined, { blob: true });
  assert.equal(sent.headers["X-Cloakroom-Account"], A);
  assert.equal(res.filename, "cloakroom-2026-12-23.zip");
  assert.ok(res.blob instanceof Blob);
});

test("a download refused after an account switch elsewhere is reported, not saved", async () => {
  reply = { status: 409, body: { error: "You're signed in as someone else in another tab. Reload to continue.", code: "account-mismatch" } };
  await assert.rejects(api("GET", "/api/export", undefined, { blob: true }), (e) => e.accountMismatch === true);
});

test("filenames come from either form of Content-Disposition", () => {
  assert.equal(filenameOf("attachment; filename*=UTF-8''caf%C3%A9.zip"), "café.zip");
  assert.equal(filenameOf(null), null);
});

test("the same read asked for twice at once goes out once, and each caller gets its own copy", async () => {
  let calls = 0;
  const real = globalThis.fetch;
  globalThis.fetch = async (path, init) => { calls++; return real(path, init); };
  try {
    reply = { status: 200, body: { items: [1] } };
    const [a, b] = await Promise.all([get("/api/shared"), get("/api/shared")]);
    assert.equal(calls, 1);
    assert.deepEqual(a, b);
    a.items.push(2);
    assert.deepEqual(b.items, [1]);
    await get("/api/shared");
    assert.equal(calls, 2);
  } finally {
    globalThis.fetch = real;
  }
});
