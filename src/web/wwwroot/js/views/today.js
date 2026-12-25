import { get, post, qs } from "../api.js";
import { h, clear, frame, emptyState, act, toast, longDate, SLOT_LABELS, loading, cap, icon, weatherRow, lookMockup } from "../ui.js";
import { seeOnMeButton } from "../see-on-me.js";
import { addGarments, pickFiles } from "../upload.js";
import { sharedWithYou } from "./shared.js";

const ORDER = ["outerwear", "layer", "top", "dress", "suit", "bottom", "swim", "shoes", "accessory", "bag"];

export async function render(root, { query, ctx, isCurrent }) {
  ctx.title("Today");
  const occasions = await ctx.loadOccasions();
  let occasion = query.get("occasion") ?? "";
  let seed = 0;
  let data = await get(`/api/today${qs({ occasion })}`);
  occasion = data.occasion;
  // The occasion picker and "Another look" can overlap; only the latest request is shown, so the look always
  // matches the occasion on screen. `requested` is the occasion last asked for, which runs ahead of `occasion`
  // (the one shown) while a change is loading, so "Another look" asks for the new occasion too.
  let requested = occasion;
  let seq = 0;
  const fetchLook = async (wanted, nextSeed, status) => {
    const mine = ++seq;
    requested = wanted;
    try {
      const next = await get(`/api/today${qs({ occasion: wanted, seed: nextSeed || undefined })}`);
      if (mine !== seq || !isCurrent()) return false;
      data = next;
      occasion = requested = data.occasion;
      seed = nextSeed;
      draw();
      return true;
    } catch (e) {
      if (mine !== seq) return false;
      requested = occasion;
      clear(status);
      const picker = root.querySelector("#occasion");
      if (picker) {
        picker.value = occasion;
        picker.dispatchEvent(new Event("input"));
      }
      toast(e.message || "Something went wrong.", { error: true });
      return false;
    }
  };

  const draw = () => {
    if (data.wardrobeSize === 0) {
      clear(root, emptyState("Start your wardrobe",
        "Add a few garments and Cloakroom will suggest an outfit for today's weather and plans.",
        h("button", { class: "primary", type: "button", onclick: async () => {
          const files = await pickFiles();
          if (files.length) await addGarments(files, { onDone: (r) => { if (isCurrent()) ctx.go(`#/wardrobe/${r.id}`); } });
        } }, "Add garment")));
      return;
    }

    const look = data.look;
    const pieces = [...(look?.pieces ?? [])].sort((a, b) => ORDER.indexOf(a.slot) - ORDER.indexOf(b.slot));
    // A reason shared by several pieces says nothing about any one of them.
    const reasonCount = new Map();
    for (const p of pieces) if (p.reason) reasonCount.set(p.reason, (reasonCount.get(p.reason) ?? 0) + 1);
    const notable = pieces.filter((p) => p.reason && reasonCount.get(p.reason) === 1);
    const w = data.weather;
    const status = h("p", { class: "status-text", role: "status" });
    const rating = h("div");

    // Saving the look and logging the wear are two requests. A retry after the second fails reuses the outfit the
    // first one made instead of saving it again, and the wear goes on the server's date for "today".
    let savedId = null;
    const wear = h("button", { class: "primary", type: "button", disabled: !pieces.length, onclick: act(async () => {
      savedId ??= (await post("/api/outfits", {
        name: `${data.occasionLabel}, ${longDate(data.date)}`,
        occasion,
        source: "today",
        items: pieces.map((p) => ({ garmentId: p.garmentId, slot: p.slot })),
      })).outfit.id;
      await post(`/api/outfits/${savedId}/wore`, { date: data.date });
      wear.replaceWith(h("a", { class: "secondary", href: `#/outfits/${savedId}` }, "Logged for today"));
      toast("Saved to Outfits.");
    }) }, "Wear this today");

    clear(root,
      h("section", { "aria-labelledby": "today-title" },
        h("div", { class: "today-head" },
          h("div", { class: "today-title" },
            h("p", { class: "eyebrow" }, longDate(data.date)),
            // The occasion is the page title and the control that changes it, so the day reads "Work", not "Work …
            // Dressing for Work". The select sits invisibly over the title text, so the native picker still opens.
            h("h1", { id: "today-title", tabindex: "-1" }, occasionPicker(occasions, requested, (value) => {
              clear(status, loading("Finding a look…"));
              fetchLook(value, 0, status);
            })),
            weatherRow(w),
            !w.isForecast && w.assumption ? h("p", { class: "small muted" }, w.assumption) : null),
          h("div", { class: "today-actions" },
            pieces.length ? wear : null,
            pieces.length ? seeOnMeButton(pieces, { cls: "secondary" }) : null,
            h("button", { class: "icon-btn", type: "button", "aria-label": "Another look", title: "Another look", onclick: act(async () => {
              if (await fetchLook(requested, requested === occasion ? seed + 1 : 1, status)) root.querySelector("#today-title")?.focus();
            }) }, icon("refresh")),
            pieces.length ? h("a", { class: "icon-btn", href: `#/designer${qs({ items: pieces.map((p) => p.garmentId).join(","), occasion })}`, "aria-label": "Open in designer", title: "Open in designer" }, icon("designer")) : null),
          status),

        pieces.length
          ? h("div", { class: "plate today-look" },
            lookMockup(pieces, { cls: "hero-mockup" }),
            h("div", { class: "look hero" }, pieces.map((p) => h("a", { class: "piece", href: `#/wardrobe/${p.garmentId}` },
              frame(p.image, p.name),
              h("span", { class: "eyebrow" }, p.slot === "accessory" && p.category ? cap(p.category) : SLOT_LABELS[p.slot] ?? p.slot),
              h("span", { class: "piece-name" }, p.name)))))
          : h("p", { class: "notice" }, look?.missingItems?.length
            ? `Nothing in your wardrobe is made for ${data.occasionLabel.toLowerCase()} yet.`
            : "Nothing in your wardrobe fits this occasion yet. Try another occasion or add pieces."),

        h("div", { class: "lower-band" },
          h("section", { class: "next-actions", "aria-labelledby": "next-title" },
            h("h2", { id: "next-title" }, "Up next"),
            h("ul", null,
              look?.missingItems?.length ? h("li", null, h("a", { href: "#/wardrobe?add=1" },
                h("span", null, `Not in your wardrobe yet: ${look.missingItems.join(", ").toLowerCase()}. Add any you own`),
                h("span", { "aria-hidden": "true" }, "→"))) : null,
              !look?.missingItems?.length && look?.missingSlots?.length ? h("li", null, h("a", { href: "#/gaps" },
                h("span", null, `Missing ${look.missingSlots.map((s) => (SLOT_LABELS[s] ?? s).toLowerCase()).join(" and ")} for ${data.occasionLabel.toLowerCase()}`),
                h("span", { "aria-hidden": "true" }, "→"))) : null,
              (data.actions ?? []).map((a) => h("li", null, h("a", { href: a.link }, h("span", null, a.text), h("span", { "aria-hidden": "true" }, "→")))),
              pieces.length ? h("li", null, h("button", { type: "button", onclick: act(async () => {
                const r = await post("/api/rate", { garmentIds: pieces.map((p) => p.garmentId), occasion });
                clear(rating, h("div", { class: "rating-card stack" },
                  h("p", null, h("span", { class: "score" }, r.score), h("span", { class: "muted" }, " / 10")),
                  h("p", null, h("strong", null, r.summary)),
                  h("ul", { class: "stack small" }, r.observations.map((o) => h("li", null, o)))));
              }) }, h("span", null, "Rate this look"), h("span", { "aria-hidden": "true" }, "→"))) : null),
            rating),
          notable.length || look?.notes?.length ? h("section", { class: "notes", "aria-labelledby": "notes-title" },
            h("h2", { id: "notes-title" }, "Outfit notes"),
            notable.length ? h("dl", null, notable.map((p) => h("div", null, h("dt", null, p.name), h("dd", null, p.reason)))) : null,
            look?.notes?.length ? h("p", { class: "small muted" }, look.notes.join(" ")) : null) : null)));
  };

  draw();
  sharedWithYouOnToday(root, isCurrent);
}

// The occasion as a heading-sized select: the chosen label and a chevron show, the native select takes the tap.
function occasionPicker(occasions, value, onPick) {
  const label = (key) => occasions.find((o) => o.key === key)?.label ?? key;
  const text = h("span", { class: "title-text", "aria-hidden": "true" }, label(value));
  const select = h("select", {
    id: "occasion",
    name: "occasion",
    "aria-label": "Dressing for",
    value,
    oninput: (e) => { text.textContent = label(e.target.value); },
    onchange: (e) => onPick(e.target.value),
  },
  h("optgroup", { label: "Everyday" }, occasions.filter((o) => !o.activity).map((o) => h("option", { value: o.key }, o.label))),
  h("optgroup", { label: "Activities" }, occasions.filter((o) => o.activity).map((o) => h("option", { value: o.key }, o.label))));
  return h("span", { class: "title-pick" }, text, icon("chevron"), select);
}

// Things the family shared with this person, under the day's look. It's loaded once and kept across redraws.
// It stays hidden when nothing's shared or the list can't be loaded.
function sharedWithYouOnToday(root, isCurrent) {
  const box = h("div", { class: "today-shared" });
  const place = () => { if (isCurrent() && !box.isConnected) root.append(box); };
  get("/api/shared").then((list) => {
    const strip = sharedWithYou(list);
    if (!strip) return;
    clear(box, strip);
    place();
  }).catch(() => {});
  const observer = new MutationObserver(() => { if (box.firstChild) place(); });
  observer.observe(root, { childList: true });
  addEventListener("hashchange", () => observer.disconnect(), { once: true });
}
