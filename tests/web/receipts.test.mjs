import { test } from "node:test";
import assert from "node:assert/strict";
import { receiptLine, isLive, isLink } from "../../src/web/wwwroot/js/receipt-state.js";

test("receiptLine says whether a receipt was read and what it found", () => {
  assert.deepEqual(receiptLine({ source: "text", status: "running" }), { text: "Pasted receipt: reading now…", live: true });
  assert.equal(receiptLine({ source: "file", fileName: "order.eml", status: "done", summary: "Found 1 possible match." }).text,
    "Receipt file (order.eml): Found 1 possible match.");
  const failed = receiptLine({ source: "file", fileName: "scan.pdf", status: "failed", summary: "Couldn't read any text in that PDF." });
  assert.equal(failed.failed, true);
  assert.match(failed.text, /^Receipt file \(scan\.pdf\): couldn't be read\./);
});

test("isLive follows queued and running receipts", () => {
  assert.equal(isLive({ receipts: [{ status: "done" }] }), false);
  assert.equal(isLive({ receipts: [{ status: "queued" }] }), true);
  assert.equal(isLive({ reading: true, receipts: [] }), true);
  assert.equal(isLive(null), false);
});

test("isLink only treats a lone link as a link", () => {
  assert.equal(isLink("  https://www.arket.com/p/1 "), true);
  assert.equal(isLink("Linen overshirt https://www.arket.com/p/1"), false);
  assert.equal(isLink("Order 123\nSize: M"), false);
});
