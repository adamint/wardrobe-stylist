import { get, patch, post, showSaved } from "./api.js";
import { forget, recall, savedOwner } from "./cache.js";
import { h, clear, mark, icon, dialog, toast, failure, loading } from "./ui.js";
import { setUploadOwner } from "./upload.js";
import { startWaking } from "./waking.js";
import * as auth from "./views/auth.js";
import * as today from "./views/today.js";
import * as wardrobe from "./views/wardrobe.js";
import * as garment from "./views/garment.js";
import * as compare from "./views/compare.js";
import * as outfits from "./views/outfits.js";
import * as designer from "./views/designer.js";
import * as trips from "./views/trips.js";
import * as packingLists from "./views/packing-lists.js";
import * as stylist from "./views/stylist.js";
import * as settings from "./views/settings.js";
import * as shared from "./views/shared.js";
import * as colors from "./views/colors.js";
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
  [/^\/forgot$/, auth, null, { mode: "forgot", public: true }],
  [/^\/reset$/, auth, null, { mode: "reset", public: true }],
  [/^\/wardrobe$/, wardrobe, "wardrobe", { tab: "pieces" }],
  [/^\/review$/, wardrobe, "wardrobe", { tab: "review" }],
  [/^\/gaps$/, wardrobe, "wardrobe", { tab: "gaps" }],
  [/^\/sizes$/, wardrobe, "wardrobe", { tab: "sizes" }],
  [/^\/archived$/, wardrobe, "wardrobe", { tab: "archived" }],
  [/^\/recently-deleted$/, wardrobe, "wardrobe", { tab: "deleted" }],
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
  [/^\/packing-lists$/, packingLists, "trips", { mode: "list" }],
  [/^\/packing-lists\/([\w-]+)$/, packingLists, "trips", { mode: "detail" }],
  [/^\/stylist$/, stylist, "stylist"],
  [/^\/stylist\/([\w-]+)$/, stylist, "stylist"],
  [/^\/colors$/, colors, null],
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
let leaveGuard = null;
let asking = false;
// The open What's new dialog, closed if the person ends up on a sign-in page.
let whatsNew = null;
let whatsNewDue = false;
// True while the page shows this device's saved copy of the last visit, before the api has answered.
let savedCopy = false;

const LEAVE_MESSAGE = "You have unsaved changes on this page.";

async function confirmLeave() {
  if (!leaveGuard?.()) return true;
  const leave = await dialog({
    title: "Leave without saving?",
    body: [h("p", null, `${LEAVE_MESSAGE} They'll be lost if you leave.`)],
    actions: [{ label: "Stay", value: false }, { label: "Leave", value: true, danger: true }],
  });
  if (leave) leaveGuard = null;
  return !!leave;
}

function signedInAs(me) {
  setUploadOwner(me?.signedIn ? me.id : null);
}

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
      h("li", null, h("a", { href: "#/colors" }, icon("palette"), h("span", null, "Find my colors"))),
      h("li", null, h("a", { href: "#/gaps" }, icon("wardrobe"), h("span", null, "Wardrobe gaps"))),
      h("li", null, h("a", { href: "#/sizes" }, icon("wardrobe"), h("span", null, "Your sizes"))),
      h("li", null, h("a", { href: "#/trips" }, icon("trips"), h("span", null, "Trip packing"))),
      h("li", null, h("a", { href: "#/packing-lists" }, icon("trips"), h("span", null, "Packing lists"))),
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
      h("span", null, h("a", { href: "#/settings" }, "Settings"), " · ", h("a", { href: "#/settings?section=chatgpt" }, "Connect ChatGPT"))),
    h("nav", { class: "tabbar", "aria-label": "Main" }, tabLinks),
    panel);
  return { root, main, links: [...navLinks, ...tabLinks], account, owner };
}

// `quiet` renders the page off screen and swaps it in when it's ready, so replacing the saved copy with the
// api's answer doesn't flash a loading state.
async function render({ quiet = false } = {}) {
  const token = ++renderToken;
  const isCurrent = () => token === renderToken;
  // A view with unsaved work registers a check here; leaving the page asks first. Cleared on every render.
  const setLeaveGuard = (fn) => { if (isCurrent()) leaveGuard = fn; };
  cleanup?.();
  cleanup = null;
  leaveGuard = null;
  const { path, query } = parse();
  const match = ROUTES.map(([re, view, section, opts]) => ({ m: path.match(re), view, section, opts: opts ?? {} })).find((r) => r.m);
  const app = document.getElementById("app");

  if (!ctx.me) {
    try {
      await ctx.reloadMe();
    } catch (e) {
      if (isCurrent()) clear(app, h("div", { class: "auth" }, failure(e, () => render())));
      return;
    }
    if (!isCurrent()) return;
  }
  signedInAs(ctx.me);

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
    closeWhatsNew();
    const box = h("div", { class: "auth" });
    clear(app, box);
    const result = await match.view.render(box, { params: match.m.slice(1), query, ctx, ...match.opts, isCurrent, setLeaveGuard });
    if (!isCurrent()) {
      if (typeof result === "function") result();
      return;
    }
    cleanup = typeof result === "function" ? result : null;
    return;
  }

  if (!shell) {
    shell = buildShell();
    clear(app, shell.root);
    whatsNewDue = true;
  }
  shell.account.textContent = ctx.me.displayName;
  shell.owner.textContent = `${ctx.me.displayName}'s wardrobe`;
  for (const a of shell.links) {
    if (a.dataset.key === match.section) a.setAttribute("aria-current", "page");
    else a.removeAttribute("aria-current");
  }

  const main = shell.main;
  // Each render gets its own container, so a view that finishes after the person has moved on writes into a
  // detached element instead of the page they're on now.
  const page = h("div", null, quiet ? null : loading());
  if (!quiet) clear(main, page);
  try {
    const result = await match.view.render(page, { params: match.m.slice(1), query, ctx, ...match.opts, isCurrent, setLeaveGuard });
    if (token !== renderToken) {
      if (typeof result === "function") result();
      return;
    }
    cleanup = typeof result === "function" ? result : null;
    if (quiet) clear(main, page);
  } catch (e) {
    if (token === renderToken) clear(main, h("div", null, failure(e, () => render())));
    return;
  }
  if (token !== renderToken) return;
  if (document.activeElement === document.body) main.focus({ preventScroll: true });
  // Only once the first signed-in page has loaded, so it never covers a sign-in form.
  if (whatsNewDue && ctx.me?.signedIn && !savedCopy) {
    whatsNewDue = false;
    showWhatsNew();
  }
}

function closeWhatsNew() {
  const open = whatsNew;
  whatsNew = null;
  open?.close();
}

async function showWhatsNew() {
  const notes = ctx.me.whatsNew ?? [];
  if (!notes.length || whatsNew) return;
  const account = ctx.me.id;
  await dialog({
    title: "What's new",
    body: notes.map((n) => h("section", { class: "stack" }, h("h3", null, n.title), h("ul", { class: "stack" }, n.items.map((i) => h("li", null, i))))),
    actions: [{ label: "Got it", value: true, primary: true }],
    onOpen: (d) => { whatsNew = d; },
  });
  // Closed because the person was signed out: show it again after they sign back in.
  const closedBySignOut = !whatsNew;
  whatsNew = null;
  if (closedBySignOut || !ctx.me?.signedIn || ctx.me.id !== account) return;
  try {
    await patch("/api/me", { seenRelease: ctx.me.release });
    ctx.me.whatsNew = [];
  } catch { /* shown again next time */ }
}

async function signOut(everywhere = false) {
  if (!(await confirmLeave())) return;
  await post(everywhere ? "/api/auth/signout-everywhere" : "/api/auth/signout");
  ctx.me = { signedIn: false };
  signedInAs(ctx.me);
  shell = null;
  leaveGuard = null;
  closeWhatsNew();
  location.hash = "#/signin";
}
ctx.signOut = signOut;

// Each history entry remembers its position, so a guarded move can be undone by stepping back to the page
// instead of rewriting an entry. Rewriting would lose where Back or a link was going if the person stays.
let position = Number.isInteger(history.state?.position) ? history.state.position : 0;
if (history.state?.position !== position) history.replaceState({ ...history.state, position }, "");
let returning = null;

window.addEventListener("hashchange", async () => {
  // An entry without a position is new, from a link or a hash assignment.
  const fresh = !Number.isInteger(history.state?.position);
  const arrived = fresh ? position + 1 : history.state.position;
  if (fresh) history.replaceState({ ...history.state, position: arrived }, "");
  const step = arrived - position;
  position = arrived;

  if (returning) {
    // This is the step back to the unsaved page, so it stays as it is.
    const done = returning;
    returning = null;
    done();
    return;
  }
  if (leaveGuard?.() && step !== 0) {
    if (asking) {
      // Already asking about this page, so undo the extra move too.
      returning = () => {};
      history.go(-step);
      return;
    }
    asking = true;
    await new Promise((resolve) => {
      returning = resolve;
      history.go(-step);
      // If the browser can't step back, ask anyway rather than wait forever.
      setTimeout(() => { if (returning === resolve) { returning = null; resolve(); } }, 1000);
    });
    const leave = await confirmLeave().finally(() => { asking = false; });
    if (leave) history.go(step);
    return;
  }
  window.scrollTo(0, 0);
  render();
});
window.addEventListener("beforeunload", (e) => {
  if (!leaveGuard?.()) return;
  e.preventDefault();
  e.returnValue = LEAVE_MESSAGE;
});
window.addEventListener("cloakroom:signedout", () => {
  leaveSaved();
  if (!ctx.me?.signedIn) return;
  ctx.me = { signedIn: false };
  signedInAs(ctx.me);
  shell = null;
  leaveGuard = null;
  closeWhatsNew();
  toast("You've been signed out.");
  render();
});
startWaking({ retry: async () => {
  if (savedCopy) return catchUp();
  if (await confirmLeave()) render();
} });

function leaveSaved() {
  if (!savedCopy) return;
  savedCopy = false;
  showSaved(false);
  window.dispatchEvent(new CustomEvent("cloakroom:saved", { detail: { state: "updated" } }));
}

// After Cloakroom scales to zero, its containers and database take up to a minute and a half to start. Rather
// than wait, show the screens as they were last time, from this device, then swap in the api's answers.
async function start() {
  const owner = savedOwner();
  const me = owner ? await recall(owner, "/api/me") : undefined;
  if (!me?.signedIn || me.id !== owner) return render();
  ctx.me = me;
  savedCopy = true;
  showSaved(true);
  window.dispatchEvent(new CustomEvent("cloakroom:saved", { detail: { state: "updating" } }));
  render();
  catchUp();
}

async function catchUp() {
  const saved = ctx.me;
  let me;
  try {
    me = await get("/api/me", { fresh: true });
  } catch (e) {
    // Signed out is handled by the cloakroom:signedout listener.
    if (e.status !== 401 && savedCopy) window.dispatchEvent(new CustomEvent("cloakroom:saved", { detail: { state: "failed" } }));
    return;
  }
  if (!savedCopy) return;
  if (!me?.signedIn || me.id !== saved?.id) {
    // The session ended, or this browser is now someone else's: nothing saved may stay on screen.
    await forget();
    leaveSaved();
    ctx.me = me;
    shell = null;
    leaveGuard = null;
    closeWhatsNew();
    render();
    return;
  }
  ctx.me = me;
  leaveSaved();
  // Someone already typing keeps their page; the next move loads fresh.
  if (!leaveGuard?.()) render({ quiet: true });
}

start();
