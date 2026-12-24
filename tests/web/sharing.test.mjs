import { test } from "node:test";
import assert from "node:assert/strict";
import { recentShares, newestFirst, shareCaption, shareHref } from "../../src/web/wwwroot/js/sharing.js";

const shares = [
  { resourceType: "outfit", resourceId: "o1", name: "Old", from: "Adam", createdAt: "2026-01-02T09:00:00Z" },
  { resourceType: "trip", resourceId: "t1", name: "Rome", from: "Dad", createdAt: "2026-03-01T09:00:00Z" },
  { resourceType: "outfit", resourceId: "o2", name: "New", from: "Adam", createdAt: "2026-02-10T09:00:00Z" },
];

test("recent shares come newest first, filtered by type and capped", () => {
  assert.deepEqual(recentShares(shares).map((s) => s.name), ["Rome", "New", "Old"]);
  assert.deepEqual(recentShares(shares, { type: "outfit", limit: 1 }).map((s) => s.name), ["New"]);
  assert.deepEqual(recentShares(undefined), []);
});

test("a long list shows the newest five and counts the rest", () => {
  const tokens = Array.from({ length: 8 }, (_, i) => ({ id: i, createdAt: `2026-01-0${i + 1}T00:00:00Z` }));
  const { shown, hidden } = newestFirst(tokens, 5);
  assert.deepEqual(shown.map((t) => t.id), [7, 6, 5, 4, 3]);
  assert.equal(hidden, 3);
  assert.equal(newestFirst(tokens.slice(0, 2), 5).hidden, 0);
});

test("captions and links say who and where", () => {
  assert.equal(shareCaption(shares[1]), "Packing list from Dad");
  assert.equal(shareCaption({ resourceType: "outfit", grantee: "Mum" }, true), "Outfit · shared with Mum");
  assert.equal(shareHref(shares[1]), "#/shared/trips/t1");
  assert.equal(shareHref(shares[0], true), "#/outfits/o1");
});
