import { get } from "../api.js";
import { h, clear, frame, shortDate, cap, SLOTS, SLOT_LABELS } from "../ui.js";

export async function render(root, { params: [type, id], ctx }) {
  const data = await get(`/api/shared/${type}/${id}`);
  ctx.title(data.name);
  const back = h("a", { class: "back", href: "#/settings?section=sharing" }, "← Shared with you");
  if (type === "outfits") {
    const items = [...data.items].sort((a, b) => SLOTS.indexOf(a.slot) - SLOTS.indexOf(b.slot));
    clear(root, back,
      h("div", { class: "page-head" }, h("div", null,
        h("p", { class: "eyebrow" }, "Shared outfit · view only"),
        h("h1", null, data.name),
        data.occasion ? h("p", { class: "lead" }, cap(data.occasion.replace(/-/g, " "))) : null)),
      h("div", { class: "look" }, items.map((p) => h("div", { class: "piece" },
        frame(p.image, p.name),
        h("span", { class: "eyebrow" }, SLOT_LABELS[p.slot] ?? p.slot),
        h("span", { class: "piece-name" }, p.name)))));
    return;
  }
  const plan = new Map();
  for (const e of data.entries.filter((x) => x.kind === "outfit")) {
    const key = `Day ${e.day ?? "?"}${e.event ? ` · ${e.event}` : ""}`;
    if (!plan.has(key)) plan.set(key, []);
    plan.get(key).push(e.label);
  }
  const pack = data.entries.filter((e) => e.kind !== "outfit");
  const packed = pack.filter((e) => e.packed).length;
  clear(root, back,
    h("div", { class: "page-head" }, h("div", null,
      h("p", { class: "eyebrow" }, "Shared packing list · view only"),
      h("h1", null, data.name),
      h("p", { class: "lead" }, [data.destination, data.startDate && `${shortDate(data.startDate)} – ${shortDate(data.endDate)}`].filter(Boolean).join(" · ")),
      data.weatherSummary ? h("p", { class: "small muted" }, data.weatherSummary) : null),
      h("p", { class: "small" }, `${packed} of ${pack.length} packed`)),
    h("div", { class: "trip-columns" },
      h("section", null, h("h2", { class: "section-title" }, h("span", null, "Outfits by day")),
        [...plan].map(([label, items]) => h("section", { class: "day" }, h("h3", null, label), h("p", null, items.join(", "))))),
      h("section", null, h("h2", { class: "section-title" }, h("span", null, "Pack")),
        h("ul", { class: "entries" }, pack.map((e) => h("li", { class: `no-photo${e.packed ? " packed" : ""}` },
          h("span", { "aria-label": e.packed ? "Packed" : "Not packed" }, e.packed ? "✓" : "○"),
          h("span", { class: "entry-label" }, e.label),
          h("span")))))));
}
