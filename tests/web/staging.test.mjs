import { test } from "node:test";
import assert from "node:assert/strict";
import { groupRows, oversized, oversizedMessage, MAX_VIEWS } from "../../src/web/wwwroot/js/staging.js";

const rows = (...same) => same.map((s, i) => ({ id: i, same: s }));

test("photos marked as the same garment join the one above", () => {
  const groups = groupRows(rows(false, true, false, true, true));
  assert.deepEqual(groups.map((g) => g.map((r) => r.id)), [[0, 1], [2, 3, 4]]);
});

test("a first photo marked as the same garment still starts one", () => {
  assert.equal(groupRows(rows(true, true)).length, 1);
});

test("a garment with more photos than the api takes is flagged, and regrouping clears it", () => {
  const r = rows(false, ...Array(MAX_VIEWS).fill(true));
  assert.deepEqual(oversized(r), [1]);
  assert.match(oversizedMessage(oversized(r)), /Garment 1 has more than 6 photos/);
  r[3].same = false;
  assert.deepEqual(oversized(r), []);
  assert.equal(oversizedMessage([]), null);
});

test("exactly the limit is allowed", () => {
  assert.deepEqual(oversized(rows(false, ...Array(MAX_VIEWS - 1).fill(true))), []);
});
