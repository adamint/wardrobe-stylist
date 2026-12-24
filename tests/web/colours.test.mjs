import { test } from "node:test";
import assert from "node:assert/strict";
import { analyse, average, srgbToLab } from "../../src/web/wwwroot/js/colours.js";

test("srgbToLab maps white and black to the ends of the lightness scale", () => {
  assert.ok(Math.abs(srgbToLab([255, 255, 255]).L - 100) < 0.5);
  assert.ok(Math.abs(srgbToLab([0, 0, 0]).L) < 0.5);
});

test("average rounds each channel", () => {
  assert.deepEqual(average([[0, 0, 0], [255, 101, 10]]), [128, 51, 5]);
});

test("golden skin reads as warm and gets a warm palette", () => {
  const a = analyse([224, 172, 105]);
  assert.equal(a.undertone, "warm");
  assert.ok(a.suits.includes("camel"));
  assert.ok(a.avoid.includes("icy blue"));
});

test("pink skin reads as cool", () => {
  assert.equal(analyse([240, 190, 190]).undertone, "cool");
});

test("depth follows lightness", () => {
  assert.equal(analyse([240, 205, 185]).depth, "light");
  assert.equal(analyse([100, 65, 45]).depth, "deep");
});

test("hair sample sets contrast, and its absence leaves contrast unknown", () => {
  assert.equal(analyse([240, 205, 185], [30, 22, 18]).contrast, "high");
  assert.equal(analyse([240, 205, 185], [220, 190, 150]).contrast, "low");
  assert.equal(analyse([240, 205, 185]).contrast, null);
});

test("shadowed or colourless samples come with a warning", () => {
  assert.ok(analyse([30, 25, 22]).warnings.some((w) => w.includes("shadowed")));
  assert.ok(analyse([150, 150, 150]).warnings.some((w) => w.includes("light")));
});
