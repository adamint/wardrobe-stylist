import { get, post, patch, del, qs } from "../api.js";
import { h, clear, act, toast, field, select, confirmAction, cap, SLOT_LABELS, ALL_CATEGORIES } from "../ui.js";
import { LIMITS, checkFields, showFieldError, clearOnInput } from "../validation.js";

const CONFIDENCE = {
  high: "Confident. Several pieces from this brand fit you in this size.",
  medium: "Fairly confident, from what's fit you before.",
  low: "A starting point. It comes from other brands or a size that didn't fit, so check the size chart.",
  none: "",
};

// Sizes that fit, sizes that didn't, and a check for something you're about to buy.
export async function render(body, ctx) {
  let data = await get("/api/sizes");
  const brands = [...new Set(data.groups.flatMap((g) => [...g.good, ...g.poor].map((i) => i.brand).filter(Boolean)))].sort();
  const brandList = h("datalist", { id: "size-brands" }, brands.map((b) => h("option", { value: b })));

  const result = h("div", { "aria-live": "polite" });
  const category = select("category", [{ value: "", label: "Choose one" }, ...ALL_CATEGORIES.map((c) => ({ value: c, label: cap(c) }))], "", { required: true });
  const brand = h("input", { type: "text", name: "brand", list: "size-brands", placeholder: "Optional", autocomplete: "off", maxlength: 100 });
  category.addEventListener("change", () => showFieldError(category, null));
  const check = h("form", { class: "stack", onsubmit: act(async () => {
    if (!checkFields([[category, category.value ? null : "Choose what kind of piece you're buying."]])) return;
    const advice = await get(`/api/sizes/advice${qs({ category: category.value, brand: brand.value.trim() || undefined })}`);
    clear(result, adviceView(advice));
  }) },
    h("div", { class: "form-grid" }, field("What are you buying?", category), field("Brand", brand)),
    h("div", null, h("button", { class: "secondary", type: "submit" }, "Check my size")));

  const lists = h("div");
  const measures = h("div");
  const draw = () => {
    clear(lists,
      data.groups.length ? data.groups.map((g) => h("section", { class: "day" },
        h("h3", null, SLOT_LABELS[g.slot] ?? cap(g.slot)),
        g.good.length ? h("ul", { class: "size-list", "aria-label": `${SLOT_LABELS[g.slot] ?? g.slot} that fit well` }, g.good.map(row)) : null,
        g.poor.length ? [h("h4", { class: "label-title" }, "Didn't fit"), h("ul", { class: "size-list" }, g.poor.map(row))] : null))
        : h("p", { class: "muted" }, "No verified sizes yet. On a garment's page, set its size and mark how it fits, or add a size you know below."),
      data.unrated?.length ? h("section", { class: "day" },
        h("h3", null, "Fit not marked yet"),
        h("p", { class: "small muted" }, "Mark how these fit on their pages and they count toward size advice."),
        h("ul", { class: "size-list" }, data.unrated.map(pieceRow))) : null,
      data.missing?.count ? h("section", { class: "day" },
        h("h3", null, "Missing sizes"),
        h("p", { class: "small muted" }, data.missing.count === 1 ? "1 piece has no size yet." : `${data.missing.count} pieces have no size yet.`,
          data.missing.count > data.missing.items.length ? ` Showing ${data.missing.items.length}.` : ""),
        h("ul", { class: "size-list" }, data.missing.items.map(pieceRow))) : null);
  };
  const pieceRow = (i) => h("li", null,
    h("div", null,
      h("a", { href: `#/wardrobe/${i.garmentId}` }, i.name || cap(i.category)),
      h("div", { class: "small muted" }, [i.brand, cap(i.category)].filter(Boolean).join(" · "))),
    h("span", { class: "size" }, i.size ?? ""),
    h("span"));
  const row = (i) => h("li", null,
    h("div", null,
      i.link ? h("a", { href: `#/wardrobe/${i.garmentId}` }, i.name) : h("span", null, i.name),
      h("div", { class: "small muted" }, [i.brand, i.source === "garment" ? cap(i.category) : null, i.fit === "small" ? "too small" : i.fit === "large" ? "too big" : null, i.notes].filter(Boolean).join(" · "))),
    h("span", { class: "size" }, i.size),
    i.entryId ? h("button", { class: "icon-btn", type: "button", "aria-label": `Delete ${i.name} ${i.size}`, onclick: act(async () => {
      if (!(await confirmAction("Delete this size?", `${i.name} in ${i.size} is removed from your sizes.`))) return;
      await del(`/api/sizes/${i.entryId}`);
      data = await get("/api/sizes");
      draw();
    }) }, "×") : h("span"));

  const addForm = () => {
    const c = select("category", [{ value: "", label: "Choose one" }, ...ALL_CATEGORIES.map((x) => ({ value: x, label: cap(x) }))], "");
    const b = h("input", { type: "text", list: "size-brands", autocomplete: "off", maxlength: 100 });
    const s = h("input", { type: "text", placeholder: "e.g. M, 32/32, 10.5", maxlength: LIMITS.size });
    const f = select("fit", [{ value: "good", label: "Fits well" }, { value: "small", label: "Too small" }, { value: "large", label: "Too big" }], "good");
    const n = h("input", { type: "text", placeholder: "Optional", maxlength: 500 });
    clearOnInput(s);
    c.addEventListener("change", () => showFieldError(c, null));
    return h("form", { class: "stack", onsubmit: act(async (e) => {
      if (!checkFields([[c, c.value ? null : "Choose the kind of piece."], [s, s.value.trim() ? null : "Enter the size."]])) return;
      await post("/api/sizes", { category: c.value, brand: b.value.trim() || undefined, size: s.value.trim(), fit: f.value, notes: n.value.trim() || undefined });
      e.target.reset();
      data = await get("/api/sizes");
      draw();
      toast("Size saved.");
    }) },
      h("div", { class: "form-grid" }, field("Kind of piece", c), field("Brand", b), field("Size", s), field("Fit", f), field("Notes", n)),
      h("div", null, h("button", { class: "secondary", type: "submit" }, "Add size")));
  };

  const PLACEHOLDERS = { height: "e.g. 5 ft 7 in", weight: "e.g. 150 lb", "shoe size": "e.g. US 10", head: "e.g. 22.5 in", wrist: "e.g. 7 in" };
  const drawMeasures = () => {
    const current = Object.fromEntries((data.measurements ?? []).map((m) => [m.name, m.value]));
    const inputs = data.measurementNames.map((name) => [name, h("input", { type: "text", value: current[name] ?? "", placeholder: PLACEHOLDERS[name] ?? "e.g. 32 in" })]);
    clear(measures, h("form", { class: "stack", onsubmit: act(async () => {
      const measurements = inputs.map(([name, input]) => ({ name, value: input.value.trim() })).filter((m) => m.value);
      await patch("/api/profile", { measurements });
      data = await get("/api/sizes");
      toast("Measurements saved.");
    }) },
      h("div", { class: "measure-grid" }, inputs.map(([name, input]) => field(cap(name), input))),
      h("div", null, h("button", { class: "secondary", type: "submit" }, "Save measurements"))));
  };

  draw();
  drawMeasures();
  clear(body,
    brandList,
    h("section", { class: "panel", "aria-labelledby": "check-h" },
      h("h2", { id: "check-h" }, "Buying something new?"),
      h("p", { class: "muted" }, "Cloakroom suggests a size from pieces that fit you well, starting with the same brand."),
      check, result),
    h("section", { class: "section-break", "aria-labelledby": "sizes-h" },
      h("h2", { id: "sizes-h", class: "section-title" }, h("span", null, "Your sizes")),
      lists),
    h("section", { class: "panel section-break", "aria-labelledby": "add-h" },
      h("h2", { id: "add-h" }, "Add a size you know"),
      h("p", { class: "muted" }, "For pieces that aren't in your wardrobe, like jeans you gave away."),
      addForm()),
    h("section", { class: "panel section-break", "aria-labelledby": "measure-h" },
      h("h2", { id: "measure-h" }, "Measurements"),
      h("p", { class: "muted" }, "Shown next to size advice, to compare with a brand's size chart. Try-on previews use your height and weight to draw you at your size."),
      measures));
}

export function adviceView(a) {
  return h("div", { class: "size-advice" },
    h("p", { class: "eyebrow" }, [a.brand, cap(a.category)].filter(Boolean).join(" · ")),
    a.suggestion ? h("p", { class: "size-value" }, a.suggestion) : h("p", { class: "size-value" }, "No verified size yet"),
    CONFIDENCE[a.confidence] ? h("p", { class: "small" }, CONFIDENCE[a.confidence]) : null,
    a.reasons?.length ? h("ul", { class: "small" }, a.reasons.map((r) => h("li", null, r))) : null,
    a.measurements?.length ? h("p", { class: "small muted" }, "Your measurements: ", a.measurements.map((m) => `${m.name} ${m.value}`).join(", ")) : null,
    a.evidence?.length ? h("p", { class: "small muted" }, "Based on ", a.evidence.map((e, i) => [i ? ", " : "", e.link ? h("a", { href: `#/wardrobe/${e.garmentId}` }, e.name) : e.name, ` (${e.size})`])) : null);
}
