import { test } from "node:test";
import assert from "node:assert/strict";
import { mockupUrl, tryOnPieces, MOCKUP_MAX } from "../../src/web/wwwroot/js/mockup.js";

const A = "B1C2D3E4-0000-4000-8000-00000000000a";
const B = "a1c2d3e4-0000-4000-8000-00000000000b";

test("mockupUrl is the same for the same pieces in any order or id format", () => {
  const one = mockupUrl([{ garmentId: A }, { garmentId: B }]);
  assert.equal(one, "/media/mockup?items=a1c2d3e400004000800000000000000b,b1c2d3e400004000800000000000000a");
  assert.equal(mockupUrl([{ garmentId: B.replace(/-/g, "") }, { garmentId: A }, { garmentId: A }]), one);
  assert.equal(mockupUrl([B, A]), one);
});

test("mockupUrl has nothing to draw without pieces, and stops at the api's limit", () => {
  assert.equal(mockupUrl([]), null);
  assert.equal(mockupUrl([{ name: "No id" }]), null);
  const many = Array.from({ length: 14 }, (_, n) => `00000000-0000-4000-8000-${String(n).padStart(12, "0")}`);
  assert.equal(new URL(mockupUrl(many), "http://x").searchParams.get("items").split(",").length, MOCKUP_MAX);
});

test("tryOnPieces keeps clothes and shoes ahead of accessories, in the look's order", () => {
  const look = [
    { garmentId: "w", slot: "accessory", name: "Watch" },
    { garmentId: "b", slot: "accessory", name: "Belt" },
    { garmentId: "j", slot: "outerwear", name: "Jacket" },
    { garmentId: "s", slot: "shoes", name: "Boots" },
    { garmentId: "t", slot: "top", name: "Polo" },
    { garmentId: "p", slot: "bottom", name: "Trousers" },
    { garmentId: "g", slot: "bag", name: "Tote" },
  ];
  const { kept, left } = tryOnPieces(look);
  assert.deepEqual(kept.map((p) => p.garmentId), ["t", "p", "s", "j", "g", "w"]);
  assert.deepEqual(left.map((p) => p.name), ["Belt"]);
});

test("tryOnPieces reads the slot from the category when a piece has none, and drops repeats", () => {
  const { kept, left } = tryOnPieces([{ garmentId: "x", category: "sneakers" }, { garmentId: "y", category: "dress" }, { garmentId: "y", category: "dress" }]);
  assert.deepEqual(kept.map((p) => p.garmentId), ["y", "x"]);
  assert.equal(left.length, 0);
});
