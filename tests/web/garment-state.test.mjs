import { test } from "node:test";
import assert from "node:assert/strict";
import { sizeChoice, sizeAnswer, sourceStatus } from "../../src/web/wwwroot/js/garment-state.js";

test("a size chip is an answer on its own, with fit optional", () => {
  const m = sizeChoice("M|M");
  assert.deepEqual(m, { kind: "size", value: "M", label: "M" });
  assert.deepEqual(sizeAnswer(m), { size: "M" });
  assert.deepEqual(sizeAnswer(m, "good"), { size: "M", fit: "good" });
});

test("tag and not sure chips aren't sizes", () => {
  assert.equal(sizeChoice("tag|Add a tag photo").kind, "tag");
  assert.equal(sizeAnswer(sizeChoice("tag|Add a tag photo")), null);
  assert.deepEqual(sizeAnswer(sizeChoice("unsure|Not sure")), { unsure: true });
  assert.equal(sizeAnswer({ kind: "size", value: "  ", label: "" }), null);
});

const garment = (over = {}) => ({ listingStatus: "none", listingImages: [], jobs: [], identification: { matchStatus: "unchecked", checkedSources: [] }, ...over });

test("a finished listing search counts as searched even when no purchase source was checked", () => {
  const s = sourceStatus(garment({ jobs: [{ kind: "listing", status: "succeeded" }] }));
  assert.equal(s.searched, true);
  assert.doesNotMatch(s.text, /Not looked up/);
});

test("nothing looked up yet says so", () => {
  const s = sourceStatus(garment());
  assert.equal(s.searched, false);
  assert.match(s.text, /Not looked up yet/);
});

test("a running search shows as searching and a failed one gives its reason", () => {
  assert.equal(sourceStatus(garment({ jobs: [{ kind: "listing-web", status: "running" }] })).searching, true);
  const failed = sourceStatus(garment({ jobs: [{ kind: "listing", status: "failed", error: "The shop blocked us." }, { kind: "listing", status: "succeeded" }] }));
  assert.equal(failed.failed, true);
  assert.match(failed.text, /didn't finish\. The shop blocked us\./);
});

test("found and matched read from the real state", () => {
  const found = sourceStatus(garment({ listingStatus: "found", listingImages: [{ sourceUrl: "https://www.uniqlo.com/x", chosen: true }] }));
  assert.equal(found.text, "Found on uniqlo.com.");
  const matched = sourceStatus(garment({ identification: { matchStatus: "confirmed", checkedSources: [] } }));
  assert.match(matched.text, /Matched to your purchase/);
});

test("a skipped lookup still shows a listing found earlier", () => {
  assert.equal(sourceStatus(garment({ identification: { matchStatus: "skipped", checkedSources: [] } })).text, "Not looked up.");
  const found = sourceStatus(garment({ listingStatus: "found", listingImages: [{ sourceUrl: "https://www.uniqlo.com/x" }], identification: { matchStatus: "skipped", checkedSources: [] } }));
  assert.equal(found.text, "Found on uniqlo.com.");
});
