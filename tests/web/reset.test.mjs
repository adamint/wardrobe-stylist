import { test } from "node:test";
import assert from "node:assert/strict";
import { resetToken } from "../../src/web/wwwroot/js/reset.js";

const token = "q3Zk9_xY-2bWm8LrT0aPd7VfH4sNc1JgE6uKoQiR5yA";

test("a reset link's token is read from the route", () => {
  assert.equal(resetToken(new URLSearchParams(`token=${token}`)), token);
  assert.equal(resetToken(new URLSearchParams(`token=${encodeURIComponent(` ${token} `)}`)), token);
});

test("a missing, cut-off or mangled token counts as no token", () => {
  for (const query of ["", "token=", "token=abc", `token=${token}<script>`, `token=${"a".repeat(101)}`]) {
    assert.equal(resetToken(new URLSearchParams(query)), null, query);
  }
  assert.equal(resetToken(null), null);
});
