import { test } from "node:test";
import assert from "node:assert/strict";
import { sizeChoice, sizeAnswer, sourceStatus, catalogProgress, pollDelay, batchSummary, autoFillNote } from "../../src/web/wwwroot/js/garment-state.js";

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

test("the photo progress bar follows the worker's stage and never claims done early", () => {
  assert.deepEqual(catalogProgress({ status: "running", kind: "revise", stage: "Making attempt 2 of 3", progress: 47 }), { percent: 47, text: "Making attempt 2 of 3…" });
  assert.deepEqual(catalogProgress({ status: "queued", kind: "intake" }), { percent: 2, text: "Waiting to start…" });
  assert.equal(catalogProgress({ status: "running", stage: "Done", progress: 100 }).percent, 99);
});

test("polling slows down while the page is hidden", () => {
  assert.equal(pollDelay(0), 4000);
  assert.equal(pollDelay(1), 15_000);
  assert.equal(pollDelay(2), 30_000);
  assert.equal(pollDelay(9), 60_000);
});

test("the bulk bar counts failures as finished and says how many didn't work", () => {
  assert.deepEqual(batchSummary({ total: 40, done: 12, failed: 2, pending: 26 }), { finished: false, percent: 35, text: "12 of 40 done, 2 didn't work" });
  assert.equal(batchSummary({ total: 3, done: 2, failed: 1, pending: 0 }).finished, true);
  assert.equal(batchSummary({ total: 3, done: 3, failed: 0, pending: 0 }).text, "3 of 3 done");
});

test("filled-in fields are named once, in plain words", () => {
  assert.equal(autoFillNote([], {}), null);
  assert.equal(autoFillNote([{ field: "brand" }, { field: "styleCode" }, { field: "brand" }], { brand: "Brand", styleCode: "Style code" }), "brand, style code");
});
