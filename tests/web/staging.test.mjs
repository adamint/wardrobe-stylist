import { test } from "node:test";
import assert from "node:assert/strict";
import { groupRows, oversized, oversizedMessage, MAX_VIEWS, intakeFields, detailsProblem, MAX_DETAILS } from "../../src/web/wwwroot/js/staging.js";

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

test("only the details the person filled in are sent with the upload", () => {
  assert.deepEqual(intakeFields({ text: "  Navy linen shirt, size M ", link: " ", open: true }), { details: "Navy linen shirt, size M" });
  assert.deepEqual(intakeFields({ text: "", link: "https://shop.example/p" }), { link: "https://shop.example/p" });
  assert.deepEqual(intakeFields(undefined), {});
  assert.equal(intakeFields({ text: "x".repeat(MAX_DETAILS + 5) }).details.length, MAX_DETAILS);
});

test("a product link that isn't a web link names its garment", () => {
  const row = (same, link) => ({ same, details: { text: "", link } });
  assert.equal(detailsProblem([row(false, "https://shop.example/p")]), null);
  assert.equal(detailsProblem([row(false, "")]), null);
  assert.match(detailsProblem([row(false, "javascript:alert(1)")]), /^The product link/);
  assert.match(detailsProblem([row(false, ""), row(true, ""), row(false, "shop.example/p")]), /^Garment 2: the product link/);
});
