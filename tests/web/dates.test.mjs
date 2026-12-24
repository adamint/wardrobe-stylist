import { test } from "node:test";
import assert from "node:assert/strict";
import { longDate, shortDate, dateRange, fullDate, monthYear, shortWeekday } from "../../src/web/wwwroot/js/dates.js";

// Dates are American English whatever language the browser is set to.
test("dates read in American English", () => {
  assert.equal(longDate("2026-12-23"), "Wednesday, December 23");
  assert.equal(fullDate("2026-12-23T10:00:00"), "December 23, 2026");
  assert.equal(monthYear("2026-12-01"), "December 2026");
  assert.equal(shortWeekday("2026-12-23"), "Wed");
});

test("short dates leave out the year only within the current year", () => {
  const now = new Date("2026-06-01T12:00:00");
  assert.equal(shortDate("2026-12-23T10:00:00", now), "Dec 23");
  assert.equal(shortDate("2025-12-23T10:00:00", now), "Dec 23, 2025");
});

test("date ranges say the month and year once", () => {
  const now = new Date("2026-06-01T12:00:00");
  assert.equal(dateRange("2026-12-25", "2026-12-30", now), "Dec 25 – 30");
  assert.equal(dateRange("2026-11-29", "2026-12-02", now), "Nov 29 – Dec 2");
  assert.equal(dateRange("2026-12-28", "2027-01-02", now), "Dec 28 – Jan 2, 2027");
  assert.equal(dateRange("2027-01-02", "2027-01-07", now), "Jan 2 – 7, 2027");
  assert.equal(dateRange("2026-12-25", "2026-12-25", now), "Dec 25");
});
