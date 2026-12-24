import { test } from "node:test";
import assert from "node:assert/strict";
import { longDate, shortDate, fullDate, monthYear, shortWeekday } from "../../src/web/wwwroot/js/dates.js";

// Dates are British English whatever language the browser is set to.
test("dates read in British English", () => {
  assert.equal(longDate("2026-12-23"), "Wednesday 23 December");
  assert.equal(fullDate("2026-12-23T10:00:00"), "23 December 2026");
  assert.equal(monthYear("2026-12-01"), "December 2026");
  assert.equal(shortWeekday("2026-12-23"), "Wed");
});

test("short dates leave out the year only within the current year", () => {
  const now = new Date("2026-06-01T12:00:00");
  assert.equal(shortDate("2026-12-23T10:00:00", now), "23 Dec");
  assert.equal(shortDate("2025-12-23T10:00:00", now), "23 Dec 2025");
});
