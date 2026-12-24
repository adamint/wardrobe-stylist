import { get, post, patch, del, upload, download } from "../api.js";
import { h, clear, act, toast, dialog, confirmAction, field, frame, copy, shortDate, cap, savedValue, disclosure, serialized } from "../ui.js";
import { hasCamera } from "../upload.js";
import { PORTRAIT_VIEWS, sortPortraits } from "../portraits.js";
import { addPortraits, VIEW_HELP } from "../portrait-upload.js";
import { placeInput, placeField } from "../place-input.js";
import { LIMITS, checkLength, checkEmail, checkPassword, checkFields, showFieldError, clearOnInput } from "../validation.js";
import { newestFirst, shareCaption, shareHref } from "../sharing.js";

// Clothing color names that CSS doesn't know, so swatches aren't blank.
const COLOR_HINTS = {
  camel: "#c19a6b", charcoal: "#36454f", burgundy: "#800020", cream: "#f5efdc", oatmeal: "#dcd0b9", stone: "#bdb5a6",
  ecru: "#e8dfc8", rust: "#b7410e", mustard: "#d4a017", sage: "#9caf88", forest: "#228b22", cobalt: "#263eaa",
  denim: "#3b5b92", "light blue": "#a7c7e7", "dark blue": "#1f2f5a", "dark green": "#1f4d2f", "light gray": "#cfcfcf", "dark gray": "#4a4a4a",
  // CSS's own brown, navy, blue, khaki and green are far from the fabric colors they name.
  brown: "#6b4a32", navy: "#1f2a44", blue: "#2f5fa7", khaki: "#c3b091", green: "#3f6e45",
  multi: "linear-gradient(135deg,#c0392b,#f1c40f,#2980b9)", multicolor: "linear-gradient(135deg,#c0392b,#f1c40f,#2980b9)",
};

export function colorSwatch(name, caption) {
  const key = String(name ?? "").toLowerCase().trim();
  const fill = COLOR_HINTS[key] ?? (CSS.supports("color", key.replace(/\s+/g, "")) ? key.replace(/\s+/g, "") : "transparent");
  return h("span", { class: "swatch" }, h("i", { style: `background:${fill}`, "aria-hidden": "true" }), h("span", null, cap(key)), caption ? h("span", { class: "muted" }, caption) : null);
}

const SECTIONS = [
  ["profile", "Profile"],
  ["style", "Style preferences"],
  ["colors", "Colors"],
  ["portraits", "Portraits"],
  ["chatgpt", "ChatGPT"],
  ["purchases", "Receipts"],
  ["sharing", "Sharing"],
  ["reminders", "Reminders"],
  ["data", "Your data"],
  ["security", "Sign-in and security"],
];

export async function render(root, { query, ctx }) {
  ctx.title("Settings");
  const me = ctx.me;
  const sections = me.isAdmin ? [...SECTIONS, ["family", "Family access"]] : SECTIONS;
  const body = h("div", { class: "stack-lg settings-body" });
  const nav = h("nav", { class: "settings-nav", "aria-label": "Settings sections" }, sections.map(([id, label]) => h("a", { href: `#/settings?section=${id}`, "data-section": id,
    onclick: (e) => { e.preventDefault(); show(id, true); } }, label)));
  const layout = h("div", { class: "settings" }, nav, body);
  clear(root,
    h("div", { class: "page-head" }, h("div", null, h("h1", null, "Settings"), h("p", { class: "lead" }, `Signed in as ${me.email}.`))),
    layout);

  // On a phone the sections are pages of their own: the menu shows one at a time instead of a very long scroll.
  // Wider screens show every section and the menu jumps to it.
  const narrow = matchMedia("(max-width: 820px)");
  const show = (id, jump) => {
    if (!sections.some(([key]) => key === id)) id = sections[0][0];
    for (const a of nav.querySelectorAll("a")) {
      if (a.dataset.section === id) a.setAttribute("aria-current", "true");
      else a.removeAttribute("aria-current");
    }
    // On a phone the menu scrolls sideways, so keep the current section's pill in view.
    const current = nav.querySelector("[aria-current]");
    if (current && narrow.matches) nav.scrollLeft += current.getBoundingClientRect().left - nav.getBoundingClientRect().left - 24;
    for (const p of body.querySelectorAll(":scope > section")) p.classList.toggle("is-current", p.id === id);
    if (!jump) return;
    history.replaceState(history.state, "", `#/settings?section=${id}`);
    if (narrow.matches) {
      if (nav.getBoundingClientRect().top < 0) nav.scrollIntoView({ block: "start" });
    } else document.getElementById(id)?.scrollIntoView({ behavior: "smooth", block: "start" });
  };

  const browserZone = Intl.DateTimeFormat().resolvedOptions().timeZone || "";
  const [profile, palette, portraits, tokens, mine, withMe, reminders] = await Promise.all([
    get("/api/profile"), get("/api/palette"), get("/api/portraits"), get("/api/tokens"), get("/api/shares"), get("/api/shared"),
    get(`/api/reminders?timeZone=${encodeURIComponent(browserZone)}`).catch(() => null),
  ]);

  const tokenDisclosure = { open: false };
  const panel = (id, title, ...kids) => h("section", { class: "panel stack anchor-target", id, "aria-labelledby": `${id}-title` },
    h("h2", { id: `${id}-title` }, title), kids);

  // Profile saves run one at a time and build their changes from the profile the previous save returned, so two
  // quick "Forget" clicks don't resend a note the first one removed.
  const queue = serialized();
  const saveProfile = (changes, message = "Saved.") => queue(async () => {
    Object.assign(profile, await patch("/api/profile", typeof changes === "function" ? changes() : changes));
    toast(message);
  });

  // Profile
  const nameI = h("input", { type: "text", name: "displayName", value: me.displayName, autocomplete: "name", maxlength: LIMITS.displayName, required: true });
  const city = placeInput({ value: me.city ?? "", label: "City" });
  clearOnInput(nameI);
  const profilePanel = panel("profile", "Profile",
    h("form", { class: "stack", novalidate: true, onsubmit: act(async () => {
      const nameError = checkLength(nameI.value, LIMITS.displayName, "your name", { required: true });
      showFieldError(nameI, nameError);
      const cityOk = city.validate();
      if (nameError) { nameI.focus(); return; }
      if (!cityOk) { city.input.focus(); return; }
      const p = city.picked;
      try {
        await patch("/api/me", { displayName: nameI.value, city: city.text,
          ...(p ? { latitude: p.latitude, longitude: p.longitude, timeZone: p.timeZone } : {}) });
      } catch (e) {
        // A place the api couldn't find goes under the city rather than in a toast.
        if (e.status === 400 && /place|city|find/i.test(e.message)) { city.showError(e.message); city.input.focus(); return; }
        throw e;
      }
      await ctx.reloadMe();
      toast("Saved.");
    }) },
      h("div", { class: "form-grid" }, field("Name", nameI), placeField("City", city, "Today's outfit uses this city's forecast.")),
      h("div", null, h("button", { class: "secondary", type: "submit" }, "Save profile"))));

  // Style preferences
  const notesList = h("ul", { class: "list" });
  const drawNotes = () => clear(notesList, profile.notes.length
    ? profile.notes.map((n) => h("li", null, h("span", null, n), h("button", { class: "quiet small-btn", type: "button", "aria-label": `Forget “${n}”`,
      onclick: act(() => saveProfile(() => ({ notes: profile.notes.filter((x) => x !== n) }), "Forgotten.").then(drawNotes)) }, "Forget")))
    : h("li", null, h("span", { class: "muted" }, "Nothing saved. The stylist asks before remembering anything.")));
  drawNotes();
  const newNote = h("input", { type: "text", class: "field-grow", "aria-label": "New preference", placeholder: "For example: I prefer a relaxed fit" });
  const setAi = savedValue(profile.allowAiProcessing, async (on) => {
    await saveProfile({ allowAiProcessing: on }, on ? "AI turned on." : "AI turned off.");
    return profile.allowAiProcessing;
  }, (on) => { aiToggle.checked = on; });
  const aiToggle = h("input", { type: "checkbox", checked: profile.allowAiProcessing, onchange: (e) => setAi(e.target.checked) });
  const stylePanel = panel("style", "Style preferences",
    h("h3", null, "Things the stylist remembers"),
    notesList,
    h("form", { class: "row", onsubmit: act(async () => {
      const typed = newNote.value;
      if (!typed.trim()) return;
      await saveProfile(() => ({ notes: [...profile.notes, typed.trim()] }));
      if (newNote.value === typed) newNote.value = "";
      drawNotes();
    }) }, newNote, h("button", { class: "secondary", type: "submit" }, "Add")),
    h("h3", null, "AI"),
    h("label", { class: "check" }, aiToggle, h("span", null, "Use AI for labeling, the stylist and try-on previews")),
    h("p", { class: "small muted" }, profile.aiConfigured
      ? "Your photos, labels and the details you add go to the household's AI service. With it off, labels and suggestions use built-in rules."
      : "No AI provider is configured right now. Labels, suggestions and the stylist use built-in rules, and your photos stay as you uploaded them."));

  // Colors
  const colorsPanel = panel("colors", "Colors",
    palette.palette.length ? [h("p", { class: "label" }, "Your palette"), h("div", { class: "swatches" }, palette.palette.map((c) => colorSwatch(c)))] : null,
    profile.likedColors.length ? h("p", { class: "small" }, `You like ${profile.likedColors.join(", ")}.`) : null,
    profile.avoidedColors.length ? h("p", { class: "small" }, `You avoid ${profile.avoidedColors.join(", ")}.`) : null,
    h("p", { class: "muted" }, "These shape outfit suggestions."),
    h("div", null, h("a", { class: "secondary", href: "#/colors" }, "Find my colors")));

  // Portraits, grouped by view: front, 45°, side, back, face.
  const portraitGrid = h("div", { class: "stack" });
  const reloadPortraits = async () => drawPortraits(await get("/api/portraits"));
  const drawPortraits = (list) => {
    const sorted = sortPortraits(list);
    clear(portraitGrid, sorted.length ? PORTRAIT_VIEWS.filter(([v]) => sorted.some((p) => p.view === v)).map(([view, label]) => h("div", { class: "stack" },
      h("h3", null, label),
      h("div", { class: "grid tight" }, sorted.filter((p) => p.view === view).map((p) => h("div", { class: "stack" },
        frame(p.url, `Portrait, ${label}`, { zoomable: true }),
        h("select", { "aria-label": "What this photo shows", value: p.view, onchange: act(async (e) => {
          try { await patch(`/api/portraits/${p.id}`, { view: e.target.value }); } finally { await reloadPortraits(); }
          toast("View changed.");
        }) }, PORTRAIT_VIEWS.map(([value, text]) => h("option", { value }, text))),
        h("button", { class: "danger small-btn", type: "button", onclick: act(async () => {
          if (!(await confirmAction("Delete this portrait?", "It and any previews made from it are hidden straight away. You can restore it from Recently deleted for 30 days."))) return;
          await del(`/api/portraits/${p.id}`);
          await reloadPortraits();
        }) }, "Delete")))))) : h("p", { class: "muted" }, "No portraits."));
  };
  drawPortraits(portraits);
  const add = (camera) => act(async () => { if (await addPortraits({ camera })) await reloadPortraits(); });
  const portraitsPanel = panel("portraits", "Portraits",
    h("p", { class: "muted" }, "Photos of you for try-on previews and color advice. Try-on previews need AI on."),
    h("p", { class: "small muted" }, VIEW_HELP),
    portraitGrid,
    h("div", { class: "row" },
      h("button", { class: "secondary", type: "button", onclick: add(false) }, "Add photos"),
      hasCamera() ? h("button", { class: "secondary", type: "button", onclick: add(true) }, "Take a photo") : null));

  // ChatGPT
  const mcpUrl = `${location.origin}/mcp`;
  const tokenList = h("ul", { class: "list" });
  let allTokens = false;
  // Only the newest few connections show at first, so a long history doesn't bury the rest of the page.
  const drawTokens = (list) => {
    const { shown, hidden } = newestFirst(list, allTokens ? Infinity : 5);
    drawTokenRows(shown, list);
    if (hidden) tokenList.append(h("li", null, h("button", { class: "quiet small-btn", type: "button", onclick: () => { allTokens = true; drawTokens(list); } },
      `Show all ${list.length} connections`)));
  };
  const drawTokenRows = (rows, list) => clear(tokenList, list.length ? rows.map((t) => h("li", null,
    h("div", null, h("strong", null, t.name || (t.kind === "pat" ? "Personal token" : "ChatGPT")),
      h("div", { class: "small muted" }, `${t.kind === "pat" ? "Personal token" : "Connected app"} · added ${shortDate(t.createdAt)}${t.lastUsedAt ? ` · last used ${shortDate(t.lastUsedAt)}` : " · not used yet"}${t.expiresAt ? ` · expires ${shortDate(t.expiresAt)}` : ""}`)),
    h("button", { class: "danger small-btn", type: "button", onclick: act(async () => {
      if (!(await confirmAction("Disconnect?", "Anything using this connection loses access to your wardrobe immediately.", "Disconnect"))) return;
      await del(`/api/tokens/${t.id}`);
      drawTokens(await get("/api/tokens"));
    }) }, "Disconnect"))) : h("li", null, h("span", { class: "muted" }, "Nothing connected.")));
  drawTokens(tokens);
  const chatgptPanel = panel("chatgpt", "ChatGPT",
    h("p", null, "Use your wardrobe from ChatGPT. It only sees your wardrobe, and changes still need your approval."),
    h("ol", { class: "stack numbered" },
      h("li", null, "On ChatGPT on the web, go to ", h("a", { href: "https://chatgpt.com/plugins", target: "_blank", rel: "noopener" }, "chatgpt.com/plugins"), ", select +, then Add custom MCP server."),
      h("li", null, "Name it Cloakroom, use this server URL and choose OAuth:",
        h("div", { class: "row mt-2" }, h("code", { class: "code" }, mcpUrl), h("button", { class: "secondary small-btn", type: "button", onclick: () => copy(mcpUrl) }, "Copy"))),
      h("li", null, "Select I understand and want to continue, then Create as a plugin, and install it from your personal plugins."),
      h("li", null, "In a chat, type @, pick Cloakroom, then sign in to Cloakroom when ChatGPT asks and approve the connection.")),
    h("p", { class: "small muted" }, "No Add custom MCP server option? Your ChatGPT plan doesn't allow custom apps. On a workspace plan, ask its admin. After Cloakroom updates, select Refresh on the plugin's page in ChatGPT."),
    h("h3", null, "Connections"),
    tokenList,
    disclosure("personal-token", "Personal token for other MCP clients", tokenDisclosure, "stack",
        h("p", { class: "small muted" }, "For clients that can't sign in with OAuth. Treat it like a password."),
        h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
          const name = h("input", { type: "text", name: "tokenName", value: "MCP client", maxlength: 100, autocomplete: "off" });
          const days = h("input", { type: "number", name: "tokenDays", min: 1, max: 365, inputmode: "numeric", value: 90 });
          const ok = await dialog({ title: "New personal token", body: [h("div", { class: "form-grid" }, field("Name", name), field("Expires after (days)", days))],
            actions: [{ label: "Cancel", value: false }, { label: "Create", primary: true, value: true }] });
          if (!ok) return;
          const { token } = await post("/api/tokens", { name: name.value, days: Number(days.value) || 90 });
          // The one-time reveal comes first, so a failed list refresh can't hide a token that's already active.
          await dialog({ title: "Copy your token now", body: [h("p", null, "It won't be shown again."), h("code", { class: "code" }, token),
            h("button", { class: "secondary small-btn", type: "button", onclick: () => copy(token) }, "Copy")], actions: [{ label: "Done", primary: true, value: null }] });
          try {
            drawTokens(await get("/api/tokens"));
          } catch {
            toast("The token was created, but the list couldn't refresh. Reload to see it.", { error: true });
          }
        }) }, "Create a token")));

  // Purchase evidence
  const purchasesPanel = panel("purchases", "Receipts",
    h("p", null, "Cloakroom never reads your inbox. To match a garment to its order, open it and add the order email, a PDF, a screenshot or a product link under Receipts."),
    h("p", { class: "small muted" }, "In ChatGPT, you can ask it to search a mail connector you've added there and pass the matching order to Cloakroom. Only the item details you approve are saved, never the full email."));

  // Sharing
  const sharingPanel = panel("sharing", "Sharing",
    h("p", { class: "muted" }, "Share an outfit or packing list from its page."),
    h("h3", null, "Shared with you"),
    h("ul", { class: "list" }, withMe.length ? withMe.map((s) => h("li", null,
      h("div", null, h("a", { href: shareHref(s) }, s.name ?? cap(s.resourceType)),
        h("div", { class: "small muted" }, `${shareCaption(s)} · ${shortDate(s.createdAt)} · view only`)))) : h("li", null, h("span", { class: "muted" }, "Nothing yet."))),
    h("h3", null, "You're sharing"),
    h("ul", { class: "list" }, mine.length ? mine.map((s) => h("li", null,
      h("div", null, h("a", { href: shareHref(s, true) }, s.name ?? cap(s.resourceType)),
        h("div", { class: "small muted" }, shareCaption(s, true))),
      h("button", { class: "danger small-btn", type: "button", "aria-label": `Stop sharing ${s.name ?? "this"} with ${s.grantee ?? "them"}`, onclick: act(async (e) => {
        await del(`/api/shares/${s.id}`);
        e.target.closest("li").remove();
        toast("Stopped sharing.");
      }) }, "Stop sharing"))) : h("li", null, h("span", { class: "muted" }, "Nothing shared."))));

  // Data
  const dataPanel = panel("data", "Your data",
    h("p", null, "Download everything in your wardrobe: original photos, approved catalog photos, labels, outfits, wear history, trips and preferences."),
    h("div", { class: "row" },
      h("button", { class: "secondary", type: "button", onclick: act(() => download("/api/export")) }, "Download export"),
      h("button", { class: "quiet", type: "button", onclick: act(async () => {
        const input = h("input", { type: "file", accept: ".zip,application/zip", hidden: true });
        document.body.append(input);
        const file = await new Promise((resolve) => { input.onchange = () => resolve(input.files[0]); input.oncancel = () => resolve(null); input.click(); });
        input.remove();
        if (!file) return;
        if (!(await confirmAction("Import this export?", "Pieces and outfits from the file are added to your wardrobe. Anything already here stays.", "Import", false))) return;
        const form = new FormData();
        form.append("file", file);
        const result = await upload("/api/import", form);
        toast(typeof result === "object" ? `Imported ${Object.entries(result).filter(([k, v]) => typeof v === "number" && v > 0 && IMPORTED[k]).map(([k, v]) => `${v} ${IMPORTED[k]}`).join(", ") || "nothing new"}.` : "Imported.");
      }) }, "Import an export")));

  const remindersPanel = reminders ? reminderPanel(panel, reminders, browserZone) : null;

  // Security
  const current = h("input", { type: "password", id: "current-password", name: "current-password", autocomplete: "current-password", required: true });
  const next = h("input", { type: "password", id: "new-password", name: "new-password", autocomplete: "new-password", required: true, minlength: 10 });
  clearOnInput(current, next);
  const securityPanel = panel("security", "Sign-in and security",
    h("form", { id: "password-form", class: "stack", method: "post", action: "#", novalidate: true, onsubmit: act(async (e) => {
      if (!checkFields([[current, current.value ? null : "Enter your current password."], [next, checkPassword(next.value)]])) return;
      try {
        await post("/api/me/password", { current: current.value, next: next.value });
      } catch (err) {
        if (err.status !== 400) throw err;
        checkFields([[/current/i.test(err.message) ? current : next, err.message]]);
        return;
      }
      e.target.reset();
      toast("Password changed. Other browsers and connected apps, including ChatGPT, are signed out.");
    }) },
      h("input", { type: "email", id: "password-username", name: "username", autocomplete: "username", value: me.email, hidden: true, readonly: true }),
      h("div", { class: "form-grid" }, field("Current password", current), field("New password", next, "At least 10 characters.")),
      h("div", null, h("button", { class: "secondary", type: "submit" }, "Change password"))),
    h("div", { class: "row" },
      h("button", { class: "secondary", type: "button", onclick: act(() => ctx.signOut()) }, "Sign out"),
      h("button", { class: "quiet", type: "button", onclick: act(async () => {
        if (!(await confirmAction("Sign out everywhere?", "Every browser and connected app is signed out, including ChatGPT.", "Sign out everywhere"))) return;
        await ctx.signOut(true);
      }) }, "Sign out everywhere")));

  append(body, profilePanel, stylePanel, colorsPanel, portraitsPanel, chatgptPanel, purchasesPanel, sharingPanel, ...(remindersPanel ? [remindersPanel] : []), dataPanel, securityPanel);
  if (me.isAdmin) body.append(await familyPanel(panel, me));

  const section = query.get("section");
  show(section ?? sections[0][0], false);
  if (section && !narrow.matches) document.getElementById(section)?.scrollIntoView({ block: "start" });
}

function append(el, ...kids) { el.append(...kids); }

const IMPORTED = { garments: "garments", outfits: "outfits", trips: "trips", packingLists: "packing lists", photos: "photos", skipped: "skipped" };

const WEEKDAYS = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
const hourLabel = (hour) => `${String(hour).padStart(2, "0")}:00`;

// Email reminders are off until the person turns them on. Times use this browser's time zone, which is saved with them.
function reminderPanel(panel, settings, browserZone) {
  const off = !settings.available;
  const packingI = h("input", { type: "checkbox", checked: settings.packingEnabled, disabled: off });
  const daysI = h("input", { type: "number", min: 1, max: 14, step: 1, inputmode: "numeric", value: settings.packingDaysBefore, required: true });
  const digestI = h("input", { type: "checkbox", checked: settings.digestEnabled, disabled: off });
  const dayI = h("select", null, WEEKDAYS.map((d, i) => h("option", { value: i }, d)));
  const hourI = h("select", null, Array.from({ length: 24 }, (_, i) => h("option", { value: i }, hourLabel(i))));
  dayI.value = String(settings.digestDay);
  hourI.value = String(settings.digestHour);
  const sync = () => {
    daysI.disabled = off || !packingI.checked;
    dayI.disabled = hourI.disabled = off || !digestI.checked;
  };
  packingI.addEventListener("change", sync);
  digestI.addEventListener("change", sync);
  sync();

  const zone = browserZone || settings.timeZone || "UTC";
  return panel("reminders", "Reminders",
    h("p", { class: "muted" }, `Optional emails to ${settings.email}. Each one has a link to stop it.`),
    off ? h("p", { class: "small muted" }, "Email isn't set up for Cloakroom yet.") : null,
    h("form", { class: "stack", onsubmit: act(async () => {
      const saved = await patch("/api/reminders", {
        packingEnabled: packingI.checked, packingDaysBefore: Number(daysI.value),
        digestEnabled: digestI.checked, digestDay: Number(dayI.value), digestHour: Number(hourI.value), timeZone: zone,
      });
      Object.assign(settings, saved);
      toast(saved.packingEnabled || saved.digestEnabled ? "Reminders saved." : "Reminders off.");
    }) },
      h("h3", null, "Packing reminder"),
      h("label", { class: "check" }, packingI, h("span", null, "Email me before a trip starts")),
      h("div", { class: "form-grid" }, field("Days before", daysI, "What's left to pack and the first days' forecast, at 08:00.")),
      h("h3", null, "Weekly digest"),
      h("label", { class: "check" }, digestI, h("span", null, "Email me a weekly round-up")),
      h("div", { class: "form-grid" }, field("Day", dayI), field("Time", hourI)),
      h("p", { class: "small muted" }, "Pieces waiting in To review, questions to answer, pieces you haven't worn in 90 days and trips coming up. If there's nothing to say, there's no email."),
      h("p", { class: "small muted" }, `Times are in ${zone.replaceAll("_", " ")}, this browser's time zone.`),
      h("div", null, h("button", { class: "secondary", type: "submit", disabled: off }, "Save reminders"))));
}

// Household AI usage this month, for the admin. Paid AI pauses at the monthly limits until the month ends.
async function aiUsageLine() {
  try {
    const u = await get("/api/admin/ai-usage");
    const plural = (n, one, many) => `${n.toLocaleString("en-US")} ${n === 1 ? one : many}`;
    const images = u.images >= u.imageLimit, text = u.text >= u.textLimit;
    const paused = images && text ? " AI is paused until next month." : images ? " Images are paused until next month." : text ? " AI requests are paused until next month." : "";
    const n = (v) => v.toLocaleString("en-US");
    return h("p", { class: "small muted" }, `AI this month: ${n(u.images)} of ${plural(u.imageLimit, "image", "images")}, ${n(u.text)} of ${plural(u.textLimit, "request", "requests")}.${paused}`);
  } catch {
    return null;
  }
}

async function familyPanel(panel, me) {
  const invitesList = h("ul", { class: "list" });
  const accountsList = h("ul", { class: "list" });
  const draw = async () => {
    const [invites, accounts] = await Promise.all([get("/api/admin/invites"), get("/api/admin/accounts")]);
    const open = invites.filter((i) => !i.acceptedAt && !i.revokedAt && new Date(i.expiresAt) > new Date());
    clear(invitesList, open.length ? open.map((i) => h("li", null,
      h("div", null, h("strong", null, i.displayName || i.email), h("div", { class: "small muted" }, `${i.email} · expires ${shortDate(i.expiresAt)}`)),
      h("button", { class: "danger small-btn", type: "button", onclick: act(async () => { await del(`/api/admin/invites/${i.id}`); await draw(); toast("Invitation revoked."); }) }, "Revoke")))
      : h("li", null, h("span", { class: "muted" }, "No open invitations.")));
    clear(accountsList, accounts.map((a) => h("li", null,
      h("div", null, h("strong", null, a.displayName), h("div", { class: "small muted" }, `${a.email}${a.isAdmin ? " · admin" : ""}${a.revokedAt ? " · access revoked" : ""}`)),
      a.id === me.id ? h("span", { class: "small muted" }, "You") : a.revokedAt
        ? h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => { await post(`/api/admin/accounts/${a.id}/restore`); await draw(); }) }, "Restore access")
        : h("div", { class: "row" },
          h("button", { class: "secondary small-btn", type: "button", onclick: act(() => resetLink(a)) }, "Reset link"),
          h("button", { class: "danger small-btn", type: "button", onclick: act(async () => {
            if (!(await confirmAction(`Revoke ${a.displayName}'s access?`, "They're signed out everywhere, including ChatGPT. Their wardrobe is kept, and you can restore access later.", "Revoke"))) return;
            await post(`/api/admin/accounts/${a.id}/revoke`);
            await draw();
          }) }, "Revoke access")))));
  };
  const resetLink = async (a) => {
    const res = await post(`/api/admin/accounts/${a.id}/reset-link`);
    await dialog({ title: `Reset link for ${a.displayName}`, body: [
      h("p", null, `Send ${a.displayName} this link so they can choose a new password. It works once and expires in ${res.expiresInHours} hours. Making another one cancels this one.`),
      h("code", { class: "code" }, res.url),
      h("button", { class: "secondary small-btn", type: "button", onclick: () => copy(res.url) }, "Copy link")], actions: [{ label: "Done", primary: true, value: null }] });
  };
  await draw();
  const email = h("input", { type: "email", required: true, autocomplete: "off", "data-1p-ignore": "", "data-lpignore": "true", "data-keeper-lockout": "" });
  const name = h("input", { type: "text", autocomplete: "off", maxlength: LIMITS.displayName, "data-1p-ignore": "", "data-lpignore": "true", "data-keeper-lockout": "" });
  clearOnInput(email, name);
  return panel("family", "Family access",
    h("form", { class: "stack", novalidate: true, onsubmit: act(async (e) => {
      if (!checkFields([[email, checkEmail(email.value)], [name, checkLength(name.value, LIMITS.displayName, "the name")]])) return;
      let res;
      try {
        res = await post("/api/admin/invites", { email: email.value.trim(), displayName: name.value.trim() || undefined });
      } catch (err) {
        if (err.status !== 400) throw err;
        checkFields([[/name/i.test(err.message) && !/email/i.test(err.message) ? name : email, err.message]]);
        return;
      }
      e.target.reset();
      await draw();
      const link = `${location.origin}/#/join?code=${encodeURIComponent(res.code)}&email=${encodeURIComponent(res.email)}`;
      await dialog({ title: "Send this invitation", body: [
        h("p", null, `Send ${res.email} this link. It works once and expires in ${res.expiresInDays} days. It won't be shown again.`),
        h("code", { class: "code" }, link),
        h("button", { class: "secondary small-btn", type: "button", onclick: () => copy(link) }, "Copy link")], actions: [{ label: "Done", primary: true, value: null }] });
    }) },
      h("div", { class: "form-grid" }, field("Email", email), field("Name", name)),
      h("div", null, h("button", { class: "secondary", type: "submit" }, "Invite"))),
    h("h3", null, "Open invitations"), invitesList,
    h("h3", null, "People"), accountsList,
    await aiUsageLine());
}
