import { test } from "node:test";
import assert from "node:assert/strict";
import { designerHref, shownCompanions } from "../../src/web/wwwroot/js/piece-looks.js";

const look = (...ids) => ({ look: { pieces: ids.map((garmentId) => ({ garmentId })) } });

test("designerHref opens the exact look with the styled piece pinned", () => {
  const href = designerHref(look("pin", "a", "b").look, "pin", "work");
  const q = new URLSearchParams(href.split("?")[1]);
  assert.ok(href.startsWith("#/designer?"));
  assert.equal(q.get("items"), "a,b");
  assert.equal(q.get("pin"), "pin");
  assert.equal(q.get("occasion"), "work");
});

test("shownCompanions adds new companions and starts again once nothing new comes back", () => {
  assert.deepEqual(shownCompanions([], [look("pin", "a"), look("pin", "b")], "pin"), ["a", "b"]);
  assert.deepEqual(shownCompanions(["a", "b"], [look("pin", "c")], "pin"), ["a", "b", "c"]);
  assert.deepEqual(shownCompanions(["a", "b", "c"], [look("pin", "a")], "pin"), ["a"]);
  assert.equal(shownCompanions([], [look(..."abcdefgh".split(""))], "pin", 5).length, 5);
});
