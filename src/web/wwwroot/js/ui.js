import { media } from "./api.js";

const SVGNS = "http://www.w3.org/2000/svg";
const PROPS = new Set(["value", "checked", "selected", "disabled", "indeterminate", "multiple", "open"]);

export function h(tag, attrs, ...kids) {
  const el = document.createElement(tag);
  let value;
  if (attrs) {
    for (const [k, v] of Object.entries(attrs)) {
      if (v === undefined || v === null || v === false) continue;
      if (k === "class") el.className = v;
      else if (k === "dataset") Object.assign(el.dataset, v);
      else if (k.startsWith("on") && typeof v === "function") el.addEventListener(k.slice(2).toLowerCase(), v);
      else if (k === "value") value = v;
      else if (PROPS.has(k)) el[k] = v;
      else el.setAttribute(k, v === true ? "" : String(v));
    }
  }
  append(el, kids);
  // Set value after children so a select can pick one of its options.
  if (value !== undefined) el.value = value;
  return el;
}

export function append(el, kids) {
  for (const kid of kids.flat(Infinity)) {
    if (kid === null || kid === undefined || kid === false || kid === true) continue;
    el.append(kid instanceof Node ? kid : document.createTextNode(String(kid)));
  }
  return el;
}

export function clear(el, ...kids) {
  el.replaceChildren();
  return append(el, kids);
}

function svg(viewBox, cls, build) {
  const s = document.createElementNS(SVGNS, "svg");
  s.setAttribute("viewBox", viewBox);
  s.setAttribute("aria-hidden", "true");
  s.setAttribute("focusable", "false");
  if (cls) s.setAttribute("class", cls);
  build(s, (name, attrs) => {
    const n = document.createElementNS(SVGNS, name);
    for (const [k, v] of Object.entries(attrs)) n.setAttribute(k, v);
    s.append(n);
    return n;
  });
  return s;
}

// The stencil mark from the Pochoir prints: two slanted bars.
export const mark = (cls = "brand-mark") =>
  svg("0 0 35 35", cls, (_, add) => add("path", { fill: "currentColor", d: "M12 2h16L16 33H0Zm18 0h5L23 33h-5Z" }));

const strokes = {
  today: ["circle-fill:12,12,4.2", "M12 2.4v2.1m0 15v2.1m9.6-9.6h-2.1m-15 0H2.4m16.4-6.8-1.5 1.5M6.7 17.3l-1.5 1.5m13.6 0-1.5-1.5M6.7 6.7 5.2 5.2"],
  wardrobe: ["M6.2 3h11.6a1.7 1.7 0 0 1 1.7 1.7v13.1a1.7 1.7 0 0 1-1.7 1.7H6.2a1.7 1.7 0 0 1-1.7-1.7V4.7A1.7 1.7 0 0 1 6.2 3Z", "M12 3v16.5m-3-8.5v1.8m6-1.8v1.8M7 19.5v1.4m10-1.4v1.4"],
  outfits: ["M10.2 6.6a1.8 1.8 0 1 1 3.1 1.2c-.8.7-1.3 1-1.3 2.2v.7l8.7 5.2a1 1 0 0 1-.5 1.8H3.8a1 1 0 0 1-.5-1.8l8.7-5.2"],
  trips: ["M6.2 6.8h11.6a2.4 2.4 0 0 1 2.4 2.4v8.2a2.4 2.4 0 0 1-2.4 2.4H6.2a2.4 2.4 0 0 1-2.4-2.4V9.2a2.4 2.4 0 0 1 2.4-2.4Z", "M9 6.8V5a1.5 1.5 0 0 1 1.5-1.5h3A1.5 1.5 0 0 1 15 5v1.8m-7 0v13m8-13v13"],
  stylist: ["M20.6 11.2c0 3.6-3.8 6.5-8.6 6.5-.9 0-1.8-.1-2.6-.3l-3.7 2.3.7-3.6a6 6 0 0 1-3-4.9c0-3.6 3.8-6.5 8.6-6.5s8.6 2.9 8.6 6.5Z", "M8.5 11.2h.1m3.35 0h.1m3.35 0h.1"],
  menu: ["M4.5 6.7h15m-15 5.3h15m-15 5.3h15"],
  review: ["M4 6.5h16v12H4zM4 15l4-3 4 3.6 3-2.6 5 4", "circle:15.5,10,1"],
  settings: ["M5 6h14M5 12h14M5 18h14M9 4v4m6 2v4m-6 2v4"],
  link: ["M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1"],
  signout: ["M14 4h4a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-4M9 8l-4 4 4 4M5 12h11"],
  lock: ["M7 11V8a5 5 0 0 1 10 0v3", "rect:5,11,14,10"],
  unlock: ["M7 11V8a5 5 0 0 1 9.6-2", "rect:5,11,14,10"],
  close: ["M6 6l12 12M18 6 6 18"],
  pin: ["M9 3h6l-1 6 4 4H6l4-4zM12 13v8"],
  star: ["M12 3l2.7 5.6 6.1.9-4.4 4.3 1 6.1L12 17l-5.4 2.9 1-6.1L3.2 9.5l6.1-.9z"],
  swap: ["M7 7h11l-3-3M17 17H6l3 3"],
  trash: ["M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13"],
  palette: ["M12 3.5a8.5 8.5 0 1 0 0 17c1.2 0 1.8-.8 1.8-1.7 0-1.4-1.3-1.6-1.3-2.9 0-1 .8-1.6 1.8-1.6h2.2a4 4 0 0 0 4-4c0-3.8-3.8-6.8-8.5-6.8Z", "circle-fill:7.8,11,1.1", "circle-fill:10.5,7.4,1.1", "circle-fill:15,7.6,1.1"],
  mirror: ["M12 3c3.6 0 6 3.4 6 8.2S15.6 21 12 21s-6-5-6-9.8S8.4 3 12 3Z", "M9.5 8.5l3-2.5m-3.3 6 5.6-4.6"],
  ideas: ["M9 18h6m-5 3h4M12 3a6 6 0 0 0-3.6 10.8c.6.5.9 1.1.9 1.9V16h5.4v-.3c0-.8.3-1.4.9-1.9A6 6 0 0 0 12 3Z"],
};

export function icon(name, label) {
  const node = svg("0 0 24 24", "icon", (_, add) => {
    for (const d of strokes[name] ?? []) {
      const base = { fill: "none", stroke: "currentColor", "stroke-width": "1.55", "stroke-linecap": "round", "stroke-linejoin": "round" };
      if (d.startsWith("circle-fill:")) {
        const [cx, cy, r] = d.slice(12).split(",");
        add("circle", { ...base, fill: "currentColor", cx, cy, r });
      } else if (d.startsWith("circle:")) {
        const [cx, cy, r] = d.slice(7).split(",");
        add("circle", { ...base, cx, cy, r });
      } else if (d.startsWith("rect:")) {
        const [x, y, width, height] = d.slice(5).split(",");
        add("rect", { ...base, x, y, width, height, rx: "1" });
      } else add("path", { ...base, d });
    }
  });
  if (name === "star") node.querySelector("path").setAttribute("fill", "currentColor");
  if (label) {
    node.removeAttribute("aria-hidden");
    node.setAttribute("role", "img");
    node.setAttribute("aria-label", label);
  }
  return node;
}

export function toast(message, { error = false } = {}) {
  const box = document.getElementById("toasts");
  if (!box) return;
  const t = h("div", { class: `toast${error ? " error" : ""}`, role: error ? "alert" : null }, message);
  box.append(t);
  setTimeout(() => t.remove(), error ? 7000 : 4200);
}

// Run an async action from a button, keeping it disabled until it finishes and surfacing errors.
export async function busy(button, fn) {
  if (button) {
    if (button.getAttribute("aria-busy") === "true") return;
    button.setAttribute("aria-busy", "true");
    button.disabled = true;
  }
  try {
    return await fn();
  } catch (e) {
    toast(e.message || "Something went wrong.", { error: true });
    return undefined;
  } finally {
    if (button?.isConnected) {
      button.removeAttribute("aria-busy");
      button.disabled = false;
    }
  }
}

export const act = (fn) => (event) => {
  event?.preventDefault?.();
  return busy(event?.currentTarget instanceof HTMLButtonElement ? event.currentTarget : event?.submitter ?? null, () => fn(event));
};

export function dialog({ title, body = [], actions = [{ label: "Close", value: null }], wide = false, onOpen } = {}) {
  return new Promise((resolve) => {
    const dlg = h("dialog", { class: wide ? "wide" : null, "aria-labelledby": "dlg-title" });
    let result = null;
    const form = h("form", { method: "dialog" },
      h("div", { class: "dialog-body" }, title ? h("h2", { id: "dlg-title" }, title) : null, body),
      actions.length ? h("div", { class: "dialog-actions" },
        actions.map((a) => h("button", {
          type: a.submit ? "submit" : "button",
          class: a.primary ? "primary" : a.danger ? "danger" : "secondary",
          onclick: async (e) => {
            if (a.submit) return;
            e.preventDefault();
            if (a.validate && !(await a.validate(form))) return;
            result = typeof a.value === "function" ? await a.value(form) : a.value;
            dlg.close();
          },
        }, a.label))) : null);
    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      const a = actions.find((x) => x.submit);
      if (!a) return;
      if (a.validate && !(await a.validate(form))) return;
      result = typeof a.value === "function" ? await a.value(form) : a.value;
      dlg.close();
    });
    dlg.append(form);
    dlg.addEventListener("close", () => { dlg.remove(); resolve(result); });
    document.body.append(dlg);
    dlg.showModal();
    onOpen?.(dlg);
  });
}

export const confirmAction = (title, text, label = "Delete", danger = true) =>
  dialog({
    title,
    body: [h("p", null, text)],
    actions: [{ label: "Cancel", value: false }, { label, value: true, danger, primary: !danger }],
  });

export function zoom(src, alt) {
  return dialog({ title: alt, wide: true, body: [h("div", { class: "zoom" }, h("img", { src: media(src), alt }))] });
}

export function frame(src, alt, { cls = "", zoomable = false, empty = "No photo yet" } = {}) {
  const img = src ? h("img", { src: media(src), alt: alt ?? "", loading: "lazy", decoding: "async" }) : null;
  const box = h("div", { class: `frame ${cls}`.trim() }, img ?? h("span", { class: "frame-empty" }, empty));
  if (!zoomable || !src) return box;
  return h("button", { type: "button", class: "zoomable", onclick: () => zoom(src, alt), "aria-label": `Enlarge ${alt}` }, box);
}

export const SLOTS = ["outerwear", "top", "layer", "dress", "bottom", "shoes", "accessory", "bag", "swim"];
export const SLOT_LABELS = { top: "Top", layer: "Layer", bottom: "Bottoms", dress: "Dress", outerwear: "Outerwear", shoes: "Shoes", accessory: "Accessory", bag: "Bag", swim: "Swimwear" };
export const CATEGORIES = {
  top: ["shirt", "t-shirt", "polo", "blouse", "top", "athletic top"],
  layer: ["sweater", "knitwear", "fleece"],
  bottom: ["trousers", "chinos", "jeans", "shorts", "skirt", "athletic shorts", "leggings", "joggers"],
  dress: ["dress", "jumpsuit"],
  outerwear: ["jacket", "blazer", "coat", "vest", "rain jacket"],
  shoes: ["shoes", "sneakers", "boots", "loafers", "heels", "sandals", "running shoes", "hiking boots", "trainers"],
  accessory: ["belt", "tie", "scarf", "hat", "gloves", "watch", "jewelry", "socks", "accessory"],
  bag: ["bag"],
  swim: ["swimwear"],
};
export const ALL_CATEGORIES = Object.values(CATEGORIES).flat();
export const FORMALITY = ["athletic", "casual", "smart casual", "business", "formal"];
export const SEASONS = ["spring", "summer", "autumn", "winter"];
export const slotFor = (category) => Object.keys(CATEGORIES).find((s) => CATEGORIES[s].includes(category)) ?? "accessory";

export const cap = (s) => (s ? s.charAt(0).toUpperCase() + s.slice(1) : "");
export const plural = (n, one, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;

export function uuid() {
  if (crypto.randomUUID) return crypto.randomUUID();
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 0x0f) | 0x40;
  b[8] = (b[8] & 0x3f) | 0x80;
  const x = [...b].map((v) => v.toString(16).padStart(2, "0")).join("");
  return `${x.slice(0, 8)}-${x.slice(8, 12)}-${x.slice(12, 16)}-${x.slice(16, 20)}-${x.slice(20)}`;
}

const asDate = (v) => (typeof v === "string" && /^\d{4}-\d{2}-\d{2}$/.test(v) ? new Date(`${v}T12:00:00`) : new Date(v));
export const longDate = (v) => asDate(v).toLocaleDateString(undefined, { weekday: "long", day: "numeric", month: "long" });
export const shortDate = (v) => asDate(v).toLocaleDateString(undefined, { day: "numeric", month: "short", year: asDate(v).getFullYear() === new Date().getFullYear() ? undefined : "numeric" });
export const todayIso = () => {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
};

export function describe(g) {
  return [g.color, g.pattern && g.pattern !== "solid" ? g.pattern : null, g.category && g.category !== "unknown" ? g.category : null].filter(Boolean).join(" · ");
}

export function garmentTile(g, { selectable = false, selected = false, onToggle, badge } = {}) {
  const name = g.name || "Untitled garment";
  const label = badge ?? (g.status === "draft" ? (g.needsAnswer ? "Question" : "To review") : g.status === "archived" ? "Archived" : null);
  return h("article", { class: `tile${selected ? " selected" : ""}` },
    label ? h("span", { class: `badge${g.needsAnswer ? " accent" : ""}` }, label) : null,
    selectable ? h("label", { class: "select-box" },
      h("span", { class: "sr" }, `Select ${name} to compare`),
      h("input", { type: "checkbox", checked: selected, onchange: (e) => onToggle?.(g, e.target.checked) })) : null,
    h("a", { class: "tile-link", href: `#/wardrobe/${g.id}` },
      frame(g.thumbnail ?? g.image, name, { empty: "Add a photo" }),
      h("span", { class: "tile-name" }, name),
      h("span", { class: "tile-meta" }, describe(g) || "Labels pending")));
}

// A compact look: pieces with their reasons, plus the actions the caller passes in.
export function lookCard(look, { title, actions = [], showReasons = true } = {}) {
  return h("section", { class: "look-card" },
    title ? h("h3", null, title) : null,
    h("div", { class: "look" }, look.pieces.map((p) => h("a", { class: "piece", href: `#/wardrobe/${p.garmentId}` },
      frame(p.image, p.name),
      h("span", { class: "piece-name" }, p.name),
      showReasons ? h("span", { class: "piece-reason" }, p.reason) : null))),
    look.missingItems?.length
      ? h("p", { class: "status-text warn" }, `Not in your wardrobe yet: ${look.missingItems.join(", ").toLowerCase()}.`)
      : look.missingSlots?.length ? h("p", { class: "status-text warn" }, `Missing for this occasion: ${look.missingSlots.map((s) => SLOT_LABELS[s] ?? s).join(", ")}.`) : null,
    look.notes?.length ? h("p", { class: "small muted" }, look.notes.join(" ")) : null,
    actions.length ? h("div", { class: "row" }, actions) : null);
}

export function emptyState(title, text, action) {
  return h("div", { class: "empty" }, mark("ornament center"), h("h2", null, title), h("p", null, text), action ?? null);
}

export function field(label, control, hint) {
  return h("label", { class: "field" }, h("span", null, label), control, hint ? h("span", { class: "hint" }, hint) : null);
}

export function select(name, options, value, attrs = {}) {
  return h("select", { name, ...attrs, value: value ?? "" },
    options.map((o) => (typeof o === "string" ? h("option", { value: o }, o ? cap(o) : "Not set") : h("option", { value: o.value }, o.label))));
}

// Keeps an optimistic control in step with the server. Changes are saved one at a time, only the latest wanted
// value is sent next, and a failure falls back to the last value the server confirmed.
// `save(value)` returns the value the server now holds.
export function savedValue(initial, save, show) {
  let confirmed = initial;
  let wanted = initial;
  let running = false;
  const flush = async () => {
    if (running) return;
    running = true;
    try {
      while (wanted !== confirmed) {
        const target = wanted;
        try {
          confirmed = await save(target);
        } catch (e) {
          toast(e.message || "Something went wrong.", { error: true });
          if (wanted === target) wanted = confirmed;
        }
      }
    } finally {
      running = false;
      show(confirmed);
    }
  };
  return (value) => {
    wanted = value;
    show(value);
    flush();
  };
}

export function stars(value, onChange, label = "Rating") {
  const box = h("span", { class: "stars", role: "group", "aria-label": label });
  const paint = (v) => [...box.children].forEach((b, i) => b.setAttribute("aria-pressed", String(i < v)));
  const set = savedValue(value ?? 0, async (v) => { await onChange(v); return v; }, paint);
  for (let i = 1; i <= 5; i++) {
    box.append(h("button", { type: "button", "aria-label": `${i} of 5`, onclick: () => set(i) }, "★"));
  }
  paint(value ?? 0);
  return box;
}

export function loading(text = "Loading…") {
  return h("p", { class: "status-text", role: "status" }, h("span", { class: "spinner" }), " ", text);
}

export function failure(error, retry) {
  return h("div", { class: "empty" }, h("h2", null, "That didn't load"), h("p", null, error.message), retry ? h("button", { class: "secondary", type: "button", onclick: retry }, "Try again") : null);
}

export async function copy(text) {
  try {
    await navigator.clipboard.writeText(text);
    toast("Copied.");
  } catch {
    toast("Couldn't copy. Select the text and copy it yourself.", { error: true });
  }
}
