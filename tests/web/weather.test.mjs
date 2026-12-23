import { test } from "node:test";
import assert from "node:assert/strict";
import { precipWord, precipText } from "../../src/web/wwwroot/js/weather.js";

test("a snowy day says snow, not rain", () => {
  assert.equal(precipText(0.4, "Snow, -3–1°C", 1, -3), "40% chance of snow");
  assert.equal(precipWord("Snow showers, -1–2°C", 2, -1), "snow");
});

test("the temperature decides when the sky doesn't", () => {
  assert.equal(precipWord("Typical winter weather, about -6–-1°C", -1, -6), "snow");
  assert.equal(precipWord("Typical winter weather, about 0–6°C", 6, 0), "rain or snow");
  assert.equal(precipWord("Rain, 8–14°C", 14, 8), "rain");
  assert.equal(precipWord(null, null, null), "precipitation");
});

test("small chances aren't worth mentioning", () => {
  assert.equal(precipText(0.05, "Snow, -3–1°C", 1, -3), null);
  assert.equal(precipText(null, "Clear", 20, 10), null);
});
