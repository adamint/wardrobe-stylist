import { test, beforeEach } from "node:test";
import assert from "node:assert/strict";
import { api, get, post, setAccount } from "../../src/web/wwwroot/js/api.js";

const A = "11111111-1111-1111-1111-111111111111";
let sent;
let reply;
const events = [];
globalThis.window = new EventTarget();
globalThis.CustomEvent ??= class extends Event { constructor(type, init) { super(type); this.detail = init?.detail; } };
window.addEventListener("cloakroom:accountchanged", (e) => events.push(e.detail));
globalThis.fetch = async (path, init) => {
  sent = { path, headers: init.headers };
  return new Response(reply.body === undefined ? null : JSON.stringify(reply.body), { status: reply.status });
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
    reply = { status: 204 };
    await post(path);
    assert.equal(sent.headers["X-Cloakroom-Account"], A, path);
  }
});

test("signing in and signing up come before a session, so they don't name one", async () => {
  for (const path of ["/api/auth/signin", "/api/auth/signup"]) {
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
