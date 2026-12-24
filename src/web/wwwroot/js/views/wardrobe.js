import { get, post, qs } from "../api.js";
import { h, clear, garmentTile, emptyState, select, act, toast, cap, SLOT_LABELS, ALL_CATEGORIES, accessoryGroup, loading, plural, uuid } from "../ui.js";
import { addGarments, addDialog, isImage } from "../upload.js";
import * as sizes from "./sizes.js";
import * as recentlyDeleted from "./recently-deleted.js";

const TABS = [
  ["pieces", "Pieces", "#/wardrobe"],
  ["review", "To review", "#/review"],
  ["gaps", "Gaps", "#/gaps"],
  ["sizes", "Sizes", "#/sizes"],
  ["archived", "Archived", "#/archived"],
  ["deleted", "Deleted", "#/recently-deleted"],
];

export async function render(root, { tab, query, ctx, isCurrent }) {
  ctx.title(tab === "review" ? "To review" : tab === "gaps" ? "Gaps" : tab === "sizes" ? "Sizes" : tab === "deleted" ? "Recently deleted" : "Wardrobe");
  const drafts = await get("/api/garments?status=draft");

  // "Still here" means the same address rather than the same render, since a refresh redraws the page under an open dialog.
  const add = () => { const from = location.hash; return addFromPicker(ctx, () => location.hash === from); };
  const addButton = h("button", { class: "primary", type: "button", onclick: add }, "Add garment");
  const body = h("div");
  const tabs = h("nav", { class: "tabs", "aria-label": "Wardrobe sections" }, TABS.map(([key, label, href]) =>
    h("a", { href, "aria-current": key === tab ? "page" : null }, label,
      key === "review" && drafts.length ? h("span", { class: "count" }, drafts.length) : null)));
  clear(root,
    h("div", { class: "page-head" },
      h("div", null, h("h1", null, "Wardrobe")),
      addButton),
    tabs,
    body);
  // On a phone the later tabs sit past the edge, so bring the current one into view.
  const current = tabs.querySelector("[aria-current]");
  // The page may be drawn before it's attached, so measure on the next frame.
  if (current) requestAnimationFrame(() => {
    const over = current.getBoundingClientRect().right - tabs.getBoundingClientRect().right;
    if (over > 0) tabs.scrollLeft += over + 16;
  });

  if (tab === "gaps") return gaps(body, ctx);
  if (tab === "sizes") return sizes.render(body, ctx);
  if (tab === "review") return review(body, drafts, add);
  if (tab === "archived") return archived(body);
  if (tab === "deleted") return recentlyDeleted.render(body);
  // The dialog opens without a click, and its "Choose photos" button opens the file picker. A first visit draws
  // this page twice (the saved copy, then the api's answer), so the flag comes off the address once it's used.
  if (query.get("add") === "1") queueMicrotask(() => {
    if (!isCurrent() || !/[?&]add=1/.test(location.hash)) return;
    history.replaceState(history.state, "", "#/wardrobe");
    add();
  });
  return pieces(body, ctx, query, add, isCurrent);
}

// After an upload finishes, only move to the new garment if the person is still on the page that started it.
const afterUpload = (made, ctx, isCurrent) => {
  if (!isCurrent()) return;
  if (made.length === 1) ctx.go(`#/wardrobe/${made[0].id}`);
  else if (made.length > 1) ctx.go("#/review");
};

async function addFromPicker(ctx, isCurrent) {
  const choice = await addDialog();
  if (choice?.files) {
    afterUpload((await addGarments(choice.files)).filter(Boolean), ctx, isCurrent);
  } else if (choice?.garments && !choice.navigated) {
    const added = choice.garments.filter((g) => !g.duplicate);
    if (!isCurrent()) return;
    if (added.length === 1) ctx.go(`#/wardrobe/${added[0].id}`);
    else if (added.length) ctx.go("#/review");
  }
}

async function pieces(root, ctx, query, add, isCurrent) {
  let q = query.get("q") ?? "";
  let category = query.get("category") ?? "";
  const picked = new Map();
  const grid = h("div");
  const bar = h("div", { hidden: true, class: "compare-bar", role: "region", "aria-label": "Compare" });

  // Search and category changes can overlap; only the latest request draws.
  let seq = 0;
  const load = async () => {
    const mine = ++seq;
    clear(grid, loading());
    const items = await get(`/api/garments${qs({ q, category })}`);
    if (mine === seq) draw(items);
  };

  const draw = (items) => {
    if (!items.length) {
      clear(grid, q || category
        ? h("p", { class: "empty muted" }, "Nothing matches. Clear the search to see everything.")
        : emptyState("Your wardrobe is empty", "Photograph a garment on a plain surface, or drag photos here.",
          h("button", { class: "primary", type: "button", onclick: add }, "Add garment")));
      return;
    }
    // Accessories split by kind: ties, belts, sunglasses and so on each get a heading.
    const bySection = new Map();
    for (const g of items) {
      const title = g.slot === "accessory" ? accessoryGroup(g.category, g.name) : SLOT_LABELS[g.slot] ?? cap(g.slot);
      if (!bySection.has(title)) bySection.set(title, []);
      bySection.get(title).push(g);
    }
    const sections = q || category ? [[null, items]] : [...bySection.entries()];
    clear(grid, sections.map(([title, list]) => h("section", { class: "stack mb-6" },
      title ? h("h2", { class: "section-title" }, h("span", null, title)) : null,
      h("div", { class: "grid" }, list.map((g) => garmentTile(g, {
        selectable: true,
        selected: picked.has(g.id),
        onToggle: (x, on) => {
          if (on && picked.size >= 3) {
            toast("Compare up to three pieces at a time.", { error: true });
            draw(items);
            return;
          }
          if (on) picked.set(x.id, x); else picked.delete(x.id);
          drawBar();
          draw(items);
        },
      }))))));
  };

  const drawBar = () => {
    bar.hidden = picked.size === 0;
    clear(bar,
      h("span", null, picked.size === 1 ? "Select one or two more to compare" : `${picked.size} selected`),
      h("span", { class: "row" },
        h("button", { class: "quiet", type: "button", onclick: () => { picked.clear(); drawBar(); load(); } }, "Clear"),
        h("a", { class: "primary", href: `#/compare?ids=${[...picked.keys()].join(",")}`, "aria-disabled": picked.size < 2 ? "true" : null,
          onclick: (e) => { if (picked.size < 2) e.preventDefault(); } }, "Compare")));
  };

  let timer;
  const search = h("input", { type: "search", name: "q", value: q, placeholder: "Name, color, brand…", oninput: (e) => {
    clearTimeout(timer);
    timer = setTimeout(() => { q = e.target.value.trim(); load(); }, 250);
  } });
  const zone = h("div", { class: "dropzone" },
    h("div", { class: "toolbar" },
      h("label", { class: "field" }, h("span", null, "Search"), search),
      h("label", { class: "field" }, h("span", null, "Category"),
        select("category", [{ value: "", label: "All categories" }, ...ALL_CATEGORIES.map((c) => ({ value: c, label: cap(c) }))], category,
          { onchange: (e) => { category = e.target.value; load(); } })),
      h("p", { class: "hint full-row" }, "Drag photos anywhere on this page to add them.")),
    grid, bar);

  let depth = 0;
  zone.addEventListener("dragenter", (e) => { if ([...e.dataTransfer.types].includes("Files")) { depth++; zone.classList.add("dragging"); } });
  zone.addEventListener("dragleave", () => { if (--depth <= 0) { depth = 0; zone.classList.remove("dragging"); } });
  zone.addEventListener("dragover", (e) => { if ([...e.dataTransfer.types].includes("Files")) e.preventDefault(); });
  zone.addEventListener("drop", async (e) => {
    e.preventDefault();
    depth = 0;
    zone.classList.remove("dragging");
    const files = [...e.dataTransfer.files].filter(isImage);
    if (files.length) afterUpload((await addGarments(files)).filter(Boolean), ctx, isCurrent);
  });

  clear(root, zone);
  await load();
  return () => clearTimeout(timer);
}

async function review(root, drafts, add) {
  const [photos, redo] = await Promise.all([
    get("/api/garments?status=photos"),
    get("/api/garments/catalog/redo").catch(() => null),
  ]);
  const redoPanel = redo?.available && redo.outstanding ? h("section", { class: "subsection" },
    h("h2", { class: "subsection-title" }, "Catalog photos"),
    h("p", { class: "muted" }, `${plural(redo.outstanding, "piece")} ${redo.outstanding === 1 ? "has" : "have"} no new catalog photo yet. Each new photo waits here for you to approve; the current photo stays until you do.`),
    h("div", { class: "row" }, h("button", { class: "secondary", type: "button", onclick: act(async () => {
      const result = await post("/api/garments/catalog/redo", { requestId: uuid() });
      toast(result.queued ? `Making ${plural(result.queued, "catalog photo")}.${result.remaining ? ` ${result.remaining} more after this month's allowance resets or the queue clears.` : ""}` : result.note);
      review(root, drafts, add);
    }) }, "Redo catalog photos"))) : null;
  if (!drafts.length && !photos.length) {
    clear(root, emptyState("Nothing to review", "New garments wait here until you approve their photo and labels.",
      h("button", { class: "primary", type: "button", onclick: add }, "Add garment")), redoPanel);
    return;
  }
  clear(root,
    drafts.length ? h("p", { class: "lead mb-5" }, `${plural(drafts.length, "garment")} waiting.`) : null,
    drafts.length ? h("div", { class: "grid" }, drafts.map((g) => garmentTile(withDraft(g), { badge: g.needsAnswer ? "Question" : false }))) : null,
    photos.length ? h("section", { class: "subsection" },
      h("h2", { class: "subsection-title" }, "New catalog photos"),
      h("div", { class: "grid" }, photos.map((g) => garmentTile(withDraft(g), { badge: g.draftThumbnail ? "New photo" : g.processing === "failed" ? "Didn't work" : "Making photo" })))) : null,
    redoPanel);
}

// A tile in the review queue shows the draft waiting for a decision, not the photo it would replace.
const withDraft = (g) => (g.draftThumbnail ? { ...g, thumbnail: g.draftThumbnail } : g);

async function archived(root) {
  const items = await get("/api/garments?status=archived");
  if (!items.length) {
    clear(root, h("p", { class: "empty muted" }, "Nothing archived."));
    return;
  }
  clear(root, h("div", { class: "grid" }, items.map((g) => h("div", { class: "stack" },
    garmentTile(g),
    h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
      await post(`/api/garments/${g.id}/restore`);
      toast(`${g.name || "Garment"} is back in your wardrobe.`);
      archived(root);
    }) }, "Restore")))));
}

async function gaps(root, ctx) {
  const [data, occasions] = await Promise.all([get("/api/gaps"), ctx.loadOccasions()]);
  const label = (k) => occasions.find((o) => o.key === k)?.label ?? k;
  const list = data.gaps ?? [];
  if (!list.length) {
    clear(root, emptyState("No gaps right now", "Your wardrobe covers the occasions you dress for."));
    return;
  }
  const byOccasion = new Map();
  for (const g of list) {
    if (!byOccasion.has(g.occasion)) byOccasion.set(g.occasion, []);
    byOccasion.get(g.occasion).push(g);
  }
  clear(root,
    h("p", { class: "lead mb-5" }, "Pieces that would complete outfits you want."),
    [...byOccasion.entries()].map(([occ, items]) => h("section", { class: "panel" },
      h("h2", null, label(occ)),
      h("ul", { class: "list" }, items.map((g) => {
        const decide = (decision, text) => h("button", { class: decision === "keep-looking" ? "secondary small-btn" : "quiet small-btn", type: "button",
          onclick: act(async () => {
            await post("/api/gaps/decide", { key: g.key, decision });
            if (decision === "own-it") toast("Add it to your wardrobe so outfits can use it.");
            gaps(root, ctx);
          }) }, text);
        return h("li", null,
          h("div", null, h("strong", null, g.title), h("div", { class: "small muted" }, g.detail)),
          h("div", { class: "row" }, decide("own-it", "Already own it"), decide("keep-looking", "Keep looking"), decide("skip", "Skip")));
      })))));
}

export async function browse(selectedId) {
  const items = await get("/api/garments?status=all");
  return h("div", { class: "grid" }, items.filter((g) => g.status !== "archived").map((g) => {
    const tile = garmentTile(g);
    if (g.id === selectedId) {
      tile.classList.add("selected");
      tile.querySelector("a").setAttribute("aria-current", "page");
    }
    return tile;
  }));
}
