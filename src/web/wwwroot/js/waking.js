// The calm state shown while Cloakroom starts after scaling to zero. api.js announces the state; this draws it.
import { h, clear } from "./ui.js";

export function startWaking({ retry }) {
  const box = document.getElementById("waking");
  if (!box) return;

  const show = (state) => {
    if (state === "awake") {
      clear(box);
      return;
    }
    const failed = state === "failed";
    clear(box, h("div", { class: `waking-card${failed ? " failed" : ""}` },
      failed ? null : h("span", { class: "spinner", "aria-hidden": "true" }),
      h("div", { class: "waking-text" },
        h("p", { class: "waking-title" }, failed ? "Cloakroom didn't wake up" : "Waking up your wardrobe…"),
        h("p", null, failed
          ? "It's taking longer than usual. Check your connection, then try again."
          : "Cloakroom sleeps when nobody's using it. This can take up to a minute.")),
      failed ? h("button", { class: "secondary", type: "button", onclick: () => { show("waking"); retry(); } }, "Try again") : null));
  };

  window.addEventListener("cloakroom:wake", (e) => show(e.detail.state));
}
