import { get, post } from "../api.js";
import { h, clear, frame, shortDate, cap, act, toast, dialog, field, lookMockup, SLOTS, SLOT_LABELS } from "../ui.js";
import { recentShares, shareCaption, shareHref } from "../sharing.js";

// A short "Shared with you" list for Today, Outfits and Trips. Nothing shows when nothing's been shared.
export function sharedWithYou(list, { type, limit = 3, title = "Shared with you" } = {}) {
  const items = recentShares(list, { type, limit });
  if (!items.length) return null;
  return h("section", { class: "shared-strip", "aria-labelledby": `shared-${type ?? "all"}-title` },
    h("h2", { id: `shared-${type ?? "all"}-title`, class: "label" }, title),
    h("ul", null, items.map((s) => h("li", null, h("a", { href: shareHref(s) },
      h("span", { class: "shared-name" }, s.name),
      h("span", { class: "small muted" }, `${shareCaption(s)} · ${shortDate(s.createdAt)}`))))),
    h("a", { class: "small", href: "#/settings?section=sharing" }, "Everything shared"));
}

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
      h("div", { class: "plate today-look" }, lookMockup(items, { cls: "hero-mockup" }),
        h("div", { class: "look hero" }, items.map((p) => h("div", { class: "piece" },
          frame(p.image, p.name),
          h("span", { class: "eyebrow" }, SLOT_LABELS[p.slot] ?? p.slot),
          h("span", { class: "piece-name" }, p.name))))));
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
      h("div", { class: "stack" },
        h("p", { class: "small" }, `${packed} of ${pack.length} packed`),
        pack.some((e) => e.kind === "checklist") ? h("button", { class: "secondary small-btn", type: "button", onclick: act(() => copyList(data)) }, "Copy checklist to my lists") : null)),
    h("div", { class: "trip-columns" },
      h("section", null, h("h2", { class: "section-title" }, h("span", null, "Outfits by day")),
        [...plan].map(([label, items]) => h("section", { class: "day" }, h("h3", null, label), h("p", null, items.join(", "))))),
      h("section", null, h("h2", { class: "section-title" }, h("span", null, "Pack")),
        h("ul", { class: "entries" }, pack.map((e) => h("li", { class: `no-photo${e.packed ? " packed" : ""}` },
          h("span", { "aria-label": e.packed ? "Packed" : "Not packed" }, e.packed ? "✓" : "○"),
          h("span", { class: "entry-label" }, e.label),
          h("span")))))));
}

// Copies the checklist lines (not the other person's clothes) into a packing list of your own.
async function copyList(data) {
  const name = h("input", { type: "text", maxlength: "100", value: data.name, required: true, autocomplete: "off" });
  const value = await dialog({ title: "Copy to your packing lists",
    body: [h("p", { class: "muted" }, "You get your own copy of the checklist. Their clothes aren't copied, and their list doesn't change."), field("Name", name)],
    actions: [{ label: "Cancel", value: null }, { label: "Copy", primary: true, value: () => name.value.trim(),
      validate: () => { if (!name.value.trim()) { toast("Give the list a name.", { error: true }); return false; } return true; } }] });
  if (!value) return;
  const list = await post(`/api/shared/trips/${data.id}/save-as-list`, { name: value });
  toast(`Copied ${list.items} ${list.items === 1 ? "item" : "items"} to ${list.name}.`);
}
