import { test } from "node:test";
import assert from "node:assert/strict";
import { weatherLine } from "../../src/web/wwwroot/js/weather.js";

test("today's weather reads once, without the occasion or a repeated rain word", () => {
  const line = weatherLine({ isForecast: true, summary: "Rain, -1–15°C, 77% chance of rain", tempHighC: 15.2, tempLowC: -0.6, precipChance: 0.77, precipWord: "rain" }, "winter");
  assert.equal(line, "Winter · 59°F high, 31° low · 77% chance of rain");
});

test("a forecast sky stays when it adds something", () => {
  const line = weatherLine({ isForecast: true, summary: "Cloudy, 2–9°C", tempHighC: 8.5, tempLowC: 2.4, precipChance: 0.1 }, "fall");
  assert.equal(line, "Fall · Cloudy · 47°F high, 36° low");
});

test("typical weather has no sky of its own", () => {
  const line = weatherLine({ isForecast: false, summary: "Typical for March, 4–11°C", tempHighC: 11, tempLowC: 4, precipChance: 0.3, precipWord: "rain" }, "spring");
  assert.equal(line, "Spring · 52°F high, 39° low · 30% chance of rain");
});

test("the compact weather row names the sky by kind and only shows a chance worth planning around", async () => {
  const { weatherParts } = await import("../../src/web/wwwroot/js/weather.js");
  const wet = weatherParts({ isForecast: true, summary: "Drizzle, 4–18°C", tempHighC: 18.3, tempLowC: 4.4, precipChance: 1, precipWord: "rain" });
  assert.deepEqual([wet.kind, wet.high, wet.low, wet.chance], ["rain", 65, 40, 100]);
  assert.equal(wet.spoken, "Drizzle, high 65°F, low 40°F, 100% chance of rain");
  const dry = weatherParts({ isForecast: false, summary: "Typical for March", tempHighC: 11, tempLowC: 4, precipChance: 0.1 });
  assert.deepEqual([dry.kind, dry.chance, dry.spoken], ["typical", null, "High 52°F, low 39°F"]);
});
