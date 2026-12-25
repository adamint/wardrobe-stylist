import { get, qs } from "../api.js";
import { h, clear, busy, frame, lookCard, loading, plural, weatherRow } from "../ui.js";
import { designerHref, shownCompanions } from "../piece-looks.js";

// "Ways to wear it" on the garment page: looks built around this piece and the saved outfits it's in.
// Loads after the rest of the page, and only for pieces in the wardrobe (not drafts or archived ones).
export function garmentLooks(id, { isCurrent, loadOccasions }) {
  const el = h("section", { class: "panel ways", "aria-labelledby": "ways-h", hidden: true });
  const body = h("div", { class: "stack" });
  const occasionSelect = h("select", { name: "ways-occasion", "aria-label": "Occasion", class: "ways-occasion" });
  const head = h("div", { class: "panel-head" }, h("h2", { id: "ways-h" }, "Ways to wear it"), occasionSelect);
  el.append(head, body);

  let started = false;
  let occasion = null;
  let avoid = [];
  let request = 0;
  let all = [];

  occasionSelect.addEventListener("change", () => { occasion = occasionSelect.value; avoid = []; load().catch(() => {}); });

  async function fillOccasions() {
    all = (await loadOccasions()).filter((o) => !o.activity);
    fill(null);
  }

  // Occasions the piece suits come first; the rest stay pickable, and the page says when one doesn't suit it.
  function fill(suited) {
    const option = (o) => h("option", { value: o.key }, o.label);
    const fits = suited ? all.filter((o) => suited.includes(o.key)) : all;
    const others = suited ? all.filter((o) => !suited.includes(o.key)) : [];
    clear(occasionSelect, others.length
      ? [h("optgroup", { label: "Suits this piece" }, fits.map(option)), h("optgroup", { label: "Other occasions" }, others.map(option))]
      : fits.map(option));
    if (occasion) occasionSelect.value = occasion;
  }

  async function load({ more = false } = {}) {
    const mine = ++request;
    if (!more) clear(body, loading("Finding looks…"));
    let data;
    try {
      data = await get(`/api/garments/${id}/looks${qs({ occasion, avoid: more ? avoid.join(",") : "" })}`);
    } catch (e) {
      if (!isCurrent() || mine !== request) return;
      clear(body, h("p", { class: "muted" }, "Looks aren't available right now. ",
        h("button", { class: "secondary small-btn", type: "button", onclick: () => load().catch(() => {}) }, "Try again")));
      return;
    }
    if (!isCurrent() || mine !== request) return;
    occasion = data.occasion;
    if (all.length && data.suited) fill(data.suited);
    if ([...occasionSelect.options].some((o) => o.value === occasion)) occasionSelect.value = occasion;
    avoid = shownCompanions(more ? avoid : [], data.looks, id);
    draw(data);
  }

  function draw(data) {
    const looks = data.looks.filter((l) => l.look.pieces.length > 1);
    const empty = data.looks.find((l) => l.look.pieces.length <= 1)?.look;
    const moreBtn = h("button", { class: "secondary small-btn", type: "button",
      onclick: (e) => busy(e.currentTarget, () => load({ more: true })) }, "More ideas");
    const w = data.weather;
    clear(body,
      w?.isForecast ? weatherRow(w) : null,
      ...(data.notices ?? []).map((n) => h("p", { class: "muted ways-notice" }, n)),
      looks.length
        ? h("div", { class: "ways-looks" }, looks.map(({ look, reason }) => lookCard({ ...look, notes: reason ? [reason] : [] }, {
          showReasons: false,
          actions: [h("a", { class: "secondary small-btn", href: designerHref(look, id, data.occasion) }, "Open in designer")],
        })))
        : h("p", { class: "muted" }, empty?.missingSlots?.length || empty?.missingItems?.length
          ? "Not enough pieces to build a look for this occasion yet."
          : "Nothing to pair it with yet. Add a few more pieces."),
      looks.length ? h("div", { class: "row" }, moreBtn) : null,
      saved(data.saved));
  }

  function saved({ count, outfits }) {
    if (!count) return null;
    return h("div", { class: "stack ways-saved" },
      h("h3", { class: "label" }, `Saved outfits with it (${count})`),
      h("div", { class: "related-saved" }, outfits.map((o) => h("a", { class: "related-card", href: `#/outfits/${o.id}` },
        h("div", { class: "mini-look" }, o.pieces.slice(0, 4).map((p) => frame(p.image, p.name))),
        h("strong", null, o.name),
        h("span", { class: "small muted" }, plural(o.pieces.length, "piece"))))),
      count > outfits.length ? h("a", { class: "small tap-link", href: "#/outfits" }, "All outfits") : null);
  }

  // Called on every redraw of the garment page; the first time the piece is active, the looks load.
  function update(g) {
    el.hidden = g.status !== "active";
    if (el.hidden || started) return;
    started = true;
    const go = () => {
      if (!isCurrent()) return;
      fillOccasions().catch(() => {}).finally(() => load().catch(() => {}));
    };
    "requestIdleCallback" in window ? requestIdleCallback(go, { timeout: 600 }) : setTimeout(go, 50);
  }

  return { el, update };
}
