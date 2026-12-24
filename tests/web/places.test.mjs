import { test } from "node:test";
import assert from "node:assert/strict";
import { PICK_ERROR, placeFromCandidate, placeDetail, moveActive, placeError, debounce, latestOnly, searchCache } from "../../src/web/wwwroot/js/places.js";

const dc = { name: "Washington", region: "District of Columbia", country: "United States", countryCode: "US", label: "Washington, District of Columbia, US", latitude: 38.9, longitude: -77.04, timeZone: "America/New_York" };

test("a picked place keeps its coordinates and time zone so forecasts don't look it up again", () => {
  assert.deepEqual(placeFromCandidate(dc), { place: "Washington", label: dc.label, latitude: 38.9, longitude: -77.04, timeZone: "America/New_York" });
  assert.equal(placeFromCandidate({ ...dc, timeZone: undefined }).timeZone, null);
  assert.equal(placeDetail(dc), "District of Columbia, United States");
  assert.equal(placeDetail({ name: "Singapore", region: "Singapore", countryCode: "SG" }), "SG");
});

test("arrow keys wrap through the options", () => {
  assert.equal(moveActive(-1, 3, "ArrowDown"), 0);
  assert.equal(moveActive(2, 3, "ArrowDown"), 0);
  assert.equal(moveActive(0, 3, "ArrowUp"), 2);
  assert.equal(moveActive(-1, 3, "ArrowUp"), 2);
  assert.equal(moveActive(1, 3, "End"), 2);
  assert.equal(moveActive(2, 3, "Home"), 0);
  assert.equal(moveActive(1, 3, "a"), 1);
  assert.equal(moveActive(0, 0, "ArrowDown"), -1);
});

test("typed text has to be picked from the list unless it's the place saved before", () => {
  assert.equal(placeError({ text: "Washington DC" }), PICK_ERROR);
  assert.equal(placeError({ text: dc.label, picked: dc }), null);
  assert.equal(placeError({ text: "Washington", picked: dc }), PICK_ERROR);
  assert.equal(placeError({ text: " Lisbon ", initial: "Lisbon" }), null);
  assert.equal(placeError({ text: "Lisbon, PT", initial: "Lisbon" }), PICK_ERROR);
  assert.equal(placeError({ text: "" }), null);
  assert.equal(placeError({ text: "  ", required: true }), "Enter a place.");
  assert.equal(placeError({ text: "Lisbon", searchDown: true }), null);
});

test("search waits for typing to pause and can be canceled", () => {
  let now = 0;
  const pending = new Map();
  let id = 0;
  const timers = {
    setTimeout: (fn, ms) => { pending.set(++id, { fn, at: now + ms }); return id; },
    clearTimeout: (h) => pending.delete(h),
  };
  const tick = (ms) => { now += ms; for (const [h, t] of [...pending]) if (t.at <= now) { pending.delete(h); t.fn(); } };
  const calls = [];
  const search = debounce((q) => calls.push(q), 250, timers);

  search("Wa"); tick(100); search("Wash"); tick(249);
  assert.deepEqual(calls, []);
  tick(1);
  assert.deepEqual(calls, ["Wash"]);
  search("Washington"); search.cancel(); tick(500);
  assert.deepEqual(calls, ["Wash"]);
});

test("only the newest search's answer counts", () => {
  const seq = latestOnly();
  const first = seq.next();
  const second = seq.next();
  assert.equal(seq.isLatest(first), false);
  assert.equal(seq.isLatest(second), true);
  seq.cancel();
  assert.equal(seq.isLatest(second), false);
});

test("the client cache ignores case and spacing and drops the oldest entry when full", () => {
  const cache = searchCache(2);
  cache.set("Washington  DC", [dc]);
  assert.deepEqual(cache.get(" washington dc"), [dc]);
  cache.set("Lisbon", []);
  cache.set("Paris", []);
  assert.equal(cache.get("Washington DC"), undefined);
  assert.deepEqual(cache.get("paris"), []);
});
