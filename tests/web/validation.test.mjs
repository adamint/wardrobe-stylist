import { test } from "node:test";
import assert from "node:assert/strict";
import { checkEmail, checkPassword, checkLength, isHttpUrl, checkLink, checkWholeNumber, checkTripDates } from "../../src/web/wwwroot/js/validation.js";

test("emails need an @ and a domain", () => {
  assert.equal(checkEmail("adam@example.com"), null);
  assert.equal(checkEmail("  "), "Enter your email address.");
  assert.equal(checkEmail("", { required: false }), null);
  assert.match(checkEmail("adam@example"), /like name@example.com/);
  assert.match(checkEmail(`${"a".repeat(250)}@example.com`), /256/);
});

test("passwords need at least 10 characters", () => {
  assert.match(checkPassword("short"), /at least 10/);
  assert.equal(checkPassword("correct horse"), null);
});

test("text limits count trimmed characters", () => {
  assert.equal(checkLength(" x ".padEnd(205), 1, "the name"), null);
  assert.equal(checkLength("Gym", 100, "the name", { required: true }), null);
  assert.equal(checkLength(" ", 100, "a name", { required: true }), "Enter a name.");
  assert.equal(checkLength("x".repeat(101), 100, "the name"), "Keep the name under 100 characters.");
});

test("product links must be http or https web addresses", () => {
  assert.equal(isHttpUrl("https://www.onequince.com/products/crewneck"), true);
  assert.equal(isHttpUrl("http://example.com"), true);
  assert.equal(isHttpUrl("javascript:alert(1)"), false);
  assert.equal(isHttpUrl("ftp://example.com/file"), false);
  assert.equal(isHttpUrl("onequince.com/products"), false);
  assert.equal(isHttpUrl("https://localhost"), false);
  assert.equal(checkLink(""), null);
  assert.match(checkLink("", { required: true }), /Paste a link/);
  assert.match(checkLink("not a link"), /https:\/\//);
  assert.match(checkLink(`https://example.com/${"x".repeat(2000)}`), /too long/);
});

test("quantities and days are whole numbers in range", () => {
  assert.equal(checkWholeNumber("4", 1, 99, "a quantity"), null);
  assert.match(checkWholeNumber("2.5", 1, 99, "a quantity"), /whole number/);
  assert.match(checkWholeNumber("", 1, 99, "a quantity"), /whole number/);
  assert.match(checkWholeNumber("0", 1, 99, "a quantity"), /from 1 to 99/);
  assert.match(checkWholeNumber("100", 1, 99, "a quantity"), /from 1 to 99/);
});

test("trips start within five years back and three ahead and never end before they start", () => {
  const today = "2026-12-23";
  assert.equal(checkTripDates("2027-03-01", "2027-03-05", today), null);
  assert.equal(checkTripDates("2027-03-01", null, today), null);
  assert.match(checkTripDates("", null, today), /day you leave/);
  assert.match(checkTripDates("2027-03-05", "2027-03-01", today), /can't be before/);
  assert.match(checkTripDates("2030-01-01", null, today), /three years/);
  assert.match(checkTripDates("2021-12-22", null, today), /five years/);
  assert.equal(checkTripDates("2021-12-23", null, today), null);
});
