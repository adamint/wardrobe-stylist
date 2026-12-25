import { get, post, patch, del } from "../api.js";
import {
  h, clear, frame, act, toast, dialog, confirmAction, select, icon, lookCard, field, todayIso, slotFor, cap,
  SLOTS, SLOT_LABELS, emptyState, accessoryKind, MAX_ACCESSORIES, saveLatest, serialized, lookMockup,
} from "../ui.js";
import { mockupUrl } from "../mockup.js";
import { seeOnMeButton } from "../see-on-me.js";

// Blazers and suit jackets never go over a suit, which has its own jacket. Mirrors StyleEngine.IsTailoredJacket.
const isTailoredJacket = (g) => (g?.slot ?? slotFor(g?.category)) === "outerwear"
  && /blazer|suit jacket|sports? (coat|jacket)|tuxedo jacket|dinner jacket/.test(`${g.category ?? ""} ${g.name ?? ""}`.toLowerCase());

export async function render(root, { params: [outfitId], query, ctx, isCurrent, setLeaveGuard }) {
  const [occasions, wardrobe] = await Promise.all([ctx.loadOccasions(), get("/api/garments")]);
  const byId = new Map(wardrobe.map((g) => [g.id, g]));
  // `items` holds one piece per slot; accessories are a list because a look can wear a belt, a watch and a tie at once.
  const state = { id: null, name: "", occasion: query.get("occasion") ?? "casual", favorite: false, notes: "", version: null, items: new Map(), accessories: [] };
  let selected = "top";
  // The accessory the picker and similar strip work on. Null while adding a new one.
  let selectedAccessory = null;
  let dirty = false;
  let alternatives = null;
  let rating = null;
  let pinNotice = null;

  const allItems = () => [
    ...[...state.items.entries()].sort((a, b) => SLOTS.indexOf(a[0]) - SLOTS.indexOf(b[0])).map(([slot, i]) => ({ ...i, slot })),
    ...state.accessories.map((i) => ({ ...i, slot: "accessory" })),
  ];
  const count = () => state.items.size + state.accessories.length;
  const kindOf = (g) => accessoryKind(g?.category, g?.name);
  const describe = (g) => g?.name || "that piece";
  const plural = (label) => label.startsWith("piece of ") ? `pieces${label.slice(5)}` : `${label}s`;

  // A swapped-in piece keeps the lock its slot has at that moment, unless the caller says otherwise.
  // `replace` names the accessory being swapped out, from the similar strip or the picker.
  const place = (g, locked, { replace = selectedAccessory, quiet = false } = {}) => {
    if (!g) return false;
    const slot = g.slot ?? slotFor(g.category);
    if (slot === "accessory") return addAccessory(g, locked, replace, quiet);
    state.items.set(slot, { garmentId: g.id, locked: locked ?? state.items.get(slot)?.locked ?? false });
    clearConflicts(slot, g);
    return true;
  };

  // One watch, belt, tie, hat or pair of sunglasses per look; necklaces, bracelets and rings stack up to three,
  // and six accessories in all. Mirrors Accessories in Styling.cs.
  function addAccessory(g, locked, replace, quiet) {
    const list = state.accessories;
    const existing = list.find((i) => i.garmentId === g.id);
    if (existing) { if (locked !== undefined) existing.locked = locked; selectedAccessory = g.id; return true; }
    const kind = kindOf(g);
    const target = list.find((i) => i.garmentId === replace);
    // Swapping one belt for another keeps its place in the look; anything else goes by kind.
    if (target && kindOf(byId.get(target.garmentId)).kind === kind.kind) {
      Object.assign(target, { garmentId: g.id, locked: locked ?? target.locked });
      selectedAccessory = g.id;
      return true;
    }
    const same = list.filter((i) => kindOf(byId.get(i.garmentId)).kind === kind.kind);
    if (kind.kind !== "other" && same.length >= kind.limit) {
      if (kind.limit > 1) {
        if (!quiet) toast(`A look can hold up to ${kind.limit} ${plural(kind.label)}. Remove one first.`, { error: true });
        return false;
      }
      const old = same[0];
      if (quiet && old.locked) return false;
      if (!quiet) toast(`Swapped ${describe(byId.get(old.garmentId))} for ${describe(g)}.`);
      Object.assign(old, { garmentId: g.id, locked: locked ?? old.locked });
      selectedAccessory = g.id;
      return true;
    }
    if (list.length >= MAX_ACCESSORIES) {
      if (!quiet) toast(`A look can hold up to ${MAX_ACCESSORIES} accessories. Remove one first.`, { error: true });
      return false;
    }
    list.push({ garmentId: g.id, locked: locked ?? false });
    selectedAccessory = g.id;
    return true;
  }

  // A dress replaces the top and bottoms; a suit replaces the bottoms and any blazer, and neither goes with the other.
  function clearConflicts(slot, g) {
    if (slot === "dress") { state.items.delete("top"); state.items.delete("bottom"); state.items.delete("suit"); }
    if (slot === "suit") {
      state.items.delete("bottom"); state.items.delete("dress");
      const outer = state.items.get("outerwear");
      if (outer && isTailoredJacket(byId.get(outer.garmentId))) state.items.delete("outerwear");
    }
    if (slot === "top" || slot === "bottom") state.items.delete("dress");
    if (slot === "bottom" || (slot === "outerwear" && isTailoredJacket(g))) state.items.delete("suit");
  }

  const load = (o) => {
    Object.assign(state, { id: o.id, name: o.name, occasion: o.occasion ?? state.occasion, favorite: o.favorite, notes: o.notes ?? "", version: o.version });
    state.items = new Map(o.items.filter((i) => i.slot !== "accessory").map((i) => [i.slot, { garmentId: i.garmentId, locked: i.locked }]));
    state.accessories = o.items.filter((i) => i.slot === "accessory").map((i) => ({ garmentId: i.garmentId, locked: i.locked }));
    if (!state.accessories.some((i) => i.garmentId === selectedAccessory)) selectedAccessory = null;
    // Keep archived pieces visible in a saved look even though they're out of the picker.
    for (const i of o.items) if (!byId.has(i.garmentId)) byId.set(i.garmentId, { id: i.garmentId, name: i.name, image: i.image, slot: i.slot, category: i.category, archived: true });
    dirty = false;
  };

  if (outfitId) load((await get(`/api/outfits/${outfitId}`)).outfit);
  else {
    for (const id of (query.get("items") ?? "").split(",").filter(Boolean)) place(byId.get(id), undefined, { replace: null, quiet: true });
    const pin = query.get("pin");
    if (pin) {
      let g = byId.get(pin);
      if (!g) {
        const d = await get(`/api/garments/${pin}`);
        // Only active pieces can anchor a look; suggestions leave archived and draft pieces out.
        if (d.status !== "active") {
          pinNotice = h("p", { class: "notice warn", role: "status" },
            `${d.name || "This piece"} is ${d.status === "archived" ? "archived" : "still a draft"}, so outfits can't be built around it. `,
            h("a", { href: `#/wardrobe/${d.id}` }, d.status === "archived" ? "Restore it first" : "Save it to your wardrobe first"), ".");
        } else {
          g = { id: d.id, name: d.name, image: d.thumbnail ?? d.image, slot: d.slot, category: d.category, color: d.color };
          byId.set(g.id, g);
        }
      }
      if (g) {
        place(g, true, { replace: null, quiet: true });
        selected = g.slot;
        state.name = g.name ? `Styled around ${g.name}` : "";
      }
    }
    if (count()) dirty = true;
  }

  if (!isCurrent()) return;
  ctx.title(state.name || "Outfit designer");
  if (!wardrobe.length && !count()) {
    clear(root, emptyState("Nothing to style yet", "Add a few garments first.", h("a", { class: "primary", href: "#/wardrobe?add=1" }, "Add garment")));
    return;
  }

  const status = h("span", { class: "status-text", role: "status" });
  const slotsBox = h("div", { class: "slots" });
  const previewBox = h("div", { class: "designer-preview", "aria-live": "polite" });
  const pickerBox = h("aside", { class: "picker", "aria-label": "Pieces for the selected slot" });
  const altBox = h("div", { class: "alternatives", "aria-live": "polite" });
  const similarBox = h("section", { class: "similar", "aria-label": "Similar pieces" });
  const relatedBox = h("div", { class: "related" });
  const similarCache = new Map();
  const redraw = () => { drawSlots(); drawPicker(); drawSimilar(); drawActions(); };
  const pieceList = () => allItems().map((i) => ({ garmentId: i.garmentId, slot: i.slot, name: byId.get(i.garmentId)?.name, category: byId.get(i.garmentId)?.category }));
  // The mockup follows the look as it changes. The last one stays up until the next has loaded, so swapping a piece
  // doesn't blank it.
  let previewUrl = null;
  const drawPreview = () => {
    const pieces = pieceList();
    const url = pieces.length > 1 ? mockupUrl(pieces) : null;
    if (url === previewUrl) return;
    previewUrl = url;
    const next = url ? lookMockup(pieces) : null;
    if (!next || !previewBox.firstChild) { clear(previewBox, next); return; }
    const img = next.querySelector("img");
    img.loading = "eager";
    img.addEventListener("load", () => { if (previewUrl === url) clear(previewBox, next); }, { once: true });
    img.addEventListener("error", () => { if (previewUrl === url) clear(previewBox); }, { once: true });
  };
  const ratingBox = h("div");
  const nameInput = h("input", { class: "designer-name", type: "text", maxlength: 200, autocomplete: "off", "aria-label": "Outfit name", placeholder: "Name this look", value: state.name,
    oninput: (e) => { state.name = e.target.value; touch(); } });
  const occasionSelect = select("occasion", occasions.map((o) => ({ value: o.key, label: o.label })), state.occasion, {
    onchange: (e) => { state.occasion = e.target.value; touch(); drawSlots(); } });

  // A rating describes the pieces and occasion it was asked for, so any change clears it.
  const ratingKey = () => `${state.occasion}|${allIds().join(",")}`;
  const touch = () => {
    dirty = true; status.textContent = "Unsaved changes";
    if (rating && rating.key !== ratingKey()) { rating = null; clear(ratingBox); }
  };
  // On a phone the picker sits below the whole look, so choosing a slot brings it into view.
  const showPicker = () => {
    if (pickerBox.getBoundingClientRect().top > innerHeight) pickerBox.scrollIntoView({ behavior: "smooth", block: "start" });
  };
  const lockedIds = () => allItems().filter((i) => i.locked).map((i) => i.garmentId);
  const allIds = () => allItems().map((i) => i.garmentId);
  const itemsPayload = () => allItems().map((i, order) => ({ garmentId: i.garmentId, slot: i.slot, locked: i.locked, order }));
  // The piece the picker and similar strip are working on: the slot's piece, or the chosen accessory.
  const currentId = () => selected === "accessory"
    ? state.accessories.find((i) => i.garmentId === selectedAccessory)?.garmentId
    : state.items.get(selected)?.garmentId;

  // Drag and drop is the second way to arrange pieces; tapping always works.
  const dropTarget = (box, slot, replace) => {
    box.addEventListener("dragover", (e) => { if (e.dataTransfer.types.includes("text/x-garment")) { e.preventDefault(); box.classList.add("drop-target"); } });
    box.addEventListener("dragleave", () => box.classList.remove("drop-target"));
    box.addEventListener("drop", (e) => {
      e.preventDefault();
      box.classList.remove("drop-target");
      const g2 = byId.get(e.dataTransfer.getData("text/x-garment"));
      if (!g2) return;
      if (g2.slot !== slot) toast(`Moved to ${SLOT_LABELS[g2.slot].toLowerCase()}.`);
      if (!place(g2, undefined, { replace: g2.slot === slot ? replace : null })) return;
      selected = g2.slot;
      touch(); redraw();
    });
    return box;
  };

  function drawAccessories() {
    const full = state.accessories.length >= MAX_ACCESSORIES;
    const pieces = state.accessories.map((item) => {
      const g = byId.get(item.garmentId);
      const label = g?.category && g.category !== "accessory" ? cap(g.category) : SLOT_LABELS.accessory;
      return dropTarget(h("div", { class: "slot", dataset: { slot: "accessory" } },
        h("button", { class: "slot-btn", type: "button", "aria-pressed": String(selected === "accessory" && selectedAccessory === item.garmentId),
          onclick: () => { selected = "accessory"; selectedAccessory = item.garmentId; redraw(); showPicker(); } },
          frame(g?.thumbnail ?? g?.image, g?.name ?? ""),
          h("span", { class: "slot-label" }, h("span", { class: "eyebrow" }, label),
            h("strong", null, g?.name || "Untitled"),
            g?.archived ? h("span", { class: "small status-text warn" }, "Archived") : null)),
        h("div", { class: "slot-tools" },
          h("button", { class: "icon-btn", type: "button", "aria-pressed": String(item.locked), "aria-label": `${item.locked ? "Unlock" : "Lock"} ${g?.name || label}`,
            title: item.locked ? "Locked: suggestions keep this piece" : "Lock to keep this piece when suggesting",
            onclick: () => { item.locked = !item.locked; touch(); drawSlots(); } }, icon(item.locked ? "lock" : "unlock")),
          h("button", { class: "icon-btn", type: "button", "aria-label": `Remove ${g?.name || label}`, onclick: () => {
            state.accessories = state.accessories.filter((i) => i !== item);
            if (selectedAccessory === item.garmentId) selectedAccessory = null;
            touch(); redraw();
          } }, icon("close")))), "accessory", item.garmentId);
    });
    const add = dropTarget(h("div", { class: "slot", dataset: { slot: "accessory" } },
      h("button", { class: "slot-btn", type: "button", disabled: full, "aria-pressed": String(selected === "accessory" && !selectedAccessory),
        onclick: () => { selected = "accessory"; selectedAccessory = null; redraw(); showPicker(); } },
        frame(null, "", { empty: full ? `${MAX_ACCESSORIES} is the most` : "Add accessory" }),
        h("span", { class: "slot-label" }, h("span", { class: "eyebrow" }, "Accessories"),
          h("span", { class: "muted" }, state.accessories.length ? `${state.accessories.length} of ${MAX_ACCESSORIES}` : "Watch, belt, tie, hat…")))), "accessory", null);
    return h("div", { role: "group", "aria-label": "Accessories", class: "contents" }, pieces, add);
  }

  function drawSlots() {
    // Dress and suit slots only appear for people who own one, and swimwear only for the beach or once it's in the look.
    const shown = SLOTS.filter((s) => state.items.has(s) || (s === "swim" ? state.occasion === "swim"
      : (s !== "dress" && s !== "suit") || wardrobe.some((g) => g.slot === s)));
    const suit = state.items.has("suit");
    clear(slotsBox, shown.map((slot) => {
      if (slot === "accessory") return drawAccessories();
      const item = state.items.get(slot);
      const g = item ? byId.get(item.garmentId) : null;
      // The suit's pants fill the bottoms slot. Picking separate bottoms swaps the suit out.
      const covered = suit && slot === "bottom" && !g;
      const box = h("div", { class: "slot", dataset: { slot } },
        h("button", { class: "slot-btn", type: "button", "aria-pressed": String(selected === slot), onclick: () => { selected = slot; redraw(); showPicker(); } },
          frame(g?.thumbnail ?? g?.image, g?.name ?? "", { empty: covered ? "Part of the suit" : `Add ${SLOT_LABELS[slot].toLowerCase()}` }),
          h("span", { class: "slot-label" }, h("span", { class: "eyebrow" }, SLOT_LABELS[slot]),
            g ? h("strong", null, g.name || "Untitled") : h("span", { class: "muted" }, covered ? "Covered by the suit" : "Empty"),
            g?.archived ? h("span", { class: "small status-text warn" }, "Archived") : null)),
        g ? h("div", { class: "slot-tools" },
          h("button", { class: "icon-btn", type: "button", "aria-pressed": String(item.locked), "aria-label": `${item.locked ? "Unlock" : "Lock"} ${g.name || SLOT_LABELS[slot]}`,
            title: item.locked ? "Locked: suggestions keep this piece" : "Lock to keep this piece when suggesting",
            onclick: () => { item.locked = !item.locked; touch(); drawSlots(); } }, icon(item.locked ? "lock" : "unlock")),
          h("button", { class: "icon-btn", type: "button", "aria-label": `Remove ${g.name || SLOT_LABELS[slot]}`, onclick: () => { state.items.delete(slot); touch(); redraw(); } }, icon("close"))) : null);
      return dropTarget(box, slot, null);
    }));
    drawPreview();
  }

  function drawPicker() {
    const current = currentId();
    const worn = new Set(state.accessories.map((i) => i.garmentId));
    // Over a suit, the outerwear slot is for coats, not a second jacket.
    const candidates = wardrobe.filter((g) => g.slot === selected && !(selected === "outerwear" && state.items.has("suit") && isTailoredJacket(g)));
    clear(pickerBox,
      h("div", { class: "panel-head" }, h("h2", null, selected === "accessory" ? (current ? `Swap ${describe(byId.get(current))}` : "Add an accessory") : SLOT_LABELS[selected]),
        current && state.id && candidates.length > 1 ? h("a", { class: "small tap-link", href: `#/compare?ids=${current}&outfit=${state.id}&slot=${selected}` }, "Compare options") : null),
      candidates.length
        ? h("div", { class: "grid" }, candidates.map((g) => {
          const pick = h("button", { class: "pick", type: "button", draggable: "true", "aria-current": String(g.id === current || worn.has(g.id)),
            onclick: () => { if (place(g)) { touch(); redraw(); } } },
            frame(g.thumbnail ?? g.image, g.name), h("span", null, g.name || "Untitled"));
          pick.addEventListener("dragstart", (e) => { e.dataTransfer.setData("text/x-garment", g.id); e.dataTransfer.effectAllowed = "copy"; });
          return pick;
        }))
        : h("p", { class: "muted small" }, `No ${SLOT_LABELS[selected].toLowerCase()} in your wardrobe yet. `, h("a", { href: "#/wardrobe?add=1" }, "Add one")),
      h("p", { class: "hint mt-3" }, selected === "accessory"
        ? "Tap a piece to add it. A second belt, watch or tie takes the first one's place."
        : "Tap a piece to place it, or drag it onto a slot."));
  }

  // The piece in the selected slot beside the closest matches you own, so you can swap without leaving the look.
  async function drawSimilar() {
    const current = currentId();
    const g = current ? byId.get(current) : null;
    if (!g || g.archived) { clear(similarBox); return; }
    let data = similarCache.get(current);
    if (!data) {
      clear(similarBox, h("p", { class: "status-text", role: "status" }, "Finding similar pieces…"));
      try { data = await get(`/api/garments/${current}/similar?count=3`); } catch { clear(similarBox); return; }
      similarCache.set(current, data);
    }
    if (currentId() !== current) return;
    if (!data.similar.length) { clear(similarBox); return; }
    const ids = [current, ...data.similar.map((x) => x.garment.id)].slice(0, 3);
    clear(similarBox,
      h("h2", { class: "section-title" }, h("span", null, `Similar to your ${selected === "accessory" ? describe(g).toLowerCase() : SLOT_LABELS[selected].toLowerCase()}`)),
      h("div", { class: "similar-strip" },
        h("div", { class: "similar-item current" },
          frame(g.thumbnail ?? g.image, g.name),
          h("strong", null, g.name || "Untitled"),
          h("span", { class: "small muted" }, "In this look")),
        data.similar.map(({ garment: other, why }) => {
          if (!byId.has(other.id)) byId.set(other.id, other);
          return h("div", { class: "similar-item" },
            frame(other.thumbnail ?? other.image, other.name),
            h("strong", null, other.name || "Untitled"),
            h("span", { class: "small muted" }, why.join(", ")),
            h("button", { class: "secondary small-btn", type: "button", "aria-label": `Use ${other.name || "this piece"} instead`,
              onclick: () => { if (place(other, undefined, { replace: current })) { touch(); redraw(); } } }, "Use this"));
        })),
      h("a", { class: "small tap-link", href: `#/compare?ids=${ids.join(",")}${state.id ? `&outfit=${state.id}&slot=${selected}` : ""}` }, "Compare in detail"));
  }

  async function drawRelated() {
    if (!state.id) { clear(relatedBox); return; }
    const data = await get(`/api/outfits/${state.id}/related`);
    if (!data.saved.length && !data.swaps.length) { clear(relatedBox); return; }
    clear(relatedBox,
      h("h2", { class: "section-title" }, h("span", null, "Related outfits")),
      data.saved.length ? h("div", { class: "stack" },
        h("p", { class: "label" }, "Saved looks with the same pieces"),
        h("div", { class: "related-saved" }, data.saved.map(({ outfit, shared }) => h("a", { class: "related-card", href: `#/outfits/${outfit.id}` },
          h("div", { class: "mini-look" }, outfit.items.slice(0, 4).map((i) => frame(i.image, i.name))),
          h("strong", null, outfit.name),
          h("span", { class: "small muted" }, shared === 1 ? "Shares one piece" : `Shares ${shared} pieces`))))) : null,
      data.swaps.length ? h("div", { class: "stack" },
        h("p", { class: "label" }, "One swap away"),
        data.swaps.map((x) => lookCard(x.look, { title: x.reason, showReasons: false, actions: [
          h("a", { class: "secondary small-btn", href: `#/designer?items=${x.look.pieces.map((p) => p.garmentId).join(",")}&occasion=${encodeURIComponent(state.occasion)}` }, "Open as a new look")] }))) : null);
  }

  function drawAlternatives() {
    if (!alternatives) { clear(altBox); return; }
    clear(altBox,
      h("h2", { class: "section-title" }, h("span", null, "Alternatives")),
      alternatives.looks.length ? alternatives.looks.map((look, n) => lookCard(look, {
        title: `Option ${n + 1}`,
        actions: [h("button", { class: "secondary small-btn", type: "button", onclick: () => {
          for (const [slot, item] of [...state.items]) if (!item.locked) state.items.delete(slot);
          state.accessories = state.accessories.filter((i) => i.locked);
          for (const p of look.pieces) {
            if (!byId.has(p.garmentId)) byId.set(p.garmentId, { id: p.garmentId, name: p.name, image: p.image, slot: p.slot, category: p.category });
            if (p.slot === "accessory") place(byId.get(p.garmentId), false, { replace: null, quiet: true });
            else if (!state.items.get(p.slot)?.locked) { state.items.set(p.slot, { garmentId: p.garmentId, locked: false }); clearConflicts(p.slot, byId.get(p.garmentId)); }
          }
          alternatives = null;
          touch(); redraw(); drawAlternatives();
          slotsBox.scrollIntoView({ behavior: "smooth", block: "start" });
        } }, "Use this"), seeOnMeButton(look.pieces)],
      })) : h("p", { class: "muted" }, "Nothing else fits around the locked pieces. Unlock one or add more to your wardrobe."));
  }

  // Saves run one at a time: a Save redrawn while one is in flight queues behind it, so a new look isn't created
  // twice and the second save sends the version the first one returned.
  const saveQueue = serialized();
  function save(options) {
    return saveQueue(() => saveNow(options));
  }

  async function saveNow({ quiet = false } = {}) {
    if (!count()) { toast("Add at least one piece first.", { error: true }); return false; }
    const body = () => ({ name: state.name.trim() || "Untitled look", occasion: state.occasion, items: itemsPayload(), favorite: state.favorite, notes: state.notes });
    const wasNew = !state.id;
    let latest;
    try {
      // Edits made while the save is in flight stay on screen and are saved in a second round, rather than being
      // replaced by the server's copy of the older state.
      latest = await saveLatest({
        snapshot: () => JSON.stringify(body()),
        send: () => state.id
          ? patch(`/api/outfits/${state.id}`, { ...body(), expectedVersion: state.version })
          : post("/api/outfits", { ...body(), source: query.get("pin") || query.get("items") ? "generated" : "manual" }),
        apply: (res) => load(res.outfit),
        adopt: (res) => { state.id = res.outfit.id; state.version = res.outfit.version; },
      });
    } catch (e) {
      if (e.status !== 409) throw e;
      const choice = await dialog({
        title: "This look changed elsewhere",
        body: [h("p", null, "Someone saved a newer version on another device. Load it, or keep your edits and save over it.")],
        actions: [{ label: "Load the latest", value: "load" }, { label: "Save my version", value: "mine", primary: true }],
      });
      const latest = (await get(`/api/outfits/${state.id}`)).outfit;
      if (choice === "mine") {
        state.version = latest.version;
        return saveNow({ quiet });
      }
      load(latest);
      drawAll();
      return false;
    }
    if (!isCurrent()) return latest;
    if (wasNew) history.replaceState(history.state, "", `#/outfits/${state.id}`);
    if (!latest) {
      status.textContent = "Unsaved changes";
      drawActions();
      return false;
    }
    status.textContent = "Saved";
    ctx.title(state.name);
    if (!quiet) toast("Outfit saved.");
    drawActions();
    drawRelated().catch(() => clear(relatedBox));
    return true;
  }

  const actions = h("div", { class: "stack" });
  function drawActions() {
    clear(actions,
      h("div", { class: "row" },
        h("button", { class: "primary", type: "button", onclick: act(() => save()) }, state.id ? "Save changes" : "Save outfit"),
        h("button", { class: "secondary", type: "button", onclick: act(async () => {
          alternatives = await post("/api/outfits/generate", { occasion: state.occasion, locked: lockedIds(), seed: Math.floor(Math.random() * 1000), count: 3, useWeather: true });
          drawAlternatives();
          altBox.scrollIntoView({ behavior: "smooth", block: "nearest" });
        }) }, lockedIds().length ? "Suggest around locked pieces" : "Suggest a look"),
        status),
      h("div", { class: "tools-grid" },
        h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
          if ((dirty || !state.id) && !(await save({ quiet: true }))) return;
          const date = h("input", { type: "date", name: "date", value: todayIso(), max: todayIso() });
          const when = await dialog({ title: "Wore it", body: [field("Date", date)], actions: [{ label: "Cancel", value: null }, { label: "Log it", primary: true, submit: true, value: () => date.value }] });
          if (!when) return;
          await post(`/api/outfits/${state.id}/wore`, { date: when });
          toast(`Logged for ${when === todayIso() ? "today" : when}.`);
        }) }, "Wore it"),
        h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
          if (!count()) return;
          const key = ratingKey();
          rating = { ...(await post("/api/rate", { garmentIds: allIds(), occasion: state.occasion })), key };
          if (rating.key !== ratingKey()) { rating = null; return; }
          clear(ratingBox, h("div", { class: "panel stack" },
            h("p", null, h("span", { class: "score" }, rating.score), h("span", { class: "muted" }, " / 10 · "), h("strong", null, rating.summary)),
            h("ul", { class: "stack small" }, rating.observations.map((o) => h("li", null, o)))));
        }) }, "Rate this look"),
        count() ? seeOnMeButton(pieceList) : null,
        h("a", { class: "secondary small-btn", href: `#/stylist?context=${allIds().join(",")}` }, "Ask the stylist")),
      // Small, occasional actions on the outfit itself, as icons.
      h("div", { class: "row icon-row" },
        h("button", { class: "icon-btn", type: "button", "aria-pressed": String(state.favorite), "aria-label": "Favorite", title: state.favorite ? "Favorite" : "Add to favorites", onclick: () => {
          state.favorite = !state.favorite; touch(); drawActions();
        } }, icon("star")),
        state.id ? h("button", { class: "icon-btn", type: "button", "aria-label": "Duplicate", title: "Duplicate", onclick: act(async () => {
          const res = await post(`/api/outfits/${state.id}/duplicate`);
          toast("Duplicated.");
          if (isCurrent()) ctx.go(`#/outfits/${res.outfit.id}`);
        }) }, icon("copy")) : null,
        state.id ? h("button", { class: "icon-btn", type: "button", "aria-label": "Share", title: "Share", onclick: act(() => share(state.id)) }, icon("share")) : null,
        state.id ? h("button", { class: "icon-btn danger-icon", type: "button", "aria-label": "Delete", title: "Delete", onclick: act(async () => {
          if (!(await confirmAction("Delete this outfit?", "Its wear history stays in Worn."))) return;
          await del(`/api/outfits/${state.id}`);
          toast("Outfit deleted.");
          dirty = false;
          if (isCurrent()) ctx.go("#/outfits");
        }) }, icon("trash")) : null),
      ratingBox,
      h("label", { class: "field" }, h("span", null, "Notes"),
        h("textarea", { rows: 2, maxlength: 2000, value: state.notes, placeholder: "What to remember about this look", oninput: (e) => { state.notes = e.target.value; touch(); } })));

  }

  function drawAll() {
    nameInput.value = state.name;
    occasionSelect.value = state.occasion;
    status.textContent = dirty ? "Unsaved changes" : "";
    redraw(); drawAlternatives();
    drawRelated().catch(() => clear(relatedBox));
  }

  clear(root,
    h("a", { class: "back", href: "#/outfits" }, "← Outfits"),
    h("h1", { class: "sr" }, "Outfit designer"),
    pinNotice,
    h("div", { class: "designer-head" }, nameInput, h("label", { class: "field" }, h("span", null, "Occasion"), occasionSelect)),
    h("div", { class: "designer" },
      h("div", { class: "stack-lg" }, h("div", { class: "designer-look" }, previewBox, slotsBox), actions, similarBox, altBox, relatedBox),
      pickerBox));
  drawAll();
  // Leaving by link, back button, sign-out or closing the tab asks first while the look has unsaved changes.
  setLeaveGuard(() => dirty);

  // A look opened whole (items and pin) is already the suggestion; only a lone pin gets alternatives straight away.
  if (query.get("pin") && !query.get("items") && !outfitId && lockedIds().length) {
    try {
      const looks = await post("/api/outfits/generate", { occasion: state.occasion, locked: lockedIds(), count: 3, useWeather: true });
      if (!isCurrent() || alternatives) return;
      alternatives = looks;
      drawAlternatives();
    } catch (e) {
      if (isCurrent()) toast(e.message || "Suggestions aren't available right now. You can still build the look.", { error: true });
    }
  }
}

async function share(outfitId) {
  const people = await get("/api/household");
  if (!people.length) { toast("Nobody else has joined Cloakroom yet.", { error: true }); return; }
  const who = select("email", people.map((p) => ({ value: p.email, label: p.label ?? p.displayName })), people[0].email);
  const email = await dialog({
    title: "Share this outfit",
    body: [h("p", { class: "muted" }, "They see this look and its photos, nothing else. Stop sharing any time in Settings."), field("Share with", who)],
    actions: [{ label: "Cancel", value: null }, { label: "Share", primary: true, value: () => who.value }],
  });
  if (!email) return;
  await post("/api/shares", { type: "outfit", resourceId: outfitId, email });
  toast("Shared.");
}

