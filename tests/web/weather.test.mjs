import { test } from "node:test";
import assert from "node:assert/strict";
import { weatherLine } from "../../src/web/wwwroot/js/weather.js";

test("today's weather reads once, without the occasion or a repeated rain word", () => {
  const line = weatherLine({ isForecast: true, summary: "Rain, -1–15°C, 77% chance of rain", tempHighC: 15.2, tempLowC: -0.6, precipChance: 0.77, precipWord: "rain" }, "winter");
  assert.equal(line, "Winter · 15°C high, -1° low · 77% chance of rain");
});

test("a forecast sky stays when it adds something", () => {
  const line = weatherLine({ isForecast: true, summary: "Cloudy, 2–9°C", tempHighC: 8.5, tempLowC: 2.4, precipChance: 0.1 }, "autumn");
  assert.equal(line, "Autumn · Cloudy · 9°C high, 2° low");
});

test("typical weather has no sky of its own", () => {
  const line = weatherLine({ isForecast: false, summary: "Typical for March, 4–11°C", tempHighC: 11, tempLowC: 4, precipChance: 0.3, precipWord: "rain" }, "spring");
  assert.equal(line, "Spring · 11°C high, 4° low · 30% chance of rain");
});
