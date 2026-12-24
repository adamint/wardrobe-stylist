import { get, post, upload as send, setAccount } from "./api.js";
import { h, clear, dialog, select, busy, disclosure, ALL_CATEGORIES, uuid, toast } from "./ui.js";
import { groupRows, oversized, oversizedMessage, intakeFields, detailsProblem, isWebLink, uploadOrder, VIEW_CHOICES, MAX_DETAILS, MAX_SIZE } from "./staging.js";
import { convertHeic, HEIC_ADVICE } from "./heic.js";
const items = [];
let tray;
// Uploads belong to whoever started them. Signing out or switching account empties the tray.
let owner = null;

export function setUploadOwner(id) {
  // Every request from this tab names this account (see api.js), so it follows sign-in the same way the tray does.
  setAccount(id);
  if (id === owner) return;
  owner = id ?? null;
  clearTray();
}

// Any request can find that another tab has signed in as someone else (see api.js). Say so once, and drop
// this tab's uploads, since they belong to the account this page was loaded for.
let warnedAccount = false;
window.addEventListener("cloakroom:accountchanged", (e) => {
  clearTray();
  if (warnedAccount) return;
  warnedAccount = true;
  toast(e.detail?.message || "You're signed in as someone else in another tab. Reload to continue.", { error: true });
});

function clearTray() {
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

// Listing JPEG (and not HEIC) makes iOS hand over iPhone photos as JPEG, converting them on the phone, so the server
// never sees HEIC. It also keeps the camera on offer in the iOS and Android pickers.
export const PHOTO_ACCEPT = "image/jpeg,image/png,image/webp,image/gif";
// Phones and tablets get a separate Take a photo button that opens the camera directly.
export const hasCamera = () => matchMedia("(pointer: coarse)").matches;

export function pickFiles({ multiple = true, capture = false } = {}) {
  return new Promise((resolve) => {
    const input = h("input", { type: "file", accept: PHOTO_ACCEPT, multiple, capture: capture ? "environment" : null, hidden: true });
    input.addEventListener("change", () => { resolve(withoutHeic([...input.files])); input.remove(); });
    input.addEventListener("cancel", () => { resolve([]); input.remove(); });
    document.body.append(input);
    input.click();
  });
}

const MAX_LINKS = 10;
// One request id per set of links, so pressing Add again after a lost response returns the same drafts.
let linkIntent = null;

// The Add garment dialog: photos, or product links whose shop photos become the garment's image.
// Resolves with { files }, { garments } (links added), { navigated: true } or null.
export function addDialog({ mode = "photos" } = {}) {
  let result = null;
  let dlg = null;
  const close = (value) => { result = value; dlg?.close(); };
  const toggle = h("div", { class: "row add-mode", role: "group", "aria-label": "Add from" });
  const pane = h("div", { class: "stack" });

  const drawToggle = () => clear(toggle, [["photos", "Photos"], ["links", "From a link"]].map(([k, label]) =>
    h("button", { type: "button", class: `${mode === k ? "primary" : "secondary"} small-btn`, "aria-pressed": String(mode === k),
      onclick: () => { mode = k; drawToggle(); drawPane(); } }, label)));

  const drawPhotos = () => clear(pane,
    h("p", { class: "muted" }, "Photograph the piece or choose photos. The original stays private, and you review the catalogue photo before it's used."),
    h("div", { class: "row" },
      h("button", { type: "button", class: "primary", onclick: async () => {
        // Called straight from the click so the browser allows the file picker.
        const files = await pickFiles();
        if (files.length) close({ files });
      } }, "Choose photos"),
      hasCamera() ? h("button", { type: "button", class: "secondary", onclick: async () => {
        const files = await pickFiles({ multiple: false, capture: true });
        if (files.length) close({ files });
      } }, "Take a photo") : null,
      h("button", { type: "button", class: "secondary", onclick: () => close(null) }, "Cancel")));

  const links = h("textarea", { name: "links", id: "add-links", rows: 4, placeholder: "https://", autocomplete: "off", spellcheck: "false" });
  // A size only makes sense for one piece. With several links, Cloakroom asks for each size in Review instead.
  const linkSize = h("input", { type: "text", name: "size", id: "add-link-size", maxlength: MAX_SIZE, autocomplete: "off", placeholder: "e.g. M, 32x30, UK 10" });
  const linkSizeField = h("label", { class: "field", for: "add-link-size", hidden: true }, h("span", null, "Size you own"), linkSize,
    h("span", { class: "hint" }, "Optional. Shop pages list every size, so add yours."));
  const linkList = () => [...new Set(links.value.split(/\s+/).map((l) => l.trim()).filter(Boolean))];
  links.addEventListener("input", () => { linkSizeField.hidden = linkList().length !== 1; });
  const drawLinks = () => {
    const status = h("p", { class: "status-text", role: "status" });
    clear(pane,
      h("p", { class: "muted" }, "Paste links to the shop's product pages. Cloakroom uses the shop's photos."),
      // dialog() already wraps its body in a form, so this is a plain group with a button rather than a nested form.
      h("div", { class: "stack" },
        h("label", { class: "field", for: "add-links" }, h("span", null, "Product links"), links,
          h("span", { class: "hint" }, `One per line, up to ${MAX_LINKS}.`)),
        linkSizeField,
        status,
        h("div", { class: "row" },
          h("button", { type: "button", class: "primary", onclick: (e) => busy(e.currentTarget, () => addLinks(status)) }, "Add"),
          h("button", { type: "button", class: "secondary", onclick: () => close(null) }, "Cancel"))));
  };

  const addLinks = async (status) => {
    const list = linkList();
    if (!list.length) { toast("Paste at least one product link.", { error: true }); return; }
    if (list.length > MAX_LINKS) { toast(`Add up to ${MAX_LINKS} links at a time.`, { error: true }); return; }
    const bad = list.find((l) => { try { return !/^https?:$/.test(new URL(l).protocol); } catch { return true; } });
    if (bad) { toast(`That doesn't look like a product link: ${bad}`, { error: true }); return; }
    const size = list.length === 1 ? linkSize.value.trim() : "";
    const key = JSON.stringify([list, size]);
    if (linkIntent?.key !== key || linkIntent.owner !== owner) linkIntent = { key, owner, requestId: uuid() };
    status.textContent = list.length === 1 ? "Adding the piece…" : `Adding ${list.length} pieces…`;
    try {
      const res = await post("/api/garments/from-links", { links: list, requestId: linkIntent.requestId, size: size || undefined });
      linkIntent = null;
      drawResults(res?.garments ?? []);
    } finally {
      if (status.isConnected) status.textContent = "";
    }
  };

  const drawResults = (garments) => {
    const added = garments.filter((g) => !g.duplicate);
    clear(pane,
      h("p", { role: "status" }, added.length
        ? `Added ${added.length === 1 ? "1 piece" : `${added.length} pieces`} to review. Shop photos are on their way.`
        : "These are already in your wardrobe."),
      h("ul", { class: "import-results" }, garments.map((g) => h("li", null,
        h("div", null,
          h("strong", null, g.name || "New garment"),
          h("div", { class: "small muted" }, g.duplicate ? "Already in your wardrobe" : "Added")),
        h("a", { class: "secondary small-btn", href: `#/wardrobe/${g.id}`, onclick: () => close({ navigated: true, garments }) }, "Open")))),
      h("div", { class: "row" },
        h("button", { type: "button", class: "primary", onclick: () => close({ garments }) }, "Done"),
        h("button", { type: "button", class: "secondary", onclick: () => { links.value = ""; linkSize.value = ""; linkSizeField.hidden = true; drawLinks(); links.focus(); } }, "Add more links")));
  };

  const drawPane = () => (mode === "links" ? drawLinks() : drawPhotos());
  drawToggle();
  drawPane();
  return dialog({ title: "Add garment", body: [toggle, pane], actions: [], onOpen: (d) => { dlg = d; } }).then(() => result);
}

// "Add details" for one garment: what the person knows about it, and the shop's product page if they have it.
// The details are kept on the row (the first photo of the garment), so regrouping and redraws don't lose them.
function detailsFields(r, i) {
  const d = r.details;
  const text = h("textarea", { id: `add-details-${i}`, name: "details", rows: 2, maxlength: MAX_DETAILS, value: d.text,
    placeholder: "e.g. Navy Quince linen shirt, bought spring 2024, size M", oninput: (e) => { d.text = e.target.value; } });
  const link = h("input", { type: "url", id: `add-link-${i}`, name: "link", value: d.link, autocomplete: "off", spellcheck: "false", placeholder: "https://",
    oninput: (e) => { d.link = e.target.value; e.target.setCustomValidity(""); },
    onchange: (e) => { if (d.link.trim() && !isWebLink(d.link.trim())) e.target.setCustomValidity("Use a full link starting with https://."); } });
  return h("div", { class: "intake-details" }, disclosure(`add-details-panel-${i}`, d.text || d.link ? "Details added" : "Add details", d, "stack",
    h("label", { class: "field", for: `add-details-${i}` }, h("span", null, "Details"), text,
      h("span", { class: "hint" }, "Brand, colour, size, when you bought it. Cloakroom takes your word over its own guess.")),
    h("label", { class: "field", for: `add-link-${i}` }, h("span", null, "Product link"), link,
      h("span", { class: "hint" }, "Optional. Cloakroom uses the shop's photos from this page."))));
}

// Which side of the piece a staged photo shows. Marking a tag or label photo helps Cloakroom read the brand and size.
function viewChips(r, i) {
  return h("fieldset", { class: "field view-field" }, h("legend", null, "This photo shows"),
    h("div", { class: "chips", role: "radiogroup", "aria-label": "This photo shows" }, VIEW_CHOICES.map(([value, label]) =>
      h("label", { class: "chip" },
        h("input", { type: "radio", name: `view-${i}`, value, checked: r.view === value, onchange: () => { r.view = value; } }),
        h("span", null, label)))));
}

export const isImage = (f) => f.type.startsWith("image/") || /\.(heic|heif)$/i.test(f.name);

// HEIC photos become JPEGs where the browser can open them. The rest are dropped with advice, since the server can't use them.
async function withoutHeic(files) {
  const { files: usable, skipped } = await convertHeic(files);
  if (skipped) toast(HEIC_ADVICE, { error: true });
  return usable;
}

// Ask how a batch of photos maps onto garments, then upload each garment as its own draft.
export async function addGarments(files, { onDone, onConfirm } = {}) {
  const images = files.filter(isImage);
  files = await withoutHeic(images);
  if (!files.length) {
    if (images.length) return [];
    toast("Choose photos (JPEG, PNG or WebP).", { error: true });
    return [];
  }
  const urls = files.map((f) => URL.createObjectURL(f));
  const rows = files.map((f, i) => ({ file: f, url: urls[i], view: "front", same: false, details: { text: "", link: "", open: false } }));
  const list = h("ul", { class: "staging" });
  // Grouping more photos than the api takes is caught here, while the person can still regroup them.
  const problem = h("p", { class: "status-text bad", role: "alert", hidden: true });
  const showProblem = () => {
    const message = oversizedMessage(oversized(rows)) ?? detailsProblem(rows);
    problem.hidden = !message;
    problem.textContent = message ?? "";
    return !message;
  };
  const render = () => { showProblem(); clear(list, rows.map((r, i) => h("li", null,
    h("div", { class: "frame" }, h("img", { src: r.url, alt: "" })),
    h("div", { class: "stack" },
      h("strong", null, rows.slice(0, i + 1).filter((x) => !x.same).length === 0 ? "" : `Garment ${rows.slice(0, i + 1).filter((x) => !x.same).length}`),
      viewChips(r, i),
      i > 0 ? h("label", { class: "check" },
        h("input", { type: "checkbox", checked: r.same, onchange: (e) => { r.same = e.target.checked; if (r.same && r.view === "front") r.view = "back"; render(); } }),
        h("span", null, "Same garment as the photo above")) : null,
      r.same ? null : detailsFields(r, i))))); };
  render();

  const category = select("category", [{ value: "", label: "Let Cloakroom suggest" }, ...ALL_CATEGORIES.map((c) => ({ value: c, label: c[0].toUpperCase() + c.slice(1) }))], "");
  const ok = await dialog({
    title: files.length === 1 ? "Add garment" : `Add ${files.length} photos`,
    body: [
      h("p", { class: "muted" }, files.length === 1
        ? "The original stays private. You review the catalogue photo before it's used."
        : "Each photo becomes its own garment unless you group it with the one above. Group front, back and label shots of the same piece."),
      files.length > 1 ? list : h("div", { class: "frame frame-sm" }, h("img", { src: urls[0], alt: "Selected photo" })),
      files.length > 1 ? null : viewChips(rows[0], 0),
      files.length > 1 ? null : detailsFields(rows[0], 0),
      h("label", { class: "field" }, h("span", null, "Category"), category,
        h("span", { class: "hint" }, files.length > 1 ? "Applies to every garment in this batch. You can change it on each one later." : "Optional. You can change it later.")),
      problem,
    ],
    actions: [{ label: "Cancel", value: false }, { label: "Upload", value: true, primary: true, validate: () => {
      if (showProblem()) return true;
      problem.scrollIntoView({ block: "nearest" });
      return false;
    } }],
  });
  if (!ok) {
    urls.forEach(URL.revokeObjectURL);
    return [];
  }

  onConfirm?.();
  const groups = groupRows(rows).map((photos) => ({ photos, requestId: uuid(), category: category.value, details: intakeFields(photos[0].details) }));
  return Promise.all(groups.map((g) => start(g, onDone)));
}

function start(group, onDone) {
  if (!owner) return Promise.resolve(null);
  const item = { ...group, owner, state: "uploading", error: null, garmentId: null, onDone };
  items.push(item);
  return run(item);
}

// The failed upload stays in the tray until the new grouping is confirmed, so cancelling doesn't lose the photos.
function regroup(item) {
  const files = item.photos.map((p) => p.file);
  return addGarments(files, { onDone: item.onDone, onConfirm: () => drop(item) });
}

async function retry(item) {
  if (item.owner !== owner) { drop(item); return null; }
  item.state = "uploading";
  item.error = null;
  item.rejected = false;
  renderTray();
  // Another tab may have switched account since this upload failed; never send it under someone else.
  let me;
  try {
    me = await get("/api/me");
  } catch (e) {
    if (e.accountMismatch || !items.includes(item)) return null;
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
  for (const [k, v] of Object.entries(item.details ?? {})) form.append(k, v);
  for (const p of uploadOrder(item.photos)) {
    form.append("photos", p.file, p.file.name);
    form.append("views", p.view);
  }
  try {
    // The same requestId on a retry returns the garment that was already created instead of a second one.
    // Naming the tray's account means the api refuses the upload if another tab has switched account since.
    const res = await send("/api/garments", form, { account: item.owner });
    if (!items.includes(item)) return null;
    item.state = "done";
    item.garmentId = res.id;
    item.existing = res.existing;
    renderTray();
    item.onDone?.(res);
    return res;
  } catch (e) {
    if (!items.includes(item)) return null;
    if (e.accountMismatch) return null;
    item.state = "failed";
    item.error = e.message;
    // The api turned these photos down, so sending the same group again won't help; let the person regroup them.
    item.rejected = e.status >= 400 && e.status < 500 && ![408, 409, 429].includes(e.status);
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
          i.state === "uploading" ? "Uploading…" : i.state === "failed" ? i.error : i.existing ? "Already uploaded" : "Preparing the catalogue photo…")),
      i.state === "failed" && i.rejected ? h("button", { type: "button", class: "secondary small-btn", onclick: () => regroup(i) }, "Regroup")
        : i.state === "failed" ? h("button", { type: "button", class: "secondary small-btn", onclick: () => retry(i) }, "Retry")
        : i.state === "done" ? h("a", { class: "secondary small-btn", href: `#/wardrobe/${i.garmentId}` }, "Review")
        : h("span", { class: "spinner", "aria-hidden": "true" })))));
}
