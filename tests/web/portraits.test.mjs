import { test } from "node:test";
import assert from "node:assert/strict";
import { guessView, sortPortraits, defaultAngle, boardAngles, colorOrder } from "../../src/web/wwwroot/js/portraits.js";

test("guessView reads the file name first", () => {
  assert.equal(guessView("IMG_side.jpg", 1000, 1000), "side");
  assert.equal(guessView("me-45.heic"), "three-quarter");
  assert.equal(guessView("back view.png"), "back");
  assert.equal(guessView("face-closeup.jpg", 600, 1200), "face");
  assert.equal(guessView("front.jpg", 1000, 1000), "front");
  // "backpack" or "IMG_4512" aren't a back or 45° view.
  assert.equal(guessView("backpack.jpg", 600, 1200), "front");
  assert.equal(guessView("IMG_4512.jpg", 600, 1200), "front");
});

test("guessView falls back to shape: square is a face, tall is full-length", () => {
  assert.equal(guessView("IMG_1.jpg", 1000, 1050), "face");
  assert.equal(guessView("IMG_1.jpg", 1200, 900), "face");
  assert.equal(guessView("IMG_1.jpg", 900, 1600), "front");
  assert.equal(guessView("IMG_1.jpg"), "front");
});

const p = (id, view, createdAt = "2025-01-01") => ({ id, view, createdAt });

test("sortPortraits orders front, 45°, side, back, face, newest first within a view", () => {
  const sorted = sortPortraits([p("f", "face"), p("b", "back"), p("s", "side"), p("old", "front", "2024-01-01"), p("new", "front", "2025-06-01"), p("q", "three-quarter")]);
  assert.deepEqual(sorted.map((x) => x.id), ["new", "old", "q", "s", "b", "f"]);
});

test("defaultAngle prefers front, then 45°, then any full-length view, never face", () => {
  assert.equal(defaultAngle([p("a", "side"), p("b", "three-quarter")]), "three-quarter");
  assert.equal(defaultAngle([p("a", "back"), p("b", "face")]), "back");
  assert.equal(defaultAngle([p("a", "face")]), "front");
  assert.deepEqual(boardAngles([p("a", "face"), p("b", "back"), p("c", "front")]), ["front", "back"]);
});

test("colorOrder puts the face close-up first, then front", () => {
  assert.deepEqual(colorOrder([p("s", "side"), p("fr", "front"), p("fa", "face")]).map((x) => x.id), ["fa", "fr", "s"]);
});
