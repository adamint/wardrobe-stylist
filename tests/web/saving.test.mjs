import { test } from "node:test";
import assert from "node:assert/strict";
import { saveLatest, serialised } from "../../src/web/wwwroot/js/saving.js";

test("a response replaces local state when nothing changed meanwhile", async () => {
  const state = { name: "Look", version: 1 };
  const ok = await saveLatest({
    snapshot: () => JSON.stringify(state.name),
    send: async () => ({ name: "Look", version: 2 }),
    apply: (res) => Object.assign(state, res),
  });
  assert.equal(ok, true);
  assert.deepEqual(state, { name: "Look", version: 2 });
});

test("edits made while a save is in flight are kept and saved again", async () => {
  const state = { name: "Look", version: 1 };
  const sent = [];
  let first = true;
  const ok = await saveLatest({
    snapshot: () => state.name,
    send: async () => {
      sent.push({ name: state.name, version: state.version });
      if (first) { first = false; state.name = "Look, edited"; }
      return { name: sent.at(-1).name, version: state.version + 1 };
    },
    apply: (res) => Object.assign(state, res),
    adopt: (res) => { state.version = res.version; },
  });
  assert.equal(ok, true);
  assert.deepEqual(sent, [{ name: "Look", version: 1 }, { name: "Look, edited", version: 2 }]);
  assert.deepEqual(state, { name: "Look, edited", version: 3 });
});

test("it gives up after a few rounds and reports the state is still unsaved", async () => {
  let n = 0;
  let applied = false;
  const ok = await saveLatest({ snapshot: () => n, send: async () => { n++; return {}; }, apply: () => { applied = true; }, attempts: 2 });
  assert.equal(ok, false);
  assert.equal(applied, false);
});

test("serialised saves run in order, even after a failure", async () => {
  const run = serialised();
  const order = [];
  const a = run(async () => { await new Promise((r) => setTimeout(r, 10)); order.push("a"); throw new Error("no"); });
  const b = run(async () => { order.push("b"); });
  await assert.rejects(a);
  await b;
  assert.deepEqual(order, ["a", "b"]);
});

test("a second save queued mid-flight sends the version the first one returned", async () => {
  const run = serialised();
  let version = 1;
  const sent = [];
  let release;
  const server = (expected) => {
    sent.push(expected);
    if (expected !== version) return Promise.reject(Object.assign(new Error("conflict"), { status: 409 }));
    return Promise.resolve({ version: ++version });
  };
  const local = { version: 1, items: ["a"] };
  const save = () => run(() => saveLatest({
    snapshot: () => JSON.stringify(local.items),
    send: async () => { const res = await server(local.version); if (sent.length === 1) await new Promise((r) => { release = r; }); return res; },
    apply: (res) => { local.version = res.version; },
    adopt: (res) => { local.version = res.version; },
  }));

  const first = save();
  await new Promise((r) => setImmediate(r));
  local.items.push("b");
  const second = save();
  release();
  await Promise.all([first, second]);

  assert.deepEqual(sent, [1, 2, 3]);
  assert.deepEqual(local, { version: 4, items: ["a", "b"] });
});
