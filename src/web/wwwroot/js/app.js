import { get, patch, post } from "./api.js";
import { h, clear, mark, icon, dialog, toast, failure, loading } from "./ui.js";
import * as auth from "./views/auth.js";
import * as today from "./views/today.js";
import * as wardrobe from "./views/wardrobe.js";
import * as garment from "./views/garment.js";
import * as compare from "./views/compare.js";
import * as outfits from "./views/outfits.js";
import * as designer from "./views/designer.js";
import * as trips from "./views/trips.js";
import * as stylist from "./views/stylist.js";
import * as settings from "./views/settings.js";
import * as shared from "./views/shared.js";
import * as colours from "./views/colours.js";
import * as visualize from "./views/visualize.js";

const NAV = [
  ["today", "Today", "#/"],
  ["wardrobe", "Wardrobe", "#/wardrobe"],
  ["outfits", "Outfits", "#/outfits"],
  ["trips", "Trips", "#/trips"],
  ["stylist", "Stylist", "#/stylist"],
];

const ROUTES = [
  [/^\/?$/, today, "today"],
  [/^\/signin$/, auth, null, { mode: "signin", public: true }],
  [/^\/join$/, auth, null, { mode: "join", public: true }],
  [/^\/wardrobe$/, wardrobe, "wardrobe", { tab: "pieces" }],
  [/^\/review$/, wardrobe, "wardrobe", { tab: "review" }],
  [/^\/gaps$/, wardrobe, "wardrobe", { tab: "gaps" }],
  [/^\/sizes$/, wardrobe, "wardrobe", { tab: "sizes" }],
  [/^\/archived$/, wardrobe, "wardrobe", { tab: "archived" }],
  [/^\/wardrobe\/([\w-]+)$/, garment, "wardrobe"],
  [/^\/compare$/, compare, "wardrobe"],
  [/^\/outfits$/, outfits, "outfits", { tab: "saved" }],
  [/^\/ideas$/, outfits, "outfits", { tab: "ideas" }],
  [/^\/discover$/, outfits, "outfits", { tab: "discover" }],
  [/^\/worn$/, outfits, "outfits", { tab: "worn" }],
  [/^\/outfits\/compare$/, outfits, "outfits", { tab: "compare" }],
  [/^\/outfits\/([\w-]+)$/, designer, "outfits"],
  [/^\/designer$/, designer, "outfits"],
  [/^\/trips$/, trips, "trips", { mode: "list" }],
  [/^\/trips\/new$/, trips, "trips", { mode: "new" }],
  [/^\/trips\/([\w-]+)$/, trips, "trips", { mode: "detail" }],
  [/^\/stylist$/, stylist, "stylist"],
  [/^\/stylist\/([\w-]+)$/, stylist, "stylist"],
  [/^\/colours$/, colours, null],
  [/^\/visualize$/, visualize, "outfits"],
  [/^\/visualize\/([\w-]+)$/, visualize, "outfits"],
  [/^\/settings$/, settings, null],
  [/^\/shared\/(outfits|trips)\/([\w-]+)$/, shared, null],
];

const ctx = {
  me: null,
  occasions: null,
  go(hash) {
    if (location.hash === hash) render();
    else location.hash = hash;
  },
  refresh: () => render(),
  async loadOccasions() {
    ctx.occasions ??= await get("/api/occasions");
    return ctx.occasions;
  },
  async reloadMe() {
    ctx.me = await get("/api/me");
    return ctx.me;
  },
  title(text) {
    document.title = text ? `${text} · Cloakroom` : "Cloakroom";
  },
};

let shell;
let cleanup;
let renderToken = 0;

function parse() {
  const raw = location.hash.replace(/^#/, "") || "/";
  const [path, query = ""] = raw.split("?");
  return { path, query: new URLSearchParams(query) };
}

function buildShell() {
  const main = h("main", { id: "main", tabindex: "-1" });
  const navLinks = NAV.map(([key, label, href]) => h("a", { href, dataset: { key } }, label));
  const tabLinks = NAV.map(([key, label, href]) => h("a", { href, dataset: { key } }, icon(key), h("span", null, label)));
  const account = h("a", { class: "account-link", href: "#/settings" }, ctx.me.displayName);
  const owner = h("p", null);
  const panel = h("div", { class: "menu-panel", id: "shortcuts", popover: "auto", role: "region", "aria-label": "Wardrobe shortcuts" },
    owner,
    h("ul", { onclick: (e) => { if (e.target.closest("a")) panel.hidePopover?.(); } },
      h("li", null, h("a", { href: "#/review" }, icon("review"), h("span", null, "Photos to review"))),
      h("li", null, h("a", { href: "#/ideas" }, icon("ideas"), h("span", null, "Outfit ideas"))),
      h("li", null, h("a", { href: "#/visualize" }, icon("mirror"), h("span", null, "See it on me"))),
      h("li", null, h("a", { href: "#/colours" }, icon("palette"), h("span", null, "Find my colours"))),
      h("li", null, h("a", { href: "#/gaps" }, icon("wardrobe"), h("span", null, "Wardrobe gaps"))),
      h("li", null, h("a", { href: "#/sizes" }, icon("wardrobe"), h("span", null, "Your sizes"))),
      h("li", null, h("a", { href: "#/trips" }, icon("trips"), h("span", null, "Trip packing"))),
      h("li", null, h("a", { href: "#/settings?section=chatgpt" }, icon("link"), h("span", null, "Connect ChatGPT"))),
      h("li", null, h("a", { href: "#/settings" }, icon("settings"), h("span", null, "Settings"))),
      h("li", null, h("button", { type: "button", onclick: () => { panel.hidePopover?.(); ctx.signOut(); } }, icon("signout"), h("span", null, "Sign out")))));
  const trigger = h("button", { class: "menu-trigger", type: "button", popovertarget: "shortcuts", "aria-label": "Menu", "aria-expanded": "false" }, icon("menu"));
  panel.addEventListener("toggle", (e) => trigger.setAttribute("aria-expanded", String(e.newState === "open")));
  const root = h("div", null,
    h("a", { class: "skip", href: "#/", onclick: (e) => { e.preventDefault(); main.focus(); } }, "Skip to content"),
    h("header", { class: "mast" },
      h("div", { class: "mast-inner" },
        h("a", { class: "brand", href: "#/" }, mark(), h("span", null, "Cloakroom")),
        h("nav", { class: "nav", "aria-label": "Main" }, navLinks),
        h("div", { class: "top-menu" }, account, trigger))),
    main,
    h("footer", { class: "foot" },
      h("span", null, "Cloakroom · private to each person"),
      h("span", null, h("a", { href: "#/settings" }, "Settings"), " · ", h("a", { href: "#/settings?section=chatgpt" }, "Connect ChatGPT"))),
    h("nav", { class: "tabbar", "aria-label": "Main" }, tabLinks),
    panel);
  return { root, main, links: [...navLinks, ...tabLinks], account, owner };
}

async function render() {
  const token = ++renderToken;
  cleanup?.();
  cleanup = null;
  const { path, query } = parse();
  const match = ROUTES.map(([re, view, section, opts]) => ({ m: path.match(re), view, section, opts: opts ?? {} })).find((r) => r.m);
  const app = document.getElementById("app");

  if (!ctx.me) {
    try {
      await ctx.reloadMe();
    } catch (e) {
      clear(app, h("div", { class: "auth" }, failure(e, () => render())));
      return;
    }
  }

  if (!match) {
    ctx.go("#/");
    return;
  }

  if (!ctx.me.signedIn && !match.opts.public) {
    const next = path === "/" ? "" : `#${path}${query.size ? `?${query}` : ""}`;
    location.replace(`#/signin${next ? `?next=${encodeURIComponent(next)}` : ""}`);
    return;
  }

  if (match.opts.public) {
    shell = null;
    const box = h("div", { class: "auth" });
    clear(app, box);
    cleanup = await match.view.render(box, { params: match.m.slice(1), query, ctx, ...match.opts });
    return;
  }

  if (!shell) {
    shell = buildShell();
    clear(app, shell.root);
    showWhatsNew();
  }
  shell.account.textContent = ctx.me.displayName;
  shell.owner.textContent = `${ctx.me.displayName}'s wardrobe`;
  for (const a of shell.links) {
    if (a.dataset.key === match.section) a.setAttribute("aria-current", "page");
    else a.removeAttribute("aria-current");
  }

  const main = shell.main;
  clear(main, loading());
  try {
    const result = await match.view.render(main, { params: match.m.slice(1), query, ctx, ...match.opts, isCurrent: () => token === renderToken });
    if (token !== renderToken) {
      if (typeof result === "function") result();
      return;
    }
    cleanup = typeof result === "function" ? result : null;
  } catch (e) {
    if (token === renderToken) clear(main, failure(e, () => render()));
    return;
  }
  if (token === renderToken && document.activeElement === document.body) main.focus({ preventScroll: true });
}

async function showWhatsNew() {
  const notes = ctx.me.whatsNew ?? [];
  if (!notes.length) return;
  await dialog({
    title: "What's new",
    body: notes.map((n) => h("section", { class: "stack" }, h("h3", null, n.title), h("ul", { class: "stack" }, n.items.map((i) => h("li", null, i))))),
    actions: [{ label: "Got it", value: true, primary: true }],
  });
  try {
    await patch("/api/me", { seenRelease: ctx.me.release });
    ctx.me.whatsNew = [];
  } catch { /* shown again next time */ }
}

async function signOut(everywhere = false) {
  await post(everywhere ? "/api/auth/signout-everywhere" : "/api/auth/signout");
  ctx.me = { signedIn: false };
  shell = null;
  location.hash = "#/signin";
}
ctx.signOut = signOut;

window.addEventListener("hashchange", () => {
  window.scrollTo(0, 0);
  render();
});
window.addEventListener("cloakroom:signedout", () => {
  if (!ctx.me?.signedIn) return;
  ctx.me = { signedIn: false };
  shell = null;
  toast("You've been signed out.");
  render();
});
render();
