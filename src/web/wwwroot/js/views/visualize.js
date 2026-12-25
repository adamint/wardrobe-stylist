import { get, post, del } from "../api.js";
import { h, clear, act, toast, frame, emptyState, confirmAction, dialog, shortDate, slotFor, SLOTS, SLOT_LABELS } from "../ui.js";
import { hasCamera } from "../upload.js";
import { FULL_LENGTH, TRY_ON_ANGLES, viewLabel, sortPortraits, defaultAngle, boardAngles } from "../portraits.js";
import { addPortraits } from "../portrait-upload.js";
import { TRY_ON_MAX } from "../mockup.js";

export async function render(root, { params: [previewId], query, ctx, isCurrent }) {
  ctx.title("See it on me");
  if (previewId) return detail(root, previewId, ctx, isCurrent);

  let [portraits, wardrobe, previews] = await Promise.all([get("/api/portraits"), get("/api/garments"), get("/api/visualizations")]);
  const pieces = wardrobe.filter((g) => g.status === "active");
  // A board holds TRY_ON_MAX pieces. A look with several accessories keeps the clothes and shoes first and drops the
  // extra accessories, and says so.
  const PRIORITY = ["top", "dress", "suit", "bottom", "shoes", "outerwear", "layer", "swim", "bag", "accessory"];
  const rank = (id) => { const g = pieces.find((x) => x.id === id); return PRIORITY.indexOf(g.slot ?? slotFor(g.category)); };
  const asked = (query.get("items") ?? "").split(",").filter((id) => pieces.some((g) => g.id === id));
  const chosen = new Set([...asked].map((id, n) => [id, n]).sort((a, b) => rank(a[0]) - rank(b[0]) || a[1] - b[1]).slice(0, TRY_ON_MAX).map(([id]) => id));
  if (asked.length > chosen.size) {
    const left = asked.filter((id) => !chosen.has(id)).map((id) => pieces.find((g) => g.id === id)?.name || "a piece");
    toast(`A board holds ${TRY_ON_MAX} pieces, so ${left.join(", ")} ${left.length === 1 ? "was" : "were"} left off.`);
  }
  let mode = "board";
  let angle = defaultAngle(portraits);
  const fullLength = () => portraits.some((p) => FULL_LENGTH.includes(p.view));
  // A retry of the same request reuses its id, so a lost response doesn't make a second preview.
  // Changing the pieces, kind or angle makes it a new request.
  let attempt = null;
  const requestIdFor = () => {
    const key = JSON.stringify([[...chosen].sort(), mode, angle]);
    if (attempt?.key !== key) attempt = { key, id: crypto.randomUUID() };
    return attempt.id;
  };

  const portraitBox = h("div", { class: "stack" });
  const add = (camera) => act(async () => {
    if (!(await addPortraits({ camera }))) return;
    portraits = await get("/api/portraits");
    if (mode === "board" && !boardAngles(portraits).includes(angle)) angle = defaultAngle(portraits);
    drawPortraits(); drawMode();
  });
  const drawPortraits = () => clear(portraitBox,
    portraits.length ? h("div", { class: "row portraits" }, sortPortraits(portraits).map((p) => h("figure", { class: "stack" },
      h("div", { class: "portrait-pick" }, h("img", { src: p.url, alt: `Portrait, ${viewLabel(p.view)}` })),
      h("figcaption", { class: "small muted" }, viewLabel(p.view))))) : null,
    portraits.length && !fullLength() ? h("p", { class: "status-text warn" }, "A preview needs a full-length photo of you. A face close-up alone isn't enough.") : null,
    h("div", { class: "row" },
      h("button", { class: "secondary", type: "button", onclick: add(false) }, portraits.length ? "Add photos" : "Upload photos of you"),
      hasCamera() ? h("button", { class: "secondary", type: "button", onclick: add(true) }, "Take a photo") : null,
      portraits.length ? h("a", { class: "secondary", href: "#/settings?section=portraits" }, "Manage photos") : null));

  const piecesBox = h("div", { class: "stack" });
  const count = h("span", { class: "small muted", role: "status" });
  // Opened from a look, only its pieces show until you ask for the rest, so Preview stays close on a phone.
  let browsing = chosen.size === 0;
  const fromLook = new Set(chosen);
  const drawPieces = () => {
    count.textContent = `${chosen.size} of ${TRY_ON_MAX} chosen`;
    const sorted = [...pieces].sort((a, b) => SLOTS.indexOf(a.slot ?? slotFor(a.category)) - SLOTS.indexOf(b.slot ?? slotFor(b.category)));
    const shown = browsing ? sorted : sorted.filter((g) => fromLook.has(g.id));
    clear(piecesBox, h("div", { class: "grid tight" }, shown.map((g) => h("button", { class: "pick", type: "button", "aria-pressed": String(chosen.has(g.id)),
      onclick: () => {
        if (chosen.has(g.id)) chosen.delete(g.id);
        else if (chosen.size >= TRY_ON_MAX) { toast(`Choose up to ${TRY_ON_MAX} pieces.`, { error: true }); return; }
        else chosen.add(g.id);
        drawPieces();
      } }, frame(g.thumbnail ?? g.image, g.name), h("span", null, g.name || "Untitled"),
      h("span", { class: "small muted" }, SLOT_LABELS[g.slot] ?? "")))),
      browsing ? null : h("div", null, h("button", { class: "secondary small-btn", type: "button", onclick: () => { browsing = true; drawPieces(); } }, "Change pieces")));
  };

  const modeBox = h("div", { class: "stack" });
  const setMode = (next) => {
    mode = next;
    if (mode === "board" && !boardAngles(portraits).includes(angle)) angle = defaultAngle(portraits);
    drawMode();
  };
  const drawMode = () => clear(modeBox, h("fieldset", { class: "segmented" },
    h("legend", null, "Kind of preview"),
    h("label", null, h("input", { type: "radio", name: "mode", value: "board", checked: mode === "board", onchange: () => setMode("board") }),
      h("span", null, h("strong", null, "Look board"), h("span", { class: "small muted" }, "Your photo beside the pieces. Nothing leaves Cloakroom."))),
    h("label", null, h("input", { type: "radio", name: "mode", value: "tryon", checked: mode === "tryon", disabled: !previews.tryOnAvailable, onchange: () => setMode("tryon") }),
      h("span", null, h("strong", null, "Try-on preview"), h("span", { class: "small muted" }, previews.tryOnAvailable
        ? "A new AI image of you wearing the pieces, drawn from all your photos and your height and weight if you saved them. Your photos and the pieces are sent to an AI image service."
        : previews.tryOnReason)))),
    angleBox());
  // A try-on is drawn fresh, so any angle works. A look board shows a real photo, so it offers the angles there are photos for.
  const angleBox = () => {
    const choices = mode === "tryon" ? TRY_ON_ANGLES : boardAngles(portraits).map((v) => [v, viewLabel(v)]);
    if (choices.length < 2) return null;
    return h("fieldset", { class: "segmented" },
      h("legend", null, mode === "tryon" ? "Seen from" : "Photo"),
      choices.map(([value, label]) => h("label", null,
        h("input", { type: "radio", name: "angle", value, checked: angle === value, onchange: () => { angle = value; } }),
        h("span", null, label))));
  };

  const list = h("div", { class: "cards" });
  const drawList = () => clear(list, previews.items.length
    ? previews.items.map((v) => h("a", { class: "related-card", href: `#/visualize/${v.id}` },
      frame(v.result ?? v.portrait, "Preview", { cls: v.result && v.mode === "board" ? "wide" : "" }),
      h("strong", null, v.pieces.map((p) => p.name).join(", ")),
      h("span", { class: "small muted" }, `${v.mode === "tryon" ? "Try-on" : "Look board"}${v.view ? `, ${viewLabel(v.view)}` : ""} · ${statusText(v.status)} · ${shortDate(v.createdAt)}`)))
    : h("p", { class: "muted" }, "No previews yet."));

  drawPortraits(); drawPieces(); drawMode(); drawList();
  clear(root,
    h("div", { class: "page-head" }, h("div", null, h("h1", null, "See it on me"),
      h("p", { class: "lead" }, "Put pieces next to a photo of you before you wear or buy them."))),
    h("section", { class: "stack" }, h("h2", { class: "section-title" }, h("span", null, "1. Photos of you")),
      h("p", { class: "small muted" }, "Full-length photos against a plain wall work best, from the front, 45°, side or back, plus a face close-up in daylight. They stay private and you can delete them any time."),
      portraitBox),
    h("section", { class: "stack" }, h("h2", { class: "section-title" }, h("span", null, "2. Pieces")), count, piecesBox),
    h("section", { class: "stack" }, h("h2", { class: "section-title" }, h("span", null, "3. Preview")), modeBox,
      h("div", null, h("button", { class: "primary", type: "button", onclick: act(async () => {
        if (!portraits.length) { toast("Add a photo of you first.", { error: true }); return; }
        if (!fullLength()) { toast("Add a full-length photo of you first. A face close-up alone isn't enough.", { error: true }); return; }
        if (!chosen.size) { toast("Choose at least one piece.", { error: true }); return; }
        const v = await post("/api/visualizations", { garmentIds: [...chosen], mode, view: angle, requestId: requestIdFor() });
        attempt = null;
        if (isCurrent()) ctx.go(`#/visualize/${v.id}`);
      }) }, "Make preview"))),
    pieces.length ? null : emptyState("No pieces yet", "Add garments to your wardrobe first.", h("a", { class: "primary", href: "#/wardrobe?add=1" }, "Add garment")),
    h("section", { class: "stack" }, h("h2", { class: "section-title" }, h("span", null, "Earlier previews")), list));
}

// Draws the try-on again as a new preview, with what the person says was off.
async function redraw(v, ctx, isCurrent) {
  const note = h("textarea", { name: "note", rows: 3, maxlength: 300, placeholder: "e.g. too tall, gloves missing" });
  const asked = await dialog({
    title: "Try again",
    body: [h("p", { class: "muted" }, "Draws a new try-on with the same photos and pieces. This one stays."),
      h("label", { class: "stack" }, h("span", null, "What's off? (optional)"), note)],
    actions: [{ label: "Cancel", value: null },
      { label: "Try again", primary: true, submit: true, value: () => ({ note: note.value.trim() || null }) }],
  });
  if (!asked) return;
  const next = await post(`/api/visualizations/${v.id}/redraw`, { ...asked, requestId: crypto.randomUUID() });
  if (isCurrent()) ctx.go(`#/visualize/${next.id}`);
}

const statusText = (s) => ({ queued: "waiting", processing: "working on it", ready: "ready", failed: "didn't work" })[s] ?? s;

async function detail(root, id, ctx, isCurrent) {
  let v = await get(`/api/visualizations/${id}`);
  let timer = null;
  const draw = () => {
    clear(root,
      h("a", { class: "back", href: "#/visualize" }, "← See it on me"),
      h("div", { class: "page-head" }, h("div", null, h("h1", null, `${v.mode === "tryon" ? "Try-on preview" : "Look board"}${v.view ? `, ${viewLabel(v.view)}` : ""}`),
        h("p", { class: "lead" }, v.pieces.map((p) => p.name).join(", ")))),
      h("div", { class: "before-after" },
        h("figure", null, frame(v.portrait, "Your photo", { zoomable: true }), h("figcaption", { class: "small muted" }, v.mode === "tryon" ? "One of the photos it was drawn from" : "Your photo")),
        h("figure", null, v.result ? frame(v.result, "Preview", { zoomable: true, cls: v.mode === "board" ? "wide" : "" }) : h("div", { class: "frame pending" },
          h("p", { class: "status-text", role: "status" }, v.status === "failed" ? "This preview didn't work." : "Working on it…")),
        h("figcaption", { class: "small muted" }, v.mode === "tryon" ? "Try-on preview" : "Look board"))),
      v.notes ? h("p", { class: v.status === "failed" ? "status-text warn" : "small muted" }, v.notes) : null,
      h("div", { class: "row" },
        h("a", { class: "secondary", href: `#/designer?items=${v.pieces.map((p) => p.garmentId).join(",")}` }, "Open in designer"),
        h("a", { class: "secondary", href: `#/visualize?items=${v.pieces.map((p) => p.garmentId).join(",")}` }, "Try another photo"),
        v.mode === "tryon" && (v.status === "ready" || v.status === "failed")
          ? h("button", { class: "secondary", type: "button", onclick: act(() => redraw(v, ctx, isCurrent)) }, "Try again") : null,
        h("button", { class: "danger", type: "button", onclick: act(async () => {
          if (!(await confirmAction("Delete this preview?", "The preview image is deleted. Your portrait stays."))) return;
          await del(`/api/visualizations/${v.id}`);
          toast("Preview deleted.");
          if (isCurrent()) ctx.go("#/visualize");
        }) }, "Delete preview")));
    if (v.status === "queued" || v.status === "processing") {
      // A check still in flight when the page closes must not schedule another one.
      timer = setTimeout(async () => {
        let next;
        try { next = await get(`/api/visualizations/${id}`); } catch { next = v; }
        if (!isCurrent()) return;
        v = next;
        draw();
      }, 1500);
    }
  };
  draw();
  return () => clearTimeout(timer);
}
