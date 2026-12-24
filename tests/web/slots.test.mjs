import { test } from "node:test";
import assert from "node:assert/strict";
import { slotFor, accessoryKind, accessoryGroup, SLOTS, SLOT_LABELS, CATEGORIES, ALL_CATEGORIES } from "../../src/web/wwwroot/js/slots.js";

test("known categories map to their slot", () => {
  assert.equal(slotFor("suit"), "suit");
  assert.equal(slotFor("suit jacket"), "outerwear");
  assert.equal(slotFor("suit pants"), "bottom");
  assert.equal(slotFor("bike jersey"), "top");
  assert.equal(slotFor("running tights"), "bottom");
  assert.equal(slotFor("Gloves"), "accessory");
});

test("free text takes the slot of its last garment word", () => {
  assert.equal(slotFor("hiking pants"), "bottom");
  assert.equal(slotFor("shirt dress"), "dress");
  assert.equal(slotFor("wool sweatpants"), "bottom");
  assert.equal(slotFor("vintage polos"), "top");
  assert.equal(slotFor("team jerseys"), "top");
  assert.equal(slotFor("linen long sleeve shirt"), "top");
  assert.equal(slotFor("something odd"), "accessory");
});

test("suit sits right after dress and has a label", () => {
  assert.equal(SLOTS.indexOf("suit"), SLOTS.indexOf("dress") + 1);
  assert.equal(SLOT_LABELS.suit, "Suit");
  for (const slot of Object.keys(CATEGORIES)) assert.ok(SLOTS.includes(slot) && SLOT_LABELS[slot], slot);
});

test("accessories map to a kind and a per-look limit", () => {
  assert.deepEqual(accessoryKind("bow tie"), { kind: "neckwear", limit: 1, label: "tie" });
  assert.equal(accessoryKind("tie").kind, "neckwear");
  assert.equal(accessoryKind("sunglasses").kind, "eyewear");
  assert.equal(accessoryKind("beanie").kind, "hat");
  assert.equal(accessoryKind("necklace").limit, 3);
  assert.equal(accessoryKind("earrings").kind, "earrings");
  assert.equal(accessoryKind("rings").kind, "ring");
  assert.equal(accessoryKind("accessory", "Silver watch").kind, "watch");
  assert.equal(accessoryKind("accessory", "Lucky charm").kind, "other");
  assert.equal(slotFor("pocket square"), "accessory");
  assert.equal(slotFor("sunglasses"), "accessory");
});

test("categories are offered in American English", () => {
  for (const us of ["pants", "sneakers", "sweater", "sweatpants", "jewelry", "t-shirt", "vest"]) assert.ok(ALL_CATEGORIES.includes(us), us);
  assert.equal(slotFor("sneakers"), "shoes");
  assert.equal(slotFor("cashmere sweater"), "layer");
  assert.equal(slotFor("tee"), "top");
});

test("accessories get their own wardrobe sections", () => {
  assert.equal(slotFor("glasses"), "accessory");
  assert.equal(accessoryKind("glasses").kind, "glasses");
  assert.equal(accessoryGroup("glasses"), "Glasses");
  assert.equal(accessoryGroup("sunglasses"), "Sunglasses");
  assert.equal(accessoryGroup("bow tie"), "Ties");
  assert.equal(accessoryGroup("beanie"), "Hats");
  assert.equal(accessoryGroup("earrings"), "Jewelry");
  assert.equal(accessoryGroup("accessory", "Brown leather belt"), "Belts");
  assert.equal(accessoryGroup("accessory", "Lucky charm"), "Other accessories");
});
