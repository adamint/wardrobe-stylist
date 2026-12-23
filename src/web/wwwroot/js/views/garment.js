import { get, post, patch, del, upload } from "../api.js";
import {
  h, clear, frame, act, busy, toast, dialog, confirmAction, field, select, cap, describe, shortDate, uuid,
  ALL_CATEGORIES, FORMALITY, SEASONS, SLOT_LABELS,
} from "../ui.js";
import { pickFiles } from "../upload.js";
import { browse } from "./wardrobe.js";

const LIVE_JOB = new Set(["queued", "running"]);
const FIELD_LABELS = { name: "Name", category: "Category", color: "Colour", pattern: "Pattern", formality: "Formality", seasons: "Seasons", occasions: "Occasions", brand: "Brand", fabric: "Fabric", size: "Size", styleCode: "Style code" };

export async function render(root, { params: [id], ctx, isCurrent }) {
  const occasions = await ctx.loadOccasions();
  let g = await get(`/api/garments/${id}`);
  let labelsDirty = false;
  let showing = "draft";
  let timer;

  const wide = matchMedia("(min-width: 1080px)").matches;
  const inspect = h("div", { class: "inspect" });
  const browseBox = h("div", { class: "browse" });
  clear(root, h("div", { class: "split inspecting" }, browseBox, inspect));
  if (wide) browse(id).then((grid) => { if (isCurrent()) clear(browseBox, grid); }).catch(() => {});

  const head = h("div");
  const progress = h("div");
  const photos = h("section", { class: "panel", "aria-labelledby": "photo-h" });
  const identify = h("section", { class: "panel", "aria-labelledby": "id-h" });
  const labels = h("section", { class: "panel", "aria-labelledby": "labels-h" });
  const more = h("section", { class: "panel", "aria-labelledby": "more-h" });
  clear(inspect, h("div", { class: "garment-page" }, head, progress, photos, identify, labels, more));

  const reload = async () => {
    g = await get(`/api/garments/${id}`);
    drawAll();
  };

  const busyWork = () => g.jobs.some((j) => LIVE_JOB.has(j.status)) || g.revisions.some((r) => r.status === "pending");
  const signature = () => JSON.stringify([g.version, g.jobs.map((j) => j.status), g.revisions.map((r) => r.status), g.suggestions.length]);

  const poll = () => {
    clearTimeout(timer);
    if (!busyWork()) return;
    timer = setTimeout(async () => {
      if (!isCurrent()) return;
      try {
        const before = signature();
        g = await get(`/api/garments/${id}`);
        if (signature() !== before) drawAll({ keepLabels: labelsDirty });
      } catch { /* keep polling */ }
      poll();
    }, 2500);
  };

  function drawHead() {
    ctx.title(g.name || "New garment");
    const draft = g.status === "draft";
    clear(head,
      h("a", { class: "back", href: draft ? "#/review" : "#/wardrobe" }, "← ", draft ? "To review" : "Wardrobe"),
      h("div", { class: "page-head", style: "margin-bottom:0" },
        h("div", null,
          h("p", { class: "eyebrow" }, draft ? "Draft" : g.status === "archived" ? "Archived" : SLOT_LABELS[g.slot] ?? "Garment"),
          h("h1", { style: "font-size:clamp(38px,4.6vw,60px)" }, g.name || "New garment"),
          h("p", { class: "muted" }, describe(g) || "Labels are still being proposed.")),
        draft ? h("button", { class: "primary", type: "button", onclick: act(save) }, "Save to wardrobe")
          : h("a", { class: "primary", href: `#/designer?pin=${g.id}` }, "Style this piece")),
      g.duplicateOf ? h("div", { class: "notice warn", style: "margin-top:16px" },
        h("span", { class: "eyebrow" }, "Possible duplicate"),
        h("div", { class: "row", style: "align-items:flex-start" },
          h("div", { style: "width:72px" }, frame(g.duplicateOf.image, g.duplicateOf.name)),
          h("div", { class: "stack", style: "flex:1" },
            h("p", null, "This looks like ", h("a", { href: `#/wardrobe/${g.duplicateOf.id}` }, g.duplicateOf.name || "a piece you already have"), ". Is it the same garment?"),
            h("div", { class: "row" },
              h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
                await post(`/api/garments/${id}/duplicate`, { isDuplicate: true });
                toast("Removed the duplicate draft.");
                ctx.go(`#/wardrobe/${g.duplicateOf.id}`);
              }) }, "Same garment, remove this draft"),
              h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
                g = await post(`/api/garments/${id}/duplicate`, { isDuplicate: false });
                drawAll({ keepLabels: labelsDirty });
              }) }, "It's a different piece"))))) : null);
  }

  async function save() {
    if (labelsDirty) await saveLabels();
    await post(`/api/garments/${id}/save`);
    g = await get(`/api/garments/${id}`);
    drawAll();
    const next = (await get("/api/garments?status=draft")).find((x) => x.id !== id);
    await dialog({
      title: "Saved to your wardrobe",
      body: [h("p", null, `${g.name || "This piece"} is ready to wear.`)],
      actions: [
        next ? { label: "Next review", value: () => ctx.go(`#/wardrobe/${next.id}`) } : { label: "Add another", value: () => ctx.go("#/wardrobe?add=1") },
        { label: "Style this piece", primary: true, value: () => ctx.go(`#/designer?pin=${id}`) },
      ],
    });
  }

  function drawProgress() {
    const live = g.jobs.find((j) => LIVE_JOB.has(j.status));
    const failed = !live && g.jobs.find((j) => j.status === "failed");
    clear(progress,
      live ? h("p", { class: "notice", role: "status" }, h("span", { class: "spinner" }), " ",
        live.kind === "revise" ? "Making your revision…" : "Preparing the catalogue photo and proposing labels…",
        h("span", { class: "small muted" }, " You can leave this page. It'll be waiting in To review.")) : null,
      failed ? h("div", { class: "notice warn" },
        h("span", { class: "eyebrow" }, "Processing stopped"),
        h("p", null, failed.error || "The photo couldn't be processed."),
        h("div", { class: "row" },
          h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/retry`); await reload(); poll(); }) }, "Retry"),
          h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/use-original`); await reload(); }) }, "Keep the original"))) : null);
  }

  function drawPhotos() {
    const visible = g.revisions.filter((r) => ["pending", "ready", "approved"].includes(r.status));
    const current = visible.find((r) => r.status === "ready") ?? visible.find((r) => r.status === "pending") ?? visible.find((r) => r.status === "approved");
    const approved = g.revisions.find((r) => r.status === "approved");
    const compareBox = h("div", { class: "review", dataset: { show: showing } },
      h("figure", { class: "original" },
        frame(g.original, "Original photo", { zoomable: true }),
        h("figcaption", null, h("span", null, "Original"), g.useOriginal ? h("strong", null, "In use") : null)),
      h("figure", { class: "draft" },
        current?.image ? frame(current.image, `Catalogue photo, version ${current.number}`, { zoomable: true })
          : h("div", { class: "frame" }, h("span", { class: "frame-empty" }, current?.status === "pending" ? "Making this version…" : "No catalogue draft yet")),
        h("figcaption", null,
          h("span", null, current ? `Catalogue · version ${current.number}` : "Catalogue"),
          current?.status === "approved" ? h("strong", null, "Approved") : current?.status === "pending" ? h("span", null, "In progress") : null)));

    const toggle = h("div", { class: "review-toggle row", role: "group", "aria-label": "Show" },
      ["original", "draft"].map((k) => h("button", { type: "button", class: showing === k ? "primary small-btn" : "secondary small-btn", "aria-pressed": String(showing === k),
        onclick: () => { showing = k; drawPhotos(); } }, k === "original" ? "Original" : "Catalogue")));

    const ready = current?.status === "ready" ? current : null;
    const instruction = h("input", { type: "text", name: "instruction", placeholder: "For example: looser crop, a bit brighter" });
    const presentation = select("presentation", [{ value: "flat", label: "Flat lay" }, { value: "shaped", label: "Gently shaped" }], current?.presentation ?? g.presentation ?? "flat");

    const decide = (decision) => act(async () => {
      await post(`/api/garments/${id}/revisions/${ready.id}/${decision}`);
      toast(decision === "approve" ? `Version ${ready.number} approved.` : `Version ${ready.number} discarded.`);
      await reload();
    });

    clear(photos,
      h("div", { class: "panel-head" }, h("h2", { id: "photo-h" }, "Photo"),
        approved && approved !== current ? h("span", { class: "small muted" }, `Version ${approved.number} is approved`) : null),
      toggle, compareBox,
      current?.notes ? h("p", { class: "small muted", style: "margin-top:10px" }, current.notes) : null,
      ready ? h("div", { class: "stack", style: "margin-top:16px" },
        h("div", { class: "row" },
          h("button", { class: "primary", type: "button", onclick: decide("approve") }, `Approve version ${ready.number}`),
          h("button", { class: "secondary", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/use-original`); toast("Using your original photo."); await reload(); }) }, "Use original"),
          h("button", { class: "quiet", type: "button", onclick: decide("discard") }, "Discard")),
        h("form", { class: "stack", onsubmit: act(async (e) => {
          const text = instruction.value.trim();
          if (!text && presentation.value === (ready.presentation ?? "flat")) { toast("Say what should change.", { error: true }); return; }
          await post(`/api/garments/${id}/revisions`, { instruction: text || `Switch to ${presentation.value === "flat" ? "a flat lay" : "a shaped presentation"}`, presentation: presentation.value, requestId: uuid() });
          instruction.value = "";
          await reload();
          poll();
        }) },
          h("div", { class: "form-grid" },
            h("label", { class: "field wide" }, h("span", null, "Ask for a revision"), instruction),
            field("Presentation", presentation)),
          h("div", null, h("button", { class: "secondary", type: "submit" }, "Revise")))) : null,
      !ready && !current && !g.jobs.some((j) => LIVE_JOB.has(j.status)) && !g.useOriginal ? h("div", { class: "row", style: "margin-top:14px" },
        h("button", { class: "secondary", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/use-original`); await reload(); }) }, "Use original")) : null,
      g.revisions.length > 1 ? h("details", { class: "more" },
        h("summary", null, "Version history"),
        h("ul", { class: "revisions" }, g.revisions.map((r) => h("li", null,
          h("span", null, `Version ${r.number}: ${r.instruction}`),
          h("span", { class: "muted" }, cap(r.status), r.error ? ` · ${r.error}` : ""))))) : null);
  }

  function drawIdentify() {
    const id_ = g.identification;
    const statusText = {
      unchecked: "Not identified yet.",
      confirmed: "Matched to your purchase.",
      skipped: "Skipped. The original details are kept.",
    }[id_.matchStatus] ?? cap(id_.matchStatus ?? "");
    const answer = h("input", { type: "text", name: "answer", placeholder: "Type your answer" });
    const evKind = select("kind", [
      { value: "url", label: "Product link" },
      { value: "receipt", label: "Receipt file" },
      { value: "screenshot", label: "Order screenshot" },
      { value: "tag", label: "Tag or label photo" },
    ], "url");
    const evUrl = h("input", { type: "url", name: "url", placeholder: "https://" });
    const evFile = h("input", { type: "file", name: "file", accept: "image/*,application/pdf", hidden: true });
    const urlField = field("Link", evUrl);
    const fileField = h("label", { class: "field", hidden: true }, h("span", null, "File"), evFile);
    evKind.addEventListener("change", () => {
      const isUrl = evKind.value === "url";
      urlField.hidden = !isUrl; fileField.hidden = isUrl; evFile.hidden = isUrl;
    });

    clear(identify,
      h("div", { class: "panel-head" }, h("h2", { id: "id-h" }, "Purchase"), h("span", { class: "small muted" }, statusText)),
      id_.retailerUrl ? h("p", null, h("a", { href: id_.retailerUrl, target: "_blank", rel: "noopener noreferrer" }, id_.retailerTitle || "Retailer page"), id_.matchReason ? h("span", { class: "small muted" }, ` · ${id_.matchReason}`) : null) : null,

      id_.question ? h("div", { class: "notice", style: "margin-bottom:16px" },
        h("span", { class: "eyebrow" }, "Which one is yours?"),
        h("p", null, id_.question),
        id_.options?.length ? h("div", { class: "options", style: "margin-top:10px" }, id_.options.map((o) =>
          h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { g = await post(`/api/garments/${id}/answer`, { answer: o }); drawAll({ keepLabels: labelsDirty }); }) }, o))) : null,
        h("form", { class: "row", style: "margin-top:10px", onsubmit: act(async () => {
          if (!answer.value.trim()) return;
          g = await post(`/api/garments/${id}/answer`, { answer: answer.value.trim() });
          drawAll({ keepLabels: labelsDirty });
        }) }, h("label", { class: "sr", for: "answer" }, "Your answer"), Object.assign(answer, { id: "answer", style: "flex:1;min-width:200px" }), h("button", { class: "secondary", type: "submit" }, "Answer")),
        h("p", { class: "small", style: "margin-top:8px" }, h("a", { href: `#/stylist?context=${id}` }, "Talk it through with the stylist"))) : null,

      id_.evidence?.length ? h("ul", { class: "evidence" }, id_.evidence.map((e) => h("li", null,
        h("div", { class: "spread" },
          h("strong", null, e.title || e.retailer || cap(e.kind)),
          h("span", { class: "small muted" }, cap(e.status ?? ""))),
        h("div", { class: "small muted" }, [e.retailer, e.sku && `SKU ${e.sku}`, e.color, e.size && `size ${e.size}`, e.orderDate && `ordered ${shortDate(e.orderDate)}`].filter(Boolean).join(" · ")),
        e.notes ? h("div", { class: "small" }, e.notes) : null,
        h("div", { class: "row" },
          e.url ? h("a", { class: "small", href: e.url, target: "_blank", rel: "noopener noreferrer" }, "Open link") : null,
          e.image ? h("button", { class: "quiet small-btn", type: "button", onclick: () => dialog({ title: e.title || "Evidence", wide: true, body: [frame(e.image, e.title || "Evidence")] }) }, "View image") : null,
          id_.matchStatus !== "confirmed" ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { g = await post(`/api/garments/${id}/match/${e.id}`); toast("Matched."); drawAll({ keepLabels: labelsDirty }); }) }, "This is mine") : null)))) : null,

      h("p", { class: "small muted", style: "margin:12px 0" }, id_.checkedSources?.length
        ? `Checked: ${id_.checkedSources.map(cap).join(", ")}.`
        : "No purchase search has run for this piece. Add a link, receipt, screenshot or tag photo to identify it."),

      h("details", { class: "more" },
        h("summary", null, "Add purchase evidence"),
        h("form", { class: "stack", style: "padding:6px 0 10px", onsubmit: act(async () => {
          const form = new FormData();
          form.append("kind", evKind.value);
          if (evKind.value === "url") {
            if (!evUrl.value.trim()) { toast("Paste the product link.", { error: true }); return; }
            form.append("url", evUrl.value.trim());
          } else {
            if (!evFile.files[0]) { toast("Choose a file.", { error: true }); return; }
            form.append("file", evFile.files[0]);
          }
          g = await upload(`/api/garments/${id}/evidence`, form);
          toast("Evidence added.");
          drawAll({ keepLabels: labelsDirty });
        }) },
          h("div", { class: "form-grid" }, field("Kind", evKind), urlField, fileField),
          h("div", null, h("button", { class: "secondary", type: "submit" }, "Add evidence")))),

      id_.matchStatus === "unchecked" || id_.question ? h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
        g = await post(`/api/garments/${id}/skip-identification`);
        drawAll({ keepLabels: labelsDirty });
      }) }, "Skip identification") : null);
  }

  function drawLabels() {
    labelsDirty = false;
    const unknown = new Set(g.unknownFields ?? []);
    const confirmed = new Set(g.confirmedFields ?? []);
    const text = (name, placeholder) => h("input", { type: "text", name, value: g[name] ?? "", placeholder: unknown.has(name) ? "Unknown" : placeholder ?? "", class: unknown.has(name) ? "unknown" : null });
    const chips = (name, values, labelOf = cap) => h("div", { class: "chips", role: "group", "aria-label": FIELD_LABELS[name] },
      values.map((v) => h("label", { class: "chip" }, h("input", { type: "checkbox", name, value: v, checked: (g[name] ?? []).includes(v) }), h("span", null, labelOf(v)))));
    const status = h("p", { class: "status-text", role: "status" });
    const form = h("form", { class: "stack", oninput: () => { labelsDirty = true; status.textContent = "Unsaved changes"; } },
      h("div", { class: "form-grid" },
        field("Name", text("name", "e.g. Blue striped oxford")),
        field("Category", select("category", ["", ...ALL_CATEGORIES], g.category === "unknown" ? "" : g.category)),
        field("Colour", text("color")),
        field("Pattern", text("pattern", "solid, striped, check…")),
        field("Formality", select("formality", ["", ...FORMALITY], g.formality ?? "")),
        field("Brand", text("brand")),
        field("Fabric", text("fabric")),
        field("Size", text("size")),
        field("Style code", text("styleCode")),
        h("fieldset", { class: "field wide fit-field" }, h("legend", null, "How does it fit?"),
          h("div", { class: "fit-choice chips", role: "radiogroup", "aria-label": "Fit" },
            [["good", "Fits well"], ["small", "Too small"], ["large", "Too big"], ["", "Not sure"]].map(([v, l]) => h("label", { class: "chip" },
              h("input", { type: "radio", name: "fit", value: v, checked: (g.fit ?? "") === v }), h("span", null, l)))),
          h("input", { type: "text", name: "fitNotes", value: g.fitNotes ?? "", placeholder: "Notes, e.g. sleeves a little long", "aria-label": "Fit notes" }),
          h("span", { class: "hint" }, "Pieces that fit well, with a size, become verified sizes you can check when buying something new. ", h("a", { href: "#/sizes" }, "See your sizes"))),
        h("div", { class: "field wide" }, h("span", null, "Seasons"), chips("seasons", SEASONS)),
        h("div", { class: "field wide" }, h("span", null, "Occasions"), chips("occasions", occasions.map((o) => o.key), (k) => occasions.find((o) => o.key === k)?.label ?? k)),
        h("label", { class: "field wide" }, h("span", null, "Notes"), h("textarea", { name: "notes", rows: 2, value: g.notes ?? "" }))),
      h("div", { class: "row" }, h("button", { class: "secondary", type: "submit" }, "Save labels"), status));
    form.addEventListener("submit", act(() => saveLabels(form)));

    const suggestions = g.suggestions ?? [];
    clear(labels,
      h("div", { class: "panel-head" }, h("h2", { id: "labels-h" }, "Labels"),
        confirmed.size ? h("span", { class: "small muted" }, `You confirmed ${[...confirmed].map((f) => (FIELD_LABELS[f] ?? f).toLowerCase()).join(", ")}`) : null),
      suggestions.length ? h("div", { class: "notice", style: "margin-bottom:16px" },
        h("div", { class: "spread" }, h("span", { class: "eyebrow" }, "Suggested changes"),
          h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => { g = await post(`/api/garments/${id}/suggestions/accept`, { fields: suggestions.map((s) => s.field) }); drawAll(); }) }, "Accept all")),
        suggestions.map((s) => h("div", { class: "suggestion" },
          h("span", null, h("strong", null, FIELD_LABELS[s.field] ?? s.field), ": ", s.value,
            h("span", { class: "small muted" }, ` · ${s.source}${s.confidence ? `, ${Math.round(s.confidence * 100)}% sure` : ""}`)),
          h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { g = await post(`/api/garments/${id}/suggestions/accept`, { fields: [s.field] }); drawAll(); }) }, "Use")))) : null,
      form);
  }

  async function saveLabels(form = labels.querySelector("form")) {
    const data = new FormData(form);
    const val = (k) => (data.get(k) ?? "").toString().trim();
    const body = {
      name: val("name"), category: val("category") || undefined, color: val("color"), pattern: val("pattern"),
      formality: val("formality"), brand: val("brand"), fabric: val("fabric"), size: val("size"), styleCode: val("styleCode"),
      notes: val("notes"), fit: val("fit"), fitNotes: val("fitNotes"), seasons: data.getAll("seasons"), occasions: data.getAll("occasions"), expectedVersion: g.version,
    };
    try {
      await patch(`/api/garments/${id}`, body);
    } catch (e) {
      if (e.status === 409) {
        toast("These labels changed on another device. Showing the latest version, so check your edits.", { error: true });
        await reload();
        return;
      }
      throw e;
    }
    g = await get(`/api/garments/${id}`);
    toast("Labels saved.");
    drawAll();
  }

  function drawMore() {
    const viewFile = async () => {
      const files = await pickFiles({ multiple: false });
      if (!files.length) return;
      const view = await dialog({
        title: "Which view is this?",
        body: [h("p", { class: "muted" }, "Extra photos help identify the piece. The catalogue photo stays based on the front.")],
        actions: ["back", "label", "detail"].map((v) => ({ label: cap(v), value: v })),
      });
      if (!view) return;
      const form = new FormData();
      form.append("photo", files[0]);
      form.append("view", view);
      await busy(null, async () => { g = await upload(`/api/garments/${id}/views`, form); drawAll({ keepLabels: labelsDirty }); });
    };
    clear(more,
      h("h2", { id: "more-h" }, "More"),
      h("div", { class: "views", style: "margin-bottom:16px" },
        g.views.map((v) => h("figure", { class: "stack", style: "gap:4px" }, frame(v.url, `${cap(v.view ?? "photo")} view`, { zoomable: true }), h("figcaption", { class: "small muted" }, cap(v.view ?? "photo")))),
        h("button", { class: "secondary small-btn", type: "button", style: "align-self:center", onclick: viewFile }, "Add a photo")),
      h("dl", { class: "facts", style: "margin-bottom:16px" },
        h("dt", null, "Worn"), h("dd", null, g.wearCount ? `${g.wearCount} times${g.lastWornAt ? `, last ${shortDate(g.lastWornAt)}` : ""}` : "Not logged yet"),
        h("dt", null, "In outfits"), h("dd", null, g.outfitCount ?? 0),
        h("dt", null, "Added"), h("dd", null, shortDate(g.createdAt))),
      h("div", { class: "row" },
        g.status !== "draft" ? h("a", { class: "secondary small-btn", href: `#/designer?pin=${id}` }, "Style this piece") : null,
        h("a", { class: "secondary small-btn", href: `#/stylist?context=${id}` }, "Ask the stylist"),
        h("a", { class: "secondary small-btn", href: `#/compare?ids=${id}` }, "Compare"),
        g.status === "archived"
          ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/restore`); await reload(); }) }, "Restore")
          : g.status === "active" ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { await post(`/api/garments/${id}/archive`); toast("Archived. It's hidden from suggestions."); await reload(); }) }, "Archive") : null,
        h("button", { class: "danger small-btn", type: "button", onclick: act(async () => {
          if (!(await confirmAction("Delete permanently?", "This removes the garment and its photos. Outfits you already wore keep a readable record."))) return;
          await del(`/api/garments/${id}?confirm=true`);
          toast("Deleted.");
          ctx.go("#/wardrobe");
        }) }, "Delete")));
  }

  function drawAll({ keepLabels = false } = {}) {
    drawHead();
    drawProgress();
    drawPhotos();
    drawIdentify();
    if (!keepLabels) drawLabels();
    drawMore();
    poll();
  }

  drawAll();
  return () => clearTimeout(timer);
}
