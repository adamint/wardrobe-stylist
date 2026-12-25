import { get, post, patch, del, qs } from "../api.js";
import { sharedWithYou } from "./shared.js";
import { h, clear, frame, act, toast, emptyState, lookCard, stars, confirmAction, icon, weatherRow, cap, shortDate, monthYear, shortWeekday, SLOT_LABELS, SLOTS } from "../ui.js";
import { mockupUrl } from "../mockup.js";
import { seeOnMeButton } from "../see-on-me.js";

const TABS = [
  ["saved", "Saved", "#/outfits"],
  ["ideas", "Ideas", "#/ideas"],
  ["discover", "Never tried", "#/discover"],
  ["worn", "Worn", "#/worn"],
];

export async function render(root, { tab, query, ctx, isCurrent }) {
  ctx.title(tab === "worn" ? "Wear history" : tab === "discover" ? "Pairs you've never tried" : tab === "ideas" ? "Outfit ideas" : "Outfits");
  const body = h("div");
  clear(root,
    tab === "compare"
      ? h("div", { class: "page-head" }, h("div", null, h("h1", null, "Compare outfits")))
      : h("div", { class: "page-head" },
        h("div", null, h("h1", null, "Outfits")),
        h("a", { class: "primary", href: "#/designer" }, "New outfit")),
    tab === "compare" ? null : h("nav", { class: "tabs", "aria-label": "Outfit sections" }, TABS.map(([key, label, href]) =>
      h("a", { href, "aria-current": key === tab ? "page" : null }, label))),
    body);
  if (tab === "discover") return discover(body);
  if (tab === "ideas") return ideas(body, isCurrent);
  if (tab === "worn") return worn(body);
  if (tab === "compare") return compareLooks(body, query, ctx);
  return saved(body, query);
}

const occasionLabel = (o) => (o ? cap(o.replace(/-/g, " ")) : "Any occasion");

async function saved(root, query) {
  let favorites = query.get("favorites") === "1";
  const picked = new Set();
  const list = h("div");
  const bar = h("div", { class: "compare-bar", hidden: true });
  const sharedBox = h("div");

  // Toggling the filter quickly can overlap requests; only the latest one draws.
  let seq = 0;
  const load = async () => {
    const mine = ++seq;
    const outfits = await get(`/api/outfits${qs({ favorites: favorites ? "true" : "" })}`);
    if (mine !== seq) return;
    if (!outfits.length) {
      clear(list, favorites
        ? h("p", { class: "empty muted" }, "No favorites yet. Tap the star on a look to keep it here.")
        : emptyState("No saved outfits", "Build a look in the designer, or save one from Today or the stylist.", h("a", { class: "primary", href: "#/designer" }, "New outfit")));
      return;
    }
    clear(list, h("div", { class: "cards" }, outfits.map((o) => card(o))));
  };

  const card = (o) => {
    const fav = h("button", { class: "icon-btn fav", type: "button", "aria-pressed": String(o.favorite), "aria-label": o.favorite ? `Remove ${o.name} from favorites` : `Add ${o.name} to favorites`,
      onclick: act(async () => {
        const res = await patch(`/api/outfits/${o.id}`, { favorite: !o.favorite, expectedVersion: o.version });
        Object.assign(o, res.outfit);
        fav.setAttribute("aria-pressed", String(o.favorite));
        fav.setAttribute("aria-label", o.favorite ? `Remove ${o.name} from favorites` : `Add ${o.name} to favorites`);
      }) }, icon("star"));
    const pick = h("label", { class: "check small card-check" },
      h("input", { type: "checkbox", checked: picked.has(o.id), onchange: (e) => {
        if (e.target.checked) {
          if (picked.size >= 2) { e.target.checked = false; toast("Compare two outfits at a time.", { error: true }); return; }
          picked.add(o.id);
        } else picked.delete(o.id);
        drawBar();
      } }), h("span", null, "Compare"));
    const sorted = [...o.items].sort((a, b) => SLOTS.indexOf(a.slot) - SLOTS.indexOf(b.slot));
    const items = sorted.slice(0, 3);
    const collage = h("div", { class: "collage" }, items.map((i) => frame(i.image, i.name)), Array.from({ length: 3 - items.length }, () => h("div", { class: "frame" })));
    // The look laid out leads; the three-photo collage stands in when it can't be drawn.
    const visual = sorted.length > 1
      ? h("div", { class: "card-mockup" }, h("img", { src: mockupUrl(sorted), alt: "", loading: "lazy", decoding: "async", onerror: () => visual.replaceWith(collage) }))
      : collage;
    return h("article", { class: "outfit-card" },
      fav,
      h("a", { href: `#/outfits/${o.id}`, class: "plain-link" },
        visual,
        h("div", { class: "body" },
          o.occasion ? h("span", { class: "eyebrow" }, occasionLabel(o.occasion)) : null,
          h("h3", null, o.name),
          h("span", { class: "small muted", title: o.wornCount ? `Worn ${o.wornCount} ${o.wornCount === 1 ? "time" : "times"}` : null },
            !o.wornCount ? "Not worn yet" : o.lastWorn ? `Last worn ${shortDate(o.lastWorn)}` : `Worn ${o.wornCount}×`),
          o.items.some((i) => i.archived) ? h("span", { class: "small status-text warn" }, "Includes an archived piece") : null,
          o.deletedPieces ? h("span", { class: "small muted" }, o.deletedPieces === 1 ? "1 piece is in Recently deleted" : `${o.deletedPieces} pieces are in Recently deleted`) : null)),
      pick);
  };

  const drawBar = () => {
    bar.hidden = picked.size === 0;
    clear(bar, h("span", null, picked.size === 1 ? "Pick one more outfit" : "Two outfits selected"),
      h("a", { class: "primary", href: `#/outfits/compare?a=${[...picked][0]}&b=${[...picked][1] ?? ""}`, "aria-disabled": picked.size < 2 ? "true" : null,
        onclick: (e) => { if (picked.size < 2) e.preventDefault(); } }, "Compare"));
  };

  clear(root,
    h("label", { class: "check mb-4" },
      h("input", { type: "checkbox", checked: favorites, onchange: (e) => {
        favorites = e.target.checked;
        load().catch((err) => toast(err.message || "Something went wrong.", { error: true }));
      } }),
      h("span", null, "Favorites only")),
    sharedBox, list, bar);
  await load();
  get("/api/shared").then((shared) => clear(sharedBox, sharedWithYou(shared, { type: "outfit", title: "Outfits shared with you" }))).catch(() => {});
}

// One look per everyday category, dressed for today's weather.
async function ideas(root, isCurrent) {
  const data = await get("/api/outfits/ideas");
  const seeds = new Map();
  const section = (idea) => {
    const box = h("section", { class: "idea" });
    const draw = (i) => {
      const designer = i.look ? `#/designer${qs({ items: i.look.pieces.map((p) => p.garmentId).join(","), occasion: i.occasion })}` : null;
      clear(box, i.look && i.look.pieces.length
        ? lookCard(i.look, {
          title: i.label,
          showReasons: false,
          actions: [
            h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
              const res = await post("/api/outfits", {
                name: `${i.label} look`, occasion: i.occasion, source: "generated",
                items: i.look.pieces.map((p, order) => ({ garmentId: p.garmentId, slot: p.slot, locked: false, order })),
              });
              toast("Saved to your outfits.");
              if (isCurrent()) location.hash = `#/outfits/${res.outfit.id}`;
            }) }, "Save"),
            seeOnMeButton(i.look.pieces),
            h("button", { class: "icon-btn", type: "button", "aria-label": "Another look", title: "Another look", onclick: act(async () => {
              const seed = (seeds.get(i.occasion) ?? 0) + 1;
              seeds.set(i.occasion, seed);
              const next = await get(`/api/outfits/ideas${qs({ seed, occasions: i.occasion })}`);
              draw(next.ideas[0]);
            }) }, icon("refresh")),
            h("a", { class: "icon-btn", href: designer, "aria-label": "Open in designer", title: "Open in designer" }, icon("designer")),
          ],
        })
        : h("div", { class: "look-card" }, h("h3", null, i.label),
          h("p", { class: "muted" }, i.look?.missingItems?.length
            ? `Nothing in your wardrobe suits this yet. You'd need ${i.look.missingItems.join(", ").toLowerCase()}.`
            : "Nothing in your wardrobe suits this yet.")));
    };
    draw(idea);
    return box;
  };
  clear(root,
    data.weather ? weatherRow(data.weather) : null,
    h("div", { class: "cards" }, data.ideas.map(section)));
}

async function discover(root) {
  const items = await get("/api/discover");
  if (!items.length) {
    clear(root, emptyState("Nothing new yet", "Log a few outfits as worn to see pairings you haven't tried."));
    return;
  }
  clear(root, h("div", { class: "cards" }, items.map((s) => lookCard(s.look, {
    title: s.reason,
    actions: [
      h("a", { class: "secondary small-btn", href: `#/designer${qs({ items: s.look.pieces.map((p) => p.garmentId).join(",") })}` }, "Open in designer"),
      seeOnMeButton(s.look.pieces),
      h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
        await post("/api/discover/dismiss", { key: s.look.key });
        toast("Cloakroom won't suggest it again.");
        discover(root);
      }) }, "Not for me"),
    ],
  }))));
}

async function worn(root) {
  const history = await get("/api/wear");
  if (!history.length) {
    clear(root, emptyState("Nothing logged yet", "Mark a look as worn from Today or the designer."));
    return;
  }
  const months = new Map();
  for (const w of history) {
    const key = w.date.slice(0, 7);
    if (!months.has(key)) months.set(key, []);
    months.get(key).push(w);
  }
  clear(root, [...months.entries()].map(([key, entries]) => h("section", { class: "month" },
    h("h2", { class: "section-title" }, h("span", null, monthYear(`${key}-01`))),
    h("ul", { class: "wear" }, entries.map((w) => {
      const d = new Date(`${w.date}T12:00:00`);
      return h("li", null,
        h("div", { class: "wear-date" }, d.getDate(), h("small", null, shortWeekday(d))),
        h("div", null,
          w.outfitId ? h("a", { class: "tap-link", href: `#/outfits/${w.outfitId}` }, w.outfitName || "Outfit") : h("span", null, w.outfitName || "Outfit"),
          h("div", { class: "thumbs" }, w.items.map((i) => h("div", { title: i.removed ? `${i.name} (removed)` : i.name }, frame(i.image, i.name, { empty: "" }))))),
        h("div", { class: "row justify-end" },
          stars(w.rating, (r) => patch(`/api/wear/${w.id}`, { rating: r }), `How did ${w.outfitName || "it"} feel?`),
          h("button", { class: "icon-btn", type: "button", "aria-label": `Remove ${shortDate(w.date)} from history`, onclick: act(async () => {
            if (!(await confirmAction("Remove this entry?", "It's removed from your wear history and suggestions."))) return;
            await del(`/api/wear/${w.id}`);
            worn(root);
          }) }, icon("trash"))));
    })))));
}

async function compareLooks(root, query, ctx) {
  ctx.title("Compare outfits");
  const a = query.get("a");
  const b = query.get("b");
  let slot = query.get("slot") ?? "";
  let seq = 0;
  const draw = async () => {
    const mine = ++seq;
    const data = await get(`/api/outfits/compare${qs({ a, b, slot })}`);
    if (mine !== seq) return;
    // A slot can hold several pieces, like a belt and a watch, so each cell lists all of them.
    const pieces = (o, s) => o.items.filter((i) => i.slot === s);
    const rows = data.slots.filter((s) => !slot || s.slot === slot);
    clear(root,
      h("a", { class: "back", href: "#/outfits" }, "← Outfits"),
      h("div", { class: "row mt-2 mb-4", role: "group", "aria-label": "Focus on" },
        h("span", { class: "label", "aria-hidden": "true" }, "Focus on"),
        h("button", { class: slot ? "quiet small-btn" : "secondary small-btn", type: "button", "aria-pressed": String(!slot), onclick: () => { slot = ""; redraw(); } }, "Whole outfit"),
        data.slots.filter((s) => !s.same).map((s) => h("button", { class: slot === s.slot ? "secondary small-btn" : "quiet small-btn", type: "button", "aria-pressed": String(slot === s.slot), onclick: () => { slot = s.slot; redraw(); } }, SLOT_LABELS[s.slot] ?? s.slot))),
      h("div", { class: "scroll-x" }, h("table", { class: "compare" },
        h("thead", null, h("tr", null, h("td", null), [data.left, data.right].map((o) => h("th", { scope: "col" },
          h("a", { class: "tile-name", href: `#/outfits/${o.id}` }, o.name),
          h("div", { class: "small muted" }, occasionLabel(o.occasion)))))),
        h("tbody", null, rows.map((s) => h("tr", { class: s.same ? null : "differs" },
          h("th", { scope: "row" }, SLOT_LABELS[s.slot] ?? s.slot, s.same ? h("div", { class: "small muted" }, "Same") : null),
          [data.left, data.right].map((o) => {
            const list = pieces(o, s.slot);
            return h("td", null, list.length ? h("div", { class: "stack" }, list.map((p) => h("a", { href: `#/wardrobe/${p.garmentId}`, class: "plain-link gap-2" }, frame(p.image, p.name), h("span", { class: "small" }, p.name)))) : h("span", { class: "muted" }, "—"));
          })))))));
  };
  const redraw = () => draw().catch((e) => toast(e.message || "Something went wrong.", { error: true }));
  await draw();
}
