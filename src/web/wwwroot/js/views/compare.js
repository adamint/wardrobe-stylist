import { get, post, qs } from "../api.js";
import { h, clear, frame, act, toast, cap, emptyState, garmentTile, shortDate, slotFor } from "../ui.js";

const ROWS = [
  ["color", "Color"],
  ["pattern", "Pattern"],
  ["category", "Category"],
  ["formality", "Formality"],
  ["fabric", "Fabric"],
  ["brand", "Brand"],
  ["seasons", "Seasons"],
  ["occasions", "Occasions"],
  ["wearCount", "Worn"],
];

export async function render(root, { query, ctx, isCurrent }) {
  ctx.title("Compare");
  const ids = (query.get("ids") ?? "").split(",").filter(Boolean).slice(0, 3);
  // Opened from the designer: offer to swap a candidate into that outfit slot, in place of the first piece
  // (the one in the outfit), which matters when the look holds several accessories.
  const outfitId = query.get("outfit");
  const slot = query.get("slot");

  if (ids.length < 2) {
    const all = await get("/api/garments");
    const base = all.find((g) => g.id === ids[0]);
    const similar = all.filter((g) => g.id !== ids[0] && (!base || g.slot === base.slot));
    clear(root,
      h("a", { class: "back", href: base ? `#/wardrobe/${base.id}` : "#/wardrobe" }, "← Back"),
      h("div", { class: "page-head" }, h("div", null, h("h1", null, "Compare"),
        h("p", { class: "lead" }, base ? `Choose up to two pieces to compare with ${base.name || "this garment"}.` : "Choose two or three pieces."))),
      similar.length
        ? h("div", { class: "grid" }, similar.map((g) => h("div", { class: "stack" }, garmentTile(g),
          h("a", { class: "secondary small-btn", href: `#/compare${qs({ ids: [...ids, g.id].join(","), outfit: outfitId, slot })}` }, "Compare"))))
        : emptyState("Nothing similar yet", "Add more pieces in the same category to compare them."));
    return;
  }

  const data = await get(`/api/compare?ids=${ids.join(",")}`);
  const items = data.items;
  const differs = new Set(data.differences ?? []);
  const value = (g, key) => {
    if (key === "wearCount") return g.wearCount ? `${g.wearCount}×${g.lastWornAt ? `, last ${shortDate(g.lastWornAt)}` : ""}` : "Not yet";
    const v = g[key];
    if (Array.isArray(v)) return v.length ? v.map((x) => cap(x.replace(/-/g, " "))).join(", ") : "—";
    return v ? cap(String(v)) : "—";
  };

  clear(root,
    h("a", { class: "back", href: outfitId ? `#/outfits/${outfitId}` : "#/wardrobe" }, "← ", outfitId ? "Back to the outfit" : "Wardrobe"),
    h("div", { class: "page-head" }, h("div", null, h("h1", null, "Compare"),
      h("p", { class: "lead" }, differs.size ? `They differ in ${[...differs].map((d) => (ROWS.find((r) => r[0] === d)?.[1] ?? d).toLowerCase()).join(", ")}.` : "These look very alike."))),
    h("div", { class: "scroll-x" },
      h("table", { class: "compare" },
        h("caption", { class: "sr" }, "Garment comparison"),
        h("thead", null, h("tr", null, h("td", null),
          items.map((g) => h("th", { scope: "col" },
            h("a", { href: `#/wardrobe/${g.id}`, class: "plain-link gap-2" },
              frame(g.image, g.name), h("span", { class: "tile-name" }, g.name || "Untitled")))))),
        h("tbody", null, ROWS.map(([key, label]) => h("tr", { class: differs.has(key) ? "differs" : null },
          h("th", { scope: "row" }, label, differs.has(key) ? h("span", { class: "sr" }, " (differs)") : null),
          items.map((g) => h("td", null, value(g, key))))),
          outfitId ? h("tr", null, h("th", { scope: "row" }, "Outfit"), items.map((g) => h("td", null, g.id === ids[0]
            ? h("span", { class: "small muted" }, "In the look")
            : h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
              const outfit = (await get(`/api/outfits/${outfitId}`)).outfit;
              await post(`/api/outfits/${outfitId}/swap`, { slot: slot || slotFor(g.category), garmentId: g.id, replace: ids[0], expectedVersion: outfit.version });
              toast(`Swapped in ${g.name}.`);
              if (isCurrent()) ctx.go(`#/outfits/${outfitId}`);
            }) }, "Use in outfit")))) : null))));
}
