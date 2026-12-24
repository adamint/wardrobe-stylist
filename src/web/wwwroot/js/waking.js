// The calm state shown while Cloakroom starts after scaling to zero. api.js announces the state; this draws it.
// While the page shows this device's saved copy (see cache.js), a small "Updating…" pill replaces the big card.
import { h, clear } from "./ui.js";

export function startWaking({ retry }) {
  const box = document.getElementById("waking");
  if (!box) return;
  let wake = "awake";
  // "updating" while the saved copy is on screen, "failed" if the api couldn't be reached, null otherwise.
  let saved = null;

  const draw = () => {
    if (saved) {
      const failed = saved === "failed";
      clear(box, h("div", { class: `waking-pill${failed ? " failed" : ""}` },
        failed ? null : h("span", { class: "spinner", "aria-hidden": "true" }),
        h("span", null, failed ? "Couldn't update. Showing your saved copy." : "Updating…"),
        failed ? h("button", { class: "quiet", type: "button", onclick: () => { saved = "updating"; draw(); retry(); } }, "Try again") : null));
      return;
    }
    if (wake === "awake") {
      clear(box);
      return;
    }
    const failed = wake === "failed";
    clear(box, h("div", { class: `waking-card${failed ? " failed" : ""}` },
      failed ? null : h("span", { class: "spinner", "aria-hidden": "true" }),
      h("div", { class: "waking-text" },
        h("p", { class: "waking-title" }, failed ? "Cloakroom didn't wake up" : "Waking up your wardrobe…"),
        h("p", null, failed
          ? "It's taking longer than usual. Check your connection, then try again."
          : "This can take up to a minute.")),
      failed ? h("button", { class: "secondary", type: "button", onclick: () => { wake = "waking"; draw(); retry(); } }, "Try again") : null));
  };

  window.addEventListener("cloakroom:wake", (e) => { wake = e.detail.state; draw(); });
  window.addEventListener("cloakroom:saved", (e) => {
    saved = e.detail.state === "updated" ? null : e.detail.state;
    draw();
  });
}
