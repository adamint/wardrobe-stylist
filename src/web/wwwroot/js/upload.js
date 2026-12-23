import { get, upload as send } from "./api.js";
import { h, clear, dialog, select, ALL_CATEGORIES, uuid, toast } from "./ui.js";

const VIEWS = ["front", "back", "label", "detail"];
const items = [];
let tray;
// Uploads belong to whoever started them. Signing out or switching account empties the tray.
let owner = null;

export function setUploadOwner(id) {
  if (id === owner) return;
  owner = id ?? null;
  for (const i of items) i.photos.forEach((p) => URL.revokeObjectURL(p.url));
  items.length = 0;
  renderTray();
}

const drop = (item) => {
  const n = items.indexOf(item);
  if (n >= 0) items.splice(n, 1);
  item.photos.forEach((p) => URL.revokeObjectURL(p.url));
  renderTray();
};

export function pickFiles({ multiple = true, capture = false } = {}) {
  return new Promise((resolve) => {
    const input = h("input", { type: "file", accept: "image/jpeg,image/png,image/webp,image/gif", multiple, capture: capture ? "environment" : null, hidden: true });
    input.addEventListener("change", () => { resolve([...input.files]); input.remove(); });
    input.addEventListener("cancel", () => { resolve([]); input.remove(); });
    document.body.append(input);
    input.click();
  });
}

export const isImage = (f) => f.type.startsWith("image/") || /\.(heic|heif)$/i.test(f.name);

// Ask how a batch of photos maps onto garments, then upload each garment as its own draft.
export async function addGarments(files, { onDone } = {}) {
  files = files.filter(isImage);
  if (!files.length) {
    toast("Choose photos (JPEG, PNG or WebP).", { error: true });
    return [];
  }
  const urls = files.map((f) => URL.createObjectURL(f));
  const rows = files.map((f, i) => ({ file: f, url: urls[i], view: "front", same: false }));
  const list = h("ul", { class: "staging" });
  const render = () => clear(list, rows.map((r, i) => h("li", null,
    h("div", { class: "frame" }, h("img", { src: r.url, alt: "" })),
    h("div", { class: "stack" },
      h("strong", null, rows.slice(0, i + 1).filter((x) => !x.same).length === 0 ? "" : `Garment ${rows.slice(0, i + 1).filter((x) => !x.same).length}`),
      h("div", { class: "row" },
        h("label", { class: "field", style: "min-width:140px" }, h("span", null, "View"),
          select("view", VIEWS, r.view, { onchange: (e) => { r.view = e.target.value; } }))),
      i > 0 ? h("label", { class: "check" },
        h("input", { type: "checkbox", checked: r.same, onchange: (e) => { r.same = e.target.checked; if (r.same && r.view === "front") r.view = "back"; render(); } }),
        h("span", null, "Same garment as the photo above")) : null))));
  render();

  const category = select("category", [{ value: "", label: "Let Cloakroom suggest" }, ...ALL_CATEGORIES.map((c) => ({ value: c, label: c[0].toUpperCase() + c.slice(1) }))], "");
  const ok = await dialog({
    title: files.length === 1 ? "Add garment" : `Add ${files.length} photos`,
    body: [
      h("p", { class: "muted" }, files.length === 1
        ? "The original is saved privately. You'll review the catalogue photo before it's used."
        : "Each photo becomes its own garment unless you group it with the one above. Group front, back and label shots of the same piece."),
      files.length > 1 ? list : h("div", { class: "frame", style: "max-width:200px" }, h("img", { src: urls[0], alt: "Selected photo" })),
      h("label", { class: "field" }, h("span", null, "Category"), category,
        h("span", { class: "hint" }, files.length > 1 ? "Applies to every garment in this batch. You can change it on each one later." : "Optional. You can change it later.")),
    ],
    actions: [{ label: "Cancel", value: false }, { label: "Upload", value: true, primary: true }],
  });
  if (!ok) {
    urls.forEach(URL.revokeObjectURL);
    return [];
  }

  const groups = [];
  for (const r of rows) {
    if (!r.same || !groups.length) groups.push({ photos: [], requestId: uuid(), category: category.value });
    groups.at(-1).photos.push(r);
  }
  return Promise.all(groups.map((g) => start(g, onDone)));
}

function start(group, onDone) {
  if (!owner) return Promise.resolve(null);
  const item = { ...group, owner, state: "uploading", error: null, garmentId: null, onDone };
  items.push(item);
  return run(item);
}

async function retry(item) {
  if (item.owner !== owner) { drop(item); return null; }
  item.state = "uploading";
  item.error = null;
  renderTray();
  // Another tab may have switched account since this upload failed; never send it under someone else.
  let me;
  try {
    me = await get("/api/me");
  } catch (e) {
    if (!items.includes(item)) return null;
    item.state = "failed";
    item.error = e.message;
    renderTray();
    return null;
  }
  if (!items.includes(item)) return null;
  if (!me.signedIn || me.id !== item.owner) {
    drop(item);
    toast("That upload was started by someone else, so it's been removed.", { error: true });
    return null;
  }
  return run(item);
}

async function run(item) {
  if (item.owner !== owner) { drop(item); return null; }
  item.state = "uploading";
  item.error = null;
  renderTray();
  const form = new FormData();
  form.append("requestId", item.requestId);
  if (item.category) form.append("category", item.category);
  for (const p of item.photos) {
    form.append("photos", p.file, p.file.name);
    form.append("views", p.view);
  }
  try {
    // The same requestId on a retry returns the garment that was already created instead of a second one.
    const res = await send("/api/garments", form);
    if (!items.includes(item)) return null;
    item.state = "done";
    item.garmentId = res.id;
    item.existing = res.existing;
    renderTray();
    item.onDone?.(res);
    return res;
  } catch (e) {
    if (!items.includes(item)) return null;
    item.state = "failed";
    item.error = e.message;
    renderTray();
    return null;
  }
}

function renderTray() {
  if (!items.length) { tray?.remove(); tray = null; return; }
  if (!tray) {
    tray = h("aside", { class: "tray", "aria-label": "Uploads" });
    document.body.append(tray);
  }
  const pending = items.filter((i) => i.state === "uploading").length;
  clear(tray,
    h("div", { class: "tray-head" },
      h("strong", { role: "status" }, pending ? `Uploading ${pending}…` : "Uploads finished"),
      h("button", { type: "button", class: "quiet small-btn", disabled: pending > 0, onclick: () => {
        for (const i of items.filter((x) => x.state !== "uploading")) i.photos.forEach((p) => URL.revokeObjectURL(p.url));
        items.splice(0, items.length, ...items.filter((x) => x.state === "uploading"));
        renderTray();
      } }, "Dismiss")),
    h("ul", null, items.map((i, n) => h("li", null,
      h("div", { class: "frame" }, h("img", { src: i.photos[0].url, alt: "" })),
      h("div", null,
        h("div", null, `Garment ${n + 1}${i.photos.length > 1 ? ` · ${i.photos.length} photos` : ""}`),
        h("div", { class: `status-text ${i.state === "failed" ? "bad" : i.state === "done" ? "ok" : ""}` },
          i.state === "uploading" ? "Uploading…" : i.state === "failed" ? i.error : i.existing ? "Already uploaded" : "Saved. Preparing the catalogue photo.")),
      i.state === "failed" ? h("button", { type: "button", class: "secondary small-btn", onclick: () => retry(i) }, "Retry")
        : i.state === "done" ? h("a", { class: "secondary small-btn", href: `#/wardrobe/${i.garmentId}` }, "Review")
        : h("span", { class: "spinner", "aria-hidden": "true" })))));
}
