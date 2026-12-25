import { get, post } from "./api.js";
import { h, act, dialog, toast, uuid } from "./ui.js";
import { FULL_LENGTH, defaultAngle } from "./portraits.js";
import { tryOnPieces, TRY_ON_MAX } from "./mockup.js";

// One tap from a look to a try-on preview of it, which opens on its own page and fills in when it's drawn.
// `pieces` is read when tapped, so a look that's still being edited sends what's on screen.
export function seeOnMeButton(pieces, { cls = "secondary small-btn", label = "See it on me" } = {}) {
  // A retry of the same look reuses its id, so a lost response doesn't make a second preview.
  let attempt = null;
  return h("button", { class: cls, type: "button", onclick: act(async () => {
    const list = typeof pieces === "function" ? pieces() : pieces;
    const { kept, left } = tryOnPieces(list);
    if (!kept.length) return;
    const [portraits, previews] = await Promise.all([get("/api/portraits"), get("/api/visualizations")]);
    if (!portraits.some((p) => FULL_LENGTH.includes(p.view))) {
      const go = await dialog({
        title: "Add a full-length photo of you",
        body: [h("p", null, "A try-on draws the look on a full-length photo of you. A face close-up alone isn't enough.")],
        actions: [{ label: "Not now", value: null }, { label: "Add photos", value: true, primary: true }],
      });
      if (go) location.hash = "#/settings?section=portraits";
      return;
    }
    if (!previews.tryOnAvailable) {
      toast(previews.tryOnReason || "Try-on previews aren't available right now.", { error: true });
      return;
    }
    const ids = kept.map((p) => p.garmentId ?? p.id);
    const key = JSON.stringify([...ids].sort());
    if (attempt?.key !== key) attempt = { key, id: uuid() };
    const v = await post("/api/visualizations", { garmentIds: ids, mode: "tryon", view: defaultAngle(portraits), requestId: attempt.id });
    attempt = null;
    if (left.length) toast(`A try-on holds ${TRY_ON_MAX} pieces, so ${left.map((p) => p.name || "a piece").join(", ")} ${left.length === 1 ? "was" : "were"} left off.`);
    location.hash = `#/visualize/${v.id}`;
  }) }, label);
}
