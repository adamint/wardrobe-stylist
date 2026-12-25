import { get, post, patch, del, upload } from "../api.js";
import {
  h, clear, frame, act, busy, toast, serialized, dialog, confirmAction, field, select, cap, describe, labelsBeyond, shortDate, uuid, disclosure,
  ALL_CATEGORIES, FORMALITY, SEASONS, SLOT_LABELS,
} from "../ui.js";
import { pickFiles } from "../upload.js";
import { hostOf, sizeChoice, sizeAnswer, sourceStatus, catalogProgress, pollDelay, autoFillNote } from "../garment-state.js";
import { browse } from "./wardrobe.js";
import { receiptsBlock } from "./receipts.js";
import { garmentLooks } from "./garment-looks.js";
import { LIMITS, checkLink, checkFields, clearOnInput } from "../validation.js";

// Matches GarmentLimits on the api.
const GARMENT_MAX = { name: LIMITS.garmentName, size: LIMITS.size, notes: 2000, fitNotes: 500 };

const LIVE_JOB = new Set(["queued", "running"]);
// Photo jobs drive the processing banner and its retry. Shop photo searches, free ("listing") or the paid web search the
// person asked for ("listing-web"), report in Where it's from and are retried from there. "import" is only a marker.
const PHOTO_JOBS = new Set(["intake", "revise"]);
const isPhotoJob = (j) => PHOTO_JOBS.has(j.kind);
const FIELD_LABELS = { name: "Name", category: "Category", color: "Color", pattern: "Pattern", formality: "Formality", seasons: "Seasons", occasions: "Occasions", brand: "Brand", fabric: "Fabric", size: "Size", styleCode: "Style code" };
const EDIT_LABELS = { ...FIELD_LABELS, notes: "Notes", fit: "Fit", fitNotes: "Fit notes" };
const TEXT_FIELDS = ["name", "category", "color", "pattern", "formality", "brand", "fabric", "size", "styleCode", "notes", "fit", "fitNotes"];
const LIST_FIELDS = ["seasons", "occasions"];
const SUGGESTION_SOURCES = { photo: "from the photo", details: "from your details", listing: "from the shop page", tag: "from the tag", purchase: "from your purchase" };
const REVISION_STATUS = { pending: "In progress", superseded: "Earlier version", approved: "In use" };
const REVISION_METHOD = { generated: "AI catalog photo", shop: "Shop photo", cleanup: "Background cleanup only" };
const EVIDENCE_KINDS = { url: "Shop page", listing: "Shop page", order: "Order", tag: "Tag photo", note: "Your note" };
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

// Label values as the form shows them, so the server copy and the form can be compared field by field.
const valuesOf = (x) => ({
  ...Object.fromEntries(TEXT_FIELDS.map((k) => [k, String(x[k] ?? "").trim()])),
  category: x.category === "unknown" ? "" : x.category,
  ...Object.fromEntries(LIST_FIELDS.map((k) => [k, [...(x[k] ?? [])].sort()])),
});

const formValues = (form) => {
  const data = new FormData(form);
  return {
    ...Object.fromEntries(TEXT_FIELDS.map((k) => [k, (data.get(k) ?? "").toString().trim()])),
    ...Object.fromEntries(LIST_FIELDS.map((k) => [k, data.getAll(k).map(String).sort()])),
  };
};

const fillForm = (form, values) => {
  for (const [k, v] of Object.entries(values)) {
    if (LIST_FIELDS.includes(k) || k === "fit") {
      for (const input of form.querySelectorAll(`[name="${k}"]`)) input.checked = Array.isArray(v) ? v.includes(input.value) : input.value === v;
    } else if (form.elements[k]) form.elements[k].value = v;
  }
};

const showValue = (k, v) => (Array.isArray(v) ? (v.length ? v.map(cap).join(", ") : "none") : v ? (k === "fit" ? { good: "fits well", small: "too small", large: "too big" }[v] ?? v : v) : "blank");

export async function render(root, { params: [id], ctx, isCurrent, setLeaveGuard }) {
  const occasions = await ctx.loadOccasions();
  let g = await get(`/api/garments/${id}`);
  let labelsDirty = false;
  // What the label form was drawn from. Saves send only the fields changed since then, checked against its version.
  let baseG = g;
  let baseForm = null;
  let unresolvedConflict = false;
  // null follows the page: the catalog photo when there is one, otherwise the original.
  let showing = null;
  let timer;
  // One revision request id per thing asked for, so retrying after a lost response doesn't queue it twice.
  let revisionIntent = null;
  // Same idea for listing searches: one request id per link searched, reused if the response was lost.
  let findIntent = null;
  let listingPick = null;
  // Label edits that clashed with a newer copy. They stay on screen until the person reapplies them or keeps the latest.
  let heldConflicts = {};
  let relinkOpen = false;
  // The size just answered from the question, so its optional fit can be asked next.
  let sizeSaved = null;
  const reviseState = { open: false };
  const moreLabels = { open: false };
  const receipts = receiptsBlock(id, { isCurrent, onFound: () => reload().catch(() => {}) });

  const wide = matchMedia("(min-width: 1080px)").matches;
  const inspect = h("div", { class: "inspect" });
  const browseBox = h("div", { class: "browse" });
  clear(root, h("div", { class: "split inspecting" }, browseBox, inspect));
  if (wide) browse(id).then((grid) => { if (isCurrent()) clear(browseBox, grid); }).catch(() => {});

  const head = h("div");
  const progress = h("div");
  const photos = h("section", { class: "panel", "aria-labelledby": "photo-h" });
  const shop = h("section", { class: "panel", "aria-labelledby": "shop-h" });
  const sizing = h("div");
  const labels = h("section", { class: "panel", "aria-labelledby": "labels-h" });
  const measures = h("section", { class: "panel", "aria-labelledby": "measures-h" });
  const more = h("section", { class: "panel", "aria-labelledby": "more-h" });
  const ways = garmentLooks(id, { isCurrent, loadOccasions: ctx.loadOccasions });
  clear(inspect, h("div", { class: "garment-page" }, head, progress, sizing, photos, ways.el, shop, labels, measures, more));

  const labelForm = () => labels.querySelector("form");
  const pendingEdits = () => {
    const form = labelForm();
    if (!labelsDirty || !form || !baseForm) return null;
    const now = formValues(form);
    const edits = Object.fromEntries(Object.keys(now).filter((k) => !same(now[k], baseForm[k])).map((k) => [k, now[k]]));
    return Object.keys(edits).length ? edits : null;
  };

  // Redraw after this page changed the garment, keeping any unsaved label edits on top of the new copy.
  const redraw = ({ except = [] } = {}) => {
    const edits = pendingEdits();
    const from = baseG;
    for (const k of except) if (edits) delete edits[k];
    drawAll({ keepLabels: true });
    drawLabels({ edits, from });
  };

  const reload = async () => {
    g = await get(`/api/garments/${id}`);
    if (isCurrent()) redraw();
  };

  const busyWork = () => g.jobs.some((j) => LIVE_JOB.has(j.status)) || g.revisions.some((r) => r.status === "pending") || g.listingStatus === "searching";
  const signature = () => JSON.stringify([g.version, g.jobs.map((j) => [j.status, j.stage, j.progress]), g.revisions.map((r) => r.status), g.suggestions.length,
    g.listingStatus, g.listingNote, g.imageSource, (g.listingImages ?? []).map((i) => i.id), g.identification?.question, g.sizeQuestion]);

  // Every 4 s while the page is in view, slowing down while it's hidden so a background tab barely calls.
  let hiddenPolls = 0;
  const poll = () => {
    clearTimeout(timer);
    if (!busyWork()) return;
    hiddenPolls = document.hidden ? hiddenPolls + 1 : 0;
    timer = setTimeout(async () => {
      if (!isCurrent()) return;
      try {
        const before = signature();
        g = await get(`/api/garments/${id}`);
        if (!isCurrent()) return;
        // Unsaved label edits stay in the form, still based on the copy they started from; saving checks for conflicts.
        if (signature() !== before) drawAll({ keepLabels: labelsDirty });
      } catch { /* keep polling */ }
      poll();
    }, pollDelay(hiddenPolls));
  };
  const wake = () => {
    if (!isCurrent()) { document.removeEventListener("visibilitychange", wake); return; }
    if (!document.hidden && busyWork()) { hiddenPolls = 0; poll(); }
  };
  document.addEventListener("visibilitychange", wake);

  function drawHead() {
    if (isCurrent()) ctx.title(g.name || "New garment");
    const draft = g.status === "draft";
    clear(head,
      h("a", { class: "back", href: draft ? "#/review" : "#/wardrobe" }, "← ", draft ? "To review" : "Wardrobe"),
      h("div", { class: "page-head mb-0" },
        h("div", null,
          h("p", { class: "eyebrow" }, draft ? "Draft" : g.status === "archived" ? "Archived"
            : g.slot === "accessory" && g.category && g.category !== "accessory" ? cap(g.category) : SLOT_LABELS[g.slot] ?? "Garment"),
          h("h1", { class: "title-md" }, g.name || "New garment"),
          describe(g) ? (labelsBeyond(g, g.name) ? h("p", { class: "muted" }, labelsBeyond(g, g.name)) : null) : h("p", { class: "muted" }, "No labels yet.")),
        draft ? h("button", { class: "primary", type: "button", onclick: act(save) }, "Save to wardrobe")
          : g.status === "active" ? h("a", { class: "primary", href: `#/designer?pin=${g.id}` }, "Style this piece")
          : h("p", { class: "small muted" }, "Restore it to use it in outfits.")),
      g.duplicateOf ? h("div", { class: "notice warn mt-4" },
        h("span", { class: "eyebrow" }, "Possible duplicate"),
        h("div", { class: "row align-start" },
          h("div", { class: "thumb-72" }, frame(g.duplicateOf.image, g.duplicateOf.name)),
          h("div", { class: "stack grow" },
            h("p", null, "This looks like ", h("a", { class: "tap-link", href: `#/wardrobe/${g.duplicateOf.id}` }, g.duplicateOf.name || "a piece you already have"), ". Is it the same garment?"),
            h("div", { class: "row" },
              h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
                await post(`/api/garments/${id}/duplicate`, { isDuplicate: true });
                toast("Draft removed.");
                labelsDirty = false; unresolvedConflict = false; heldConflicts = {};
                if (isCurrent()) ctx.go(`#/wardrobe/${g.duplicateOf.id}`);
              }) }, "Same garment, remove this draft"),
              h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
                g = await post(`/api/garments/${id}/duplicate`, { isDuplicate: false });
                redraw();
              }) }, "It's a different piece"))))) : null);
  }

  async function save() {
    // A label conflict stops here: the person sees the latest labels and decides before the draft is promoted.
    if (unresolvedConflict) {
      toast("Some labels changed somewhere else. Reapply your changes or keep the latest first.", { error: true });
      labels.scrollIntoView({ block: "start" });
      return;
    }
    // saveLabels also saves edits typed while it was saving, so the draft isn't promoted without them.
    if (labelsDirty && !(await saveLabels())) return;
    await post(`/api/garments/${id}/save`);
    g = await get(`/api/garments/${id}`);
    if (!isCurrent()) return;
    redraw();
    const next = (await get("/api/garments?status=draft")).find((x) => x.id !== id);
    if (!isCurrent()) return;
    await dialog({
      title: "Saved to your wardrobe",
      actions: [
        { label: "Add another", value: () => isCurrent() && ctx.go("#/wardrobe?add=1") },
        next ? { label: "Next to review", value: () => isCurrent() && ctx.go(`#/wardrobe/${next.id}`) } : null,
        { label: "Style this piece", primary: true, value: () => isCurrent() && ctx.go(`#/designer?pin=${id}`) },
      ].filter(Boolean),
    });
  }

  function drawProgress() {
    const jobs = g.jobs.filter(isPhotoJob);
    const live = jobs.find((j) => LIVE_JOB.has(j.status));
    // A failed revision next to a usable photo is explained in the photo panel, which has its own next steps.
    const usable = g.revisions.some((r) => r.status === "ready" || r.status === "approved");
    // Jobs come newest first, and an old failure that a later job got past no longer matters.
    const failed = !live && jobs[0]?.status === "failed" && !(jobs[0].kind === "revise" && usable) ? jobs[0] : null;
    const step = live ? catalogProgress(live) : null;
    clear(progress,
      live ? h("div", { class: "notice job-progress", role: "status" },
        h("div", { class: "spread" },
          h("span", null, h("span", { class: "spinner", "aria-hidden": "true" }), " ", step.text),
          h("span", { class: "small muted" }, `${step.percent}%`)),
        h("div", { class: "progress-bar", role: "progressbar", "aria-label": "Catalog photo progress", "aria-valuemin": "0", "aria-valuemax": "100", "aria-valuenow": String(step.percent) },
          h("span", { style: `width: ${step.percent}%` })),
        h("span", { class: "small muted" }, g.status === "draft" ? "You can leave this page. It'll be in the wardrobe when it's done." : "You can leave this page.")) : null,
      failed ? h("div", { class: "notice warn" },
        h("span", { class: "eyebrow" }, "Processing stopped"),
        h("p", null, failed.error || "The photo couldn't be processed."),
        h("div", { class: "row" },
          h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/retry`); await reload(); poll(); }) }, "Retry"),
          h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/use-original`); await reload(); }) }, "Keep the original"))) : null);
  }

  function drawPhotos() {
    photos.hidden = !g.original && !g.revisions.length;
    if (photos.hidden) { clear(photos); return; }
    const visible = g.revisions.filter((r) => ["pending", "ready", "approved"].includes(r.status));
    const current = visible.find((r) => r.status === "ready") ?? visible.find((r) => r.status === "pending") ?? visible.find((r) => r.status === "approved");
    const approved = g.revisions.find((r) => r.status === "approved");
    const shown = showing ?? (current?.image || current?.status === "pending" ? "draft" : "original");
    const compareBox = h("div", { class: "review", dataset: { show: shown } },
      h("figure", { class: "original" },
        frame(g.original, "Original photo", { zoomable: true }),
        h("figcaption", null, h("span", null, "Original"), g.useOriginal ? h("strong", null, "In use") : null)),
      h("figure", { class: "draft" },
        current?.image ? frame(current.image, `Catalog photo, version ${current.number}`, { zoomable: true })
          : h("div", { class: "frame" }, h("span", { class: "frame-empty" }, current?.status === "pending" ? "Making this version…" : "No catalog photo yet")),
        h("figcaption", null,
          h("span", null, current?.number > 1 ? `Version ${current.number}` : "Catalog photo", REVISION_METHOD[current?.method] ? ` · ${REVISION_METHOD[current.method]}` : ""),
          current?.status === "approved" && !g.useOriginal ? h("strong", null, "In use") : current?.status === "pending" ? h("span", null, "In progress") : null)));

    const toggle = h("div", { class: "review-toggle row", role: "group", "aria-label": "Show" },
      ["original", "draft"].map((k) => h("button", { type: "button", class: shown === k ? "primary small-btn" : "secondary small-btn", "aria-pressed": String(shown === k),
        onclick: () => { showing = k; drawPhotos(); } }, k === "original" ? "Original" : "Catalog")));

    const ready = current?.status === "ready" ? current : null;
    const lastFailed = g.revisions[0]?.status === "failed" ? g.revisions[0] : null;
    const making = current?.status === "pending" || g.jobs.some((j) => isPhotoJob(j) && LIVE_JOB.has(j.status));
    const redo = act(async () => {
      await post(`/api/garments/${id}/catalog/redo`, { requestId: uuid() });
      await reload();
      poll();
    });
    const instruction = h("input", { type: "text", name: "instruction", placeholder: "For example: sleeves folded in, truer navy" });
    const presentation = select("presentation", [{ value: "flat", label: "Flat lay" }, { value: "shaped", label: "Gently shaped" }], current?.presentation ?? g.presentation ?? "flat");

    const decide = (decision) => act(async () => {
      // Decide against the version on screen. If it moved on, show the current one before asking again.
      try {
        await post(`/api/garments/${id}/revisions/${ready.id}/${decision}?number=${ready.number}&version=${g.version}`);
      } catch (err) {
        if (err.status === 409) await reload();
        throw err;
      }
      await reload();
    });

    clear(photos,
      h("div", { class: "panel-head" }, h("h2", { id: "photo-h" }, "Photo"),
        approved && approved !== current ? h("span", { class: "small muted" }, `Version ${approved.number} is in use`) : null),
      toggle, compareBox,
      current?.notes ? h("p", { class: "small muted mt-3" }, current.notes) : null,
      current?.status === "approved" && !g.useOriginal && current.method !== "cleanup" ? h("div", { class: "row mt-3" },
        h("span", { class: "small muted" }, "Applied automatically after it passed the checks."),
        h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/use-original`); await reload(); }) }, "Use original")) : null,
      lastFailed?.error ? h("p", { class: "small mt-3", role: "status" }, `Version ${lastFailed.number} couldn't be made. ${failureReason(lastFailed.error)}`) : null,
      ready ? h("div", { class: "stack mt-4" },
        h("div", { class: "row" },
          h("button", { class: "primary", type: "button", onclick: decide("approve") }, `Approve version ${ready.number}`),
          h("button", { class: "secondary", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/use-original`); await reload(); }) }, "Use original"),
          h("button", { class: "quiet", type: "button", onclick: decide("discard") }, "Discard")),
        disclosure("revise-panel", "Ask for a different version", reviseState, null, h("form", { class: "stack", onsubmit: act(async (e) => {
          const text = instruction.value.trim();
          if (!text && presentation.value === (ready.presentation ?? "flat")) { toast("Say what should change.", { error: true }); return; }
          const body = { instruction: text || `Switch to ${presentation.value === "flat" ? "a flat lay" : "a shaped presentation"}`, presentation: presentation.value };
          const key = JSON.stringify([ready.id, body.instruction, body.presentation]);
          if (revisionIntent?.key !== key) revisionIntent = { key, requestId: uuid() };
          await post(`/api/garments/${id}/revisions`, { ...body, requestId: revisionIntent.requestId });
          revisionIntent = null;
          instruction.value = "";
          reviseState.open = false;
          await reload();
          poll();
        }) },
          h("div", { class: "form-grid" },
            h("label", { class: "field wide" }, h("span", null, "Ask for a revision"), instruction),
            field("Presentation", presentation)),
          h("div", null, h("button", { class: "secondary", type: "submit" }, "Revise"))))) : null,
      !ready && !making ? h("div", { class: "row mt-3" },
        !current && !g.useOriginal ? h("button", { class: "secondary", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/use-original`); await reload(); }) }, "Use original") : null,
        h("button", { class: "quiet", type: "button", onclick: redo }, "Redo catalog photo")) : null,
      g.revisions.length > 1 ? h("section", { class: "subsection" },
        h("h3", { class: "subsection-title" }, "Version history"),
        h("ul", { class: "revisions" }, g.revisions.map((r) => h("li", null,
          h("span", null, `Version ${r.number}: ${r.instruction}`),
          h("span", { class: "muted" }, REVISION_STATUS[r.status] ?? cap(r.status)),
          r.error ? h("span", { class: "muted small revision-error" }, failureReason(r.error)) : null,
          // An earlier version with a photo can come back in one tap.
          r.status === "superseded" && r.image && !making ? h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
            await post(`/api/garments/${id}/revisions/${r.id}/approve?number=${r.number}&version=${g.version}`);
            await reload();
          }) }, "Use this version") : null)))) : null);
  }

  // "Where it's from": the shop's listing and the purchase match in one place, with one link box and one status line.
  function drawShop() {
    const id_ = g.identification;
    const images = g.listingImages ?? [];
    const usingListing = g.imageSource === "listing";
    const state = sourceStatus(g);
    const picked = images.find((i) => i.id === listingPick) ?? images.find((i) => i.chosen) ?? images[0];
    const host = hostOf(picked?.sourceUrl);
    // A confirmed match is one line. The link box, search and tag photo only matter while there's no answer yet.
    const matched = id_.matchStatus === "confirmed" && !!id_.retailerUrl;
    const showLink = !matched || relinkOpen;
    const reason = id_.matchReason && id_.matchReason !== "From your link." ? id_.matchReason : null;
    const evidence = (id_.evidence ?? []).filter((e) => !(matched && e.url === id_.retailerUrl));

    const find = (productUrl) => act(() => findListing({ productUrl }));
    const link = h("input", { type: "url", name: "productUrl", id: "product-url", placeholder: "https://", autocomplete: "off", maxlength: LIMITS.link });
    clearOnInput(link);
    // The size question and Cloakroom's own question can already offer a tag photo; one button is enough.
    const offersTag = (options) => (options ?? []).some((o) => sizeChoice(o).value === "tag");
    const sizeOffersTag = offersTag(g.sizeQuestion?.options);
    const tagOffered = sizeOffersTag || (!!id_.question && offersTag(id_.options));
    const idOptions = (id_.options ?? []).filter((o) => !(sizeOffersTag && sizeChoice(o).value === "tag"));
    const answer = h("input", { type: "text", name: "answer", id: "answer", class: "field-grow", placeholder: "Type your answer" });

    clear(shop,
      h("div", { class: "panel-head" }, h("h2", { id: "shop-h" }, "Where it's from"),
        usingListing ? h("span", { class: "small muted" }, "Shop photo in use") : null),
      matched
        ? h("p", { class: "listing-status", role: "status" }, "Bought from ",
            h("a", { class: "tap-link", href: id_.retailerUrl, target: "_blank", rel: "noopener noreferrer" }, id_.retailerTitle || hostOf(id_.retailerUrl) || "the shop"),
            reason ? h("span", { class: "small muted" }, ` · ${reason}`) : null,
            // The link is settled, but the shop's photos may still be loading, or the page couldn't be read.
            state.searching || state.failed || ["question", "not-found"].includes(g.listingStatus)
              ? h("span", { class: "small muted listing-note" }, state.searching ? [h("span", { class: "spinner", "aria-hidden": "true" }), " Looking for the shop's photos…"]
                : state.failed ? state.text : g.listingNote) : null)
        : [h("p", { class: "listing-status", role: "status" }, state.searching ? [h("span", { class: "spinner", "aria-hidden": "true" }), " "] : null, state.text),
          id_.retailerUrl ? h("p", null, h("a", { class: "tap-link", href: id_.retailerUrl, target: "_blank", rel: "noopener noreferrer" }, id_.retailerTitle || hostOf(id_.retailerUrl) || "Shop page"),
            reason ? h("span", { class: "small muted" }, ` · ${reason}`) : null) : null],

      id_.question ? h("div", { class: "notice my-3" },
        h("span", { class: "eyebrow" }, "Question"),
        h("p", null, id_.question),
        idOptions.length ? h("div", { class: "options mt-3" }, idOptions.map(optionButton)) : null,
        h("form", { class: "row mt-3", onsubmit: act(async () => {
          if (!answer.value.trim()) return;
          g = await post(`/api/garments/${id}/answer`, { answer: answer.value.trim() });
          redraw();
        }) }, h("label", { class: "sr", for: "answer" }, "Your answer"), answer, h("button", { class: "secondary", type: "submit" }, "Answer")),
        h("p", { class: "small mt-2" }, h("a", { class: "tap-link", href: `#/stylist?context=${id}` }, "Talk it through with the stylist"))) : null,

      images.length ? h("div", { class: "listing-grid", role: "group", "aria-label": "Shop photos" }, images.map((img, n) =>
        h("button", { type: "button", class: "listing-pick", "aria-pressed": String(img === picked), "aria-label": `Shop photo ${n + 1}${usingListing && img.chosen ? ", in use" : ""}`,
          onclick: () => { listingPick = img.id; drawShop(); } },
          frame(img.image, ""),
          usingListing && img.chosen ? h("span", { class: "listing-badge" }, "In use") : null))) : null,
      images.length || usingListing ? h("div", { class: "row listing-actions" },
        images.length ? h("button", { class: "primary small-btn", type: "button", disabled: usingListing && picked?.chosen, onclick: act(async () => {
          g = await post(`/api/garments/${id}/listing/use`, { assetId: picked.id });
          if (isCurrent()) redraw();
        }) }, "Use this photo") : null,
        usingListing ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
          g = await post(`/api/garments/${id}/listing/use-photo`);
          if (isCurrent()) redraw();
        }) }, "Use my photo") : null,
        picked?.sourceUrl ? h("a", { class: "small tap-link", href: picked.sourceUrl, target: "_blank", rel: "noopener noreferrer" }, host ? `Open on ${host}` : "Open the shop's page") : null) : null,

      showLink ? h("form", { class: "listing-link", novalidate: true, onsubmit: (e) => {
        const value = link.value.trim();
        if (!checkFields([[link, checkLink(value, { required: true })]])) { e.preventDefault(); return; }
        return find(value)(e);
      } },
        h("label", { class: "field" }, h("span", null, "Product link"), link),
        h("div", { class: "row" },
          h("button", { class: "secondary small-btn", type: "submit" }, "Use this link"),
          state.searching || matched ? null : h("button", { class: "quiet small-btn", type: "button", onclick: find(null) }, state.searched ? "Search again" : "Search for it"),
          tagOffered || matched ? null : h("button", { class: "quiet small-btn", type: "button", onclick: act(addTagPhoto) }, "Add a tag photo"))) : null,
      showLink || (id_.question && idOptions.some((o) => o.startsWith("link|"))) ? null : h("div", { class: "row" }, h("button", { class: "quiet small-btn", type: "button", onclick: () => { relinkOpen = true; drawShop(); document.getElementById("product-url")?.focus(); } }, "Use a different link")),

      evidence.length ? h("ul", { class: "evidence" }, evidence.map((e) => h("li", null,
        h("div", { class: "spread" },
          h("strong", null, e.title || e.retailer || EVIDENCE_KINDS[e.kind] || "Shop page"),
          e.status === "rejected" ? h("span", { class: "small muted" }, "Not a match") : null),
        h("div", { class: "small muted" }, [e.retailer, e.sku && `SKU ${e.sku}`, e.color, e.size && `size ${e.size}`, e.orderDate && `ordered ${shortDate(e.orderDate)}`].filter(Boolean).join(" · ")),
        e.notes && e.notes !== "Link you gave." ? h("div", { class: "small" }, e.notes) : null,
        h("div", { class: "row" },
          e.url ? h("a", { class: "small tap-link", href: e.url, target: "_blank", rel: "noopener noreferrer" }, "Open link") : null,
          e.image ? h("button", { class: "quiet small-btn", type: "button", onclick: () => dialog({ title: e.title || EVIDENCE_KINDS[e.kind] || "Photo", wide: true, body: [frame(e.image, e.title || EVIDENCE_KINDS[e.kind] || "Photo")] }) }, "View image") : null,
          id_.matchStatus !== "confirmed" ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { g = await post(`/api/garments/${id}/match/${e.id}`); redraw(); }) }, "This is mine") : null)))) : null,

      id_.matchStatus === "unchecked" || id_.question ? h("div", { class: "row" }, h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
        g = await post(`/api/garments/${id}/skip-identification`);
        redraw();
      }) }, "Don't look it up")) : null,

      receipts.el);
  }

  // Free sources only: the link, the shop's own site search and archive.org. The paid web search runs only when the
  // person answers "Search the web for it", which goes through the answer endpoint so it can ask for the brand first.
  async function findListing({ productUrl = null } = {}) {
    const key = JSON.stringify([productUrl ?? ""]);
    if (findIntent?.key !== key) findIntent = { key, requestId: uuid() };
    const body = { requestId: findIntent.requestId };
    if (productUrl) body.productUrl = productUrl;
    const res = await post(`/api/garments/${id}/listing/find`, body);
    findIntent = null;
    g = res?.garment ?? await get(`/api/garments/${id}`);
    if (isCurrent()) redraw();
  }

  async function addTagPhoto() {
    const files = await pickFiles({ multiple: false });
    if (!files.length) return;
    const form = new FormData();
    form.append("kind", "tag");
    form.append("file", files[0]);
    // A rejected photo throws through to act(), which shows the api's reason; only a stored one is announced.
    g = await upload(`/api/garments/${id}/evidence`, form);
    if (!isCurrent()) return;
    toast("Tag photo added.");
    redraw();
  }

  // Options are "value|label". Shop candidates point at url evidence, which carries the product's title, price and picture.
  // In the "nothing found" follow-up, link and tag open the link box or the photo picker here; web and skip are answers.
  function optionButton(o) {
    const bar = o.indexOf("|");
    const value = bar < 0 ? o : o.slice(0, bar);
    const label = bar < 0 ? o : o.slice(bar + 1);
    if (value === "link") return h("button", { class: "secondary small-btn", type: "button", onclick: () => {
      // With a confirmed link the box is folded away behind "Use a different link".
      if (!shop.querySelector("#product-url")) { relinkOpen = true; drawShop(); }
      const input = shop.querySelector("#product-url");
      input?.scrollIntoView({ block: "center" });
      input?.focus();
    } }, label);
    if (value === "tag") return h("button", { class: "secondary small-btn", type: "button", onclick: act(addTagPhoto) }, label);
    const ev = g.identification.evidence?.find((e) => e.id === value);
    const answer = act(async () => { g = await post(`/api/garments/${id}/answer`, { answer: o }); if (isCurrent()) redraw(); });
    if (!ev) return h("button", { class: "secondary small-btn", type: "button", onclick: answer }, label);
    const image = ev.image ?? (ev.imageUrl?.startsWith("/") ? ev.imageUrl : null);
    return h("button", { class: "listing-option", type: "button", onclick: answer },
      image ? frame(image, "") : null,
      h("span", { class: "stack" },
        h("strong", null, ev.title || label),
        h("span", { class: "small muted" }, [ev.price, ev.retailer ?? hostOf(ev.url)].filter(Boolean).join(" · "))));
  }

  // "What size is it?" on a draft whose size is still unknown. A size chip saves straight away; typing a size and
  // pressing Save size covers anything else. Fit is asked afterwards and stays optional.
  const FITS = [["good", "Fits well"], ["small", "Too small"], ["large", "Too big"]];
  const saveSize = async (choice, fit) => {
    const body = sizeAnswer(choice, fit);
    if (!body) return;
    g = await post(`/api/garments/${id}/size`, body);
    if (!isCurrent()) return;
    sizeSaved = body.size && !fit ? choice : null;
    if (body.unsure) toast("We won't ask again.");
    redraw({ except: ["size", "fit"] });
  };

  function drawSizeQuestion() {
    const q = g.sizeQuestion;
    if (!q && sizeSaved && !g.fit) {
      clear(sizing, h("section", { class: "notice size-question", "aria-labelledby": "size-q" },
        h("p", { id: "size-q" }, h("strong", null, `Size ${sizeSaved.label} saved.`), " How does it fit?"),
        h("div", { class: "options mt-3" },
          FITS.map(([value, label]) => h("button", { class: "secondary small-btn", type: "button", onclick: act(() => saveSize(sizeSaved, value)) }, label)),
          h("button", { class: "quiet small-btn", type: "button", onclick: () => { sizeSaved = null; drawSizeQuestion(); } }, "Skip")),
        h("p", { class: "small muted mt-2" }, "Used for size advice.")));
      return;
    }
    if (!q) { sizeSaved = null; clear(sizing); return; }
    const sizeInput = h("input", { type: "text", id: "size-answer", name: "size", maxlength: 40, autocomplete: "off", placeholder: "e.g. M, 32x30, UK 10", class: "field-grow" });
    const quick = q.options.map((o) => {
      const choice = sizeChoice(o);
      if (choice.kind === "tag") return h("button", { class: "secondary small-btn", type: "button", onclick: act(addTagPhoto) }, choice.label);
      if (choice.kind === "unsure") return h("button", { class: "quiet small-btn", type: "button", onclick: act(() => saveSize(choice)) }, choice.label);
      return h("button", { class: "secondary small-btn", type: "button", "aria-label": `Size ${choice.label}`, onclick: act(() => saveSize(choice)) }, choice.label);
    });
    clear(sizing, h("section", { class: "notice size-question", "aria-labelledby": "size-q" },
      h("span", { class: "eyebrow" }, "Question"),
      h("p", { id: "size-q" }, q.question),
      h("form", { class: "stack mt-3", onsubmit: act(async () => {
        const value = sizeInput.value.trim();
        if (!checkFields([[sizeInput, value ? null : "Type the size, or choose Not sure."]])) return;
        await saveSize({ kind: "size", value, label: value });
      }) },
        h("div", { class: "options" }, quick),
        h("div", { class: "row" }, h("label", { class: "sr", for: "size-answer" }, "Another size"), sizeInput, h("button", { class: "secondary", type: "submit" }, "Save size")))));
  }

  // `edits` are unsaved values from a form drawn from `from`. Fields nobody else changed are carried over quietly;
  // fields that also changed on the server are offered back instead of overwriting the newer value.
  function drawLabels({ edits = null, from = null } = {}) {
    labelsDirty = false;
    const unknown = new Set(g.unknownFields ?? []);
    const confirmed = new Set(g.confirmedFields ?? []);
    const text = (name, placeholder) => h("input", { type: "text", name, value: g[name] ?? "", maxlength: GARMENT_MAX[name] ?? 100, placeholder: unknown.has(name) ? "Unknown" : placeholder ?? "", class: unknown.has(name) ? "unknown" : null });
    const chips = (name, values, labelOf = cap) => h("div", { class: "chips", role: "group", "aria-label": FIELD_LABELS[name] },
      values.map((v) => h("label", { class: "chip" }, h("input", { type: "checkbox", name, value: v, checked: (g[name] ?? []).includes(v) }), h("span", null, labelOf(v)))));
    const status = h("p", { class: "status-text", role: "status" });
    // Less-used labels sit behind a toggle. They're still in the form, so saving includes them; a pending edit to one opens it.
    const extra = ["fabric", "styleCode", "seasons", "occasions", "notes"];
    if (extra.some((k) => (edits && k in edits) || k in heldConflicts)) moreLabels.open = true;
    const form = h("form", { class: "stack", oninput: () => { labelsDirty = true; status.textContent = "Unsaved changes"; } },
      h("div", { class: "form-grid label-grid" },
        field("Name", text("name", "e.g. Blue striped oxford")),
        field("Category", select("category", ["", ...ALL_CATEGORIES], g.category === "unknown" ? "" : g.category)),
        field("Color", text("color")),
        field("Pattern", text("pattern", "solid, striped, check…")),
        field("Formality", select("formality", ["", ...FORMALITY], g.formality ?? "")),
        field("Brand", text("brand")),
        field("Size", text("size")),
        h("fieldset", { class: "field wide fit-field" }, h("legend", null, "How does it fit?"),
          h("div", { class: "fit-choice chips", role: "radiogroup", "aria-label": "Fit" },
            [["good", "Fits well"], ["small", "Too small"], ["large", "Too big"], ["", "Not sure"]].map(([v, l]) => h("label", { class: "chip" },
              h("input", { type: "radio", name: "fit", value: v, checked: (g.fit ?? "") === v }), h("span", null, l)))),
          h("input", { type: "text", name: "fitNotes", maxlength: GARMENT_MAX.fitNotes, value: g.fitNotes ?? "", placeholder: "Notes, e.g. sleeves a little long", "aria-label": "Fit notes" }),
          h("span", { class: "hint" }, "Pieces that fit well count toward your sizes. ", h("a", { class: "tap-link", href: "#/sizes" }, "See your sizes"))),
        h("div", { class: "wide" }, disclosure("label-more", "Fabric, seasons, occasions and notes", moreLabels, "form-grid label-grid",
          field("Fabric", text("fabric")),
          field("Style code", text("styleCode")),
          h("div", { class: "field wide" }, h("span", null, "Seasons"), chips("seasons", SEASONS)),
          h("div", { class: "field wide" }, h("span", null, "Occasions"), chips("occasions", occasions.map((o) => o.key), (k) => occasions.find((o) => o.key === k)?.label ?? k)),
          h("label", { class: "field wide" }, h("span", null, "Notes"), h("textarea", { name: "notes", rows: 2, maxlength: GARMENT_MAX.notes, value: g.notes ?? "" }))))),
      h("div", { class: "row" }, h("button", { class: "secondary", type: "submit" }, "Save labels"), status));
    form.addEventListener("submit", act(() => saveLabels()));
    baseG = g;
    baseForm = formValues(form);

    const carried = {};
    // Earlier conflicts survive redraws until the person picks, unless the latest copy already has their value.
    const now = valuesOf(g);
    const conflicts = Object.fromEntries(Object.entries(heldConflicts).filter(([k, v]) => !same(v, now[k])));
    if (edits) {
      const before = valuesOf(from ?? g);
      for (const [k, v] of Object.entries(edits)) {
        if (same(v, now[k])) { delete conflicts[k]; continue; }
        if (same(before[k], now[k]) && !(k in conflicts)) carried[k] = v;
        else conflicts[k] = v;
      }
    }
    const markDirty = () => { labelsDirty = true; status.textContent = "Unsaved changes"; };
    if (Object.keys(carried).length) { fillForm(form, carried); markDirty(); }
    heldConflicts = conflicts;
    unresolvedConflict = Object.keys(conflicts).length > 0;
    const resolve = () => { heldConflicts = {}; unresolvedConflict = false; conflictBox.remove(); };
    const conflictBox = Object.keys(conflicts).length ? h("div", { class: "notice warn mb-4", role: "alert" },
      h("span", { class: "eyebrow" }, "Changed somewhere else"),
      h("p", null, "These labels changed since you started editing, so the form shows the latest. Your unsaved values:"),
      h("ul", null, Object.entries(conflicts).map(([k, v]) => h("li", null, h("strong", null, EDIT_LABELS[k] ?? k), `: ${showValue(k, v)}`))),
      h("div", { class: "row" },
        h("button", { class: "secondary small-btn", type: "button", onclick: () => { fillForm(form, conflicts); markDirty(); resolve(); } }, "Reapply my changes"),
        h("button", { class: "quiet small-btn", type: "button", onclick: resolve }, "Keep the latest"))) : null;

    const suggestions = g.suggestions ?? [];
    const filled = autoFillNote(g.autoFilled, FIELD_LABELS);
    clear(labels,
      h("div", { class: "panel-head" }, h("h2", { id: "labels-h" }, "Labels"),
        confirmed.size ? h("span", { class: "small muted" }, `You confirmed ${[...confirmed].map((f) => (FIELD_LABELS[f] ?? f).toLowerCase()).join(", ")}`) : null),
      filled ? h("p", { class: "autofill small muted mb-3", role: "status" },
        h("span", null, `Filled in automatically: ${filled}`), " · ",
        h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
          const fields = (g.autoFilled ?? []).map((a) => a.field);
          g = await post(`/api/garments/${id}/autofill/undo`, {});
          if (isCurrent()) { toast("Put back what was there before."); redraw({ except: fields }); }
        }) }, "Undo")) : null,
      // Only findings that differ from a value the person set wait here.
      suggestions.length ? h("div", { class: "notice mb-4" },
        h("div", { class: "spread" }, h("span", { class: "eyebrow" }, "Different from what you set"),
          h("button", { class: "quiet small-btn", type: "button", onclick: accept(suggestions.map((s) => s.field)) }, "Accept all")),
        suggestions.map((s) => h("div", { class: "suggestion" },
          h("span", null, h("strong", null, FIELD_LABELS[s.field] ?? s.field), ": ", s.value,
            h("span", { class: "small muted" }, SUGGESTION_SOURCES[s.source] ? ` · ${SUGGESTION_SOURCES[s.source]}` : "")),
          h("button", { class: "secondary small-btn", type: "button", onclick: accept([s.field]) }, "Use")))) : null,
      conflictBox,
      form);
  }

  // Accepting a suggestion replaces that field only; other unsaved edits stay in the form.
  const accept = (fields) => act(async () => {
    g = await post(`/api/garments/${id}/suggestions/accept`, { fields });
    if (isCurrent()) redraw({ except: fields });
  });

  // One label save at a time, so the next one is checked against the version the previous one left behind.
  const inTurn = serialized();
  // Edits typed while a save is in flight are saved next, and "Labels saved" only shows once nothing is left unsaved.
  const saveLabels = () => inTurn(async () => {
    const changed = !!pendingEdits();
    for (let attempt = 0; attempt < 3; attempt++) {
      if (!(await saveLabelsNow())) return false;
      if (!isCurrent()) return true;
      if (!pendingEdits()) {
        if (changed) toast("Labels saved.");
        return true;
      }
    }
    toast("Your latest label changes aren't saved yet. Save labels again.", { error: true });
    return false;
  });

  // Returns true once the edits are saved (or there were none), false when they conflict with a newer copy.
  async function saveLabelsNow() {
    const edits = pendingEdits();
    if (!edits) {
      labelsDirty = false;
      return true;
    }
    const from = baseG;
    // What this save sends. Anything typed while it's in flight differs from this and is kept on top of the reply.
    const sent = formValues(labelForm());
    const typedSince = () => {
      const form = labelForm();
      if (!form) return null;
      const now = formValues(form);
      const newer = Object.fromEntries(Object.keys(now).filter((k) => !same(now[k], sent[k])).map((k) => [k, now[k]]));
      return Object.keys(newer).length ? newer : null;
    };
    const conflict = async () => {
      g = await get(`/api/garments/${id}`);
      if (!isCurrent()) return false;
      drawAll({ keepLabels: true });
      drawLabels({ edits: pendingEdits() ?? edits, from });
      toast("This piece changed somewhere else. Check the labels, then save again.", { error: true });
      return false;
    };
    // The page may already know about a newer copy from polling.
    const before = valuesOf(from);
    const latest = valuesOf(g);
    if (Object.keys(edits).some((k) => !same(before[k], latest[k]))) return conflict();

    // Only the fields this person changed are sent, so untouched labels aren't marked as confirmed.
    const body = { expectedVersion: from.version };
    for (const [k, v] of Object.entries(edits)) if (!(k === "category" && !v)) body[k] = v;
    try {
      await patch(`/api/garments/${id}`, body);
    } catch (e) {
      if (e.status === 409) return conflict();
      throw e;
    }
    g = await get(`/api/garments/${id}`);
    if (!isCurrent()) return true;
    const newer = typedSince();
    if (newer) {
      drawAll({ keepLabels: true });
      drawLabels({ edits: newer, from: g });
    } else drawAll();
    return true;
  }

  function drawMore() {
    const viewFile = async () => {
      const files = await pickFiles({ multiple: false });
      if (!files.length) return;
      const view = await dialog({
        title: "Which view is this?",
        body: [h("p", { class: "muted" }, "Extra photos help identify the piece. The catalog photo still uses the front.")],
        actions: ["back", "label", "detail"].map((v) => ({ label: cap(v), value: v })),
      });
      if (!view) return;
      const form = new FormData();
      form.append("photo", files[0]);
      form.append("view", view);
      await busy(null, async () => { g = await upload(`/api/garments/${id}/views`, form); if (isCurrent()) redraw(); });
    };
    clear(more,
      h("h2", { id: "more-h" }, "More"),
      h("div", { class: "views mb-4" },
        g.views.map((v) => h("figure", { class: "stack gap-1" }, frame(v.url, `${cap(v.view ?? "photo")} view`, { zoomable: true }),
          h("figcaption", { class: "small muted" }, v.main ? "Main photo" : cap(v.view ?? "photo")),
          v.main ? null : h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
            if (!(await confirmAction("Make this the main photo?", "Catalog photos are made from it from now on. The current main photo stays as an extra photo."))) return;
            g = await post(`/api/garments/${id}/views/${v.id}/promote`, { previousIsGenerated: false });
            if (isCurrent()) redraw();
            toast("Main photo changed.");
          }) }, "Make main photo"))),
        h("button", { class: "secondary small-btn self-center", type: "button", onclick: viewFile }, "Add a photo")),
      h("dl", { class: "facts mb-4" },
        h("dt", null, "Worn"), h("dd", null, g.wearCount ? `${g.wearCount} times${g.lastWornAt ? `, last ${shortDate(g.lastWornAt)}` : ""}` : "Not logged yet"),
        h("dt", null, "In outfits"), h("dd", null, g.outfitCount ?? 0),
        h("dt", null, "Added"), h("dd", null, shortDate(g.createdAt))),
      h("div", { class: "row" },
        h("a", { class: "secondary small-btn", href: `#/stylist?context=${id}` }, "Ask the stylist"),
        h("a", { class: "secondary small-btn", href: `#/compare?ids=${id}` }, "Compare"),
        g.status === "archived"
          ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/restore`); await reload(); }) }, "Restore")
          : g.status === "active" ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/archive`); toast("Archived."); await reload(); }) }, "Archive") : null,
        h("button", { class: "danger small-btn", type: "button", onclick: act(async () => {
          if (!(await confirmAction("Delete this garment?", "It moves to Recently deleted with its photos for 30 days. Outfits and trips leave it out unless you restore it."))) return;
          await del(`/api/garments/${id}?confirm=true`);
          toast("Moved to Recently deleted.");
          labelsDirty = false; unresolvedConflict = false; heldConflicts = {};
          if (isCurrent()) ctx.go("#/wardrobe");
        }) }, "Delete")));
  }

  // The garment's own measurements for the size owned. Unsaved typing survives the page's background refreshes.
  let measuresDirty = false;
  function drawMeasures() {
    if (measuresDirty) return;
    const guide = g.measureGuide ?? { names: [] };
    if (!guide.names.length) {
      clear(measures);
      measures.hidden = true;
      return;
    }
    measures.hidden = false;
    const saved = Object.fromEntries((g.measurements ?? []).map((m) => [m.name, m]));
    const inputs = guide.names.map((n) => [n.name, h("input", { type: "text", name: `measure-${n.name}`, maxlength: 60, value: saved[n.name]?.value ?? "", placeholder: n.placeholder })]);
    const fromShop = (g.measurements ?? []).filter((m) => m.source === "listing").map((m) => m.name);
    clear(measures,
      h("div", { class: "panel-head" }, h("h2", { id: "measures-h" }, "Measurements")),
      h("p", { class: "small muted mb-3" }, "From the retailer's size chart for your size, or measured flat."),
      h("p", { class: "small muted mb-3" }, `Size label: ${guide.sizeMeaning}`),
      fromShop.length ? h("p", { class: "small muted mb-3" }, `From the shop's size chart: ${fromShop.join(", ")}.`) : null,
      h("form", { class: "stack", oninput: () => { measuresDirty = true; }, onsubmit: act(async () => {
        // Values the person didn't touch keep where they came from; the API compares them.
        const measurements = [
          ...(g.measurements ?? []).filter((m) => !guide.names.some((n) => n.name === m.name)),
          ...inputs.map(([name, input]) => ({ name, value: input.value.trim() })).filter((m) => m.value),
        ].map(({ name, value }) => ({ name, value }));
        try {
          g = await patch(`/api/garments/${id}`, { measurements, expectedVersion: g.version });
        } catch (err) {
          if (err.status === 409) { measuresDirty = false; await reload(); }
          throw err;
        }
        measuresDirty = false;
        if (isCurrent()) { redraw(); toast("Measurements saved."); }
      }) },
        h("div", { class: "form-grid" }, inputs.map(([name, input]) => field(cap(name), input))),
        h("div", { class: "row" }, h("button", { class: "primary", type: "submit" }, "Save measurements"))));
  }

  function drawAll({ keepLabels = false } = {}) {
    drawHead();
    drawProgress();
    drawPhotos();
    drawSizeQuestion();
    drawShop();
    if (!keepLabels) drawLabels();
    drawMeasures();
    drawMore();
    ways.update(g);
    poll();
  }

  drawAll();
  setLeaveGuard(() => !!pendingEdits() || unresolvedConflict || measuresDirty);
  return () => clearTimeout(timer);
}

// Worker errors start with "Couldn't make a catalog photo:", which the screen already says.
const failureReason = (error) => {
  const rest = error.replace(/^Couldn't make a catalog photo:\s*/i, "");
  return rest.charAt(0).toUpperCase() + rest.slice(1);
};
