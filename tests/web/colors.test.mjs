import { test } from "node:test";
import assert from "node:assert/strict";
import { analyze, average, srgbToLab } from "../../src/web/wwwroot/js/colors.js";

test("srgbToLab maps white and black to the ends of the lightness scale", () => {
  assert.ok(Math.abs(srgbToLab([255, 255, 255]).L - 100) < 0.5);
  assert.ok(Math.abs(srgbToLab([0, 0, 0]).L) < 0.5);
});

test("average rounds each channel", () => {
  assert.deepEqual(average([[0, 0, 0], [255, 101, 10]]), [128, 51, 5]);
});

test("golden skin reads as warm and gets a warm palette", () => {
  const a = analyze([224, 172, 105]);
  assert.equal(a.undertone, "warm");
  assert.ok(a.suits.includes("camel"));
  assert.ok(a.avoid.includes("icy blue"));
});

test("pink skin reads as cool", () => {
  assert.equal(analyze([240, 190, 190]).undertone, "cool");
});

test("depth follows lightness", () => {
  assert.equal(analyze([240, 205, 185]).depth, "light");
  assert.equal(analyze([100, 65, 45]).depth, "deep");
});

test("hair sample sets contrast, and its absence leaves contrast unknown", () => {
  assert.equal(analyze([240, 205, 185], [30, 22, 18]).contrast, "high");
  assert.equal(analyze([240, 205, 185], [220, 190, 150]).contrast, "low");
  assert.equal(analyze([240, 205, 185]).contrast, null);
});

test("shadowed or colorless samples come with a warning", () => {
  assert.ok(analyze([30, 25, 22]).warnings.some((w) => w.includes("shadowed")));
  assert.ok(analyze([150, 150, 150]).warnings.some((w) => w.includes("light")));
});
