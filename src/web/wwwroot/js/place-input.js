import { get } from "./api.js";
import { h, clear } from "./ui.js";
import { placeDetail, placeError, moveActive, debounce, latestOnly, searchCache, MIN_QUERY } from "./places.js";

const cache = searchCache();
let nextId = 0;

// A place search field (ARIA combobox). Picking an option keeps its coordinates and time zone, so saving never has to
// guess from free text. `initial` is the place already saved, which stays valid until it's edited.
export function placeInput({ value = "", picked = null, initial: saved, label = "Place", placeholder = "City or place", required = false, onChange } = {}) {
  const id = `place-${++nextId}`;
  const initial = saved !== undefined ? saved : picked ? null : value;
  let chosen = picked;
  let options = [];
  let active = -1;
  let searchDown = false;
  const seq = latestOnly();

  const input = h("input", {
    type: "text", id, value: picked?.label ?? value, placeholder, autocomplete: "off", spellcheck: "false",
    role: "combobox", "aria-autocomplete": "list", "aria-expanded": "false", "aria-controls": `${id}-list`, "aria-label": label,
  });
  const list = h("ul", { id: `${id}-list`, class: "combo-list", role: "listbox", "aria-label": label, hidden: true });
  const status = h("span", { class: "sr", role: "status", "aria-live": "polite" });
  const error = h("p", { class: "field-error", id: `${id}-error`, hidden: true });
  input.setAttribute("aria-describedby", error.id);
  const el = h("div", { class: "combo" }, input, list, status, error);

  const open = (yes) => {
    list.hidden = !yes;
    input.setAttribute("aria-expanded", String(yes));
    if (!yes) { active = -1; input.removeAttribute("aria-activedescendant"); }
  };
  const highlight = (i) => {
    active = i;
    list.querySelectorAll("[role=option]").forEach((li, n) => li.setAttribute("aria-selected", String(n === i)));
    if (i < 0) { input.removeAttribute("aria-activedescendant"); return; }
    input.setAttribute("aria-activedescendant", `${id}-opt-${i}`);
    list.children[i]?.scrollIntoView?.({ block: "nearest" });
  };
  const paint = (results, query) => {
    options = results;
    active = -1;
    clear(list, results.map((c, i) => h("li", { id: `${id}-opt-${i}`, role: "option", "aria-selected": "false", class: "combo-option",
      onpointerdown: (e) => e.preventDefault(),
      onclick: () => pick(i) },
      h("span", { class: "combo-name" }, c.name), placeDetail(c) ? h("span", { class: "combo-detail" }, placeDetail(c)) : null)));
    if (!results.length) list.append(h("li", { class: "combo-empty", role: "presentation" }, `No places match “${query}”. Try the city name, then a comma and the state or country.`));
    status.textContent = results.length ? `${results.length} ${results.length === 1 ? "place" : "places"} found. Use the arrow keys to choose.` : "No places found.";
    open(document.activeElement === input);
  };

  const search = async (query) => {
    const n = seq.next();
    const hit = cache.get(query);
    if (hit) { paint(hit, query); return; }
    try {
      const results = await get(`/api/places?q=${encodeURIComponent(query)}`);
      searchDown = false;
      cache.set(query, results);
      if (seq.isLatest(n) && input.value.trim() === query) paint(results, query);
    } catch (e) {
      if (!seq.isLatest(n)) return;
      searchDown = e.status === 503 || !e.status;
      open(false);
      status.textContent = "";
      setError(searchDown ? "Place search isn't available right now, so this place will be checked when you save." : e.message, !searchDown);
    }
  };
  const later = debounce(search);

  const setError = (message, invalid = true) => {
    error.hidden = !message;
    error.textContent = message ?? "";
    error.classList.toggle("is-note", !invalid);
    if (message && invalid) input.setAttribute("aria-invalid", "true");
    else input.removeAttribute("aria-invalid");
  };

  const pick = (i) => {
    const c = options[i];
    if (!c) return;
    chosen = c;
    input.value = c.label;
    open(false);
    setError(null);
    status.textContent = `${c.label} chosen.`;
    onChange?.(c, c.label);
  };

  input.addEventListener("input", () => {
    chosen = null;
    setError(null);
    const q = input.value.trim();
    onChange?.(null, input.value);
    if (q.length < MIN_QUERY) { later.cancel(); seq.cancel(); open(false); return; }
    later(q);
  });
  input.addEventListener("focus", () => {
    const q = input.value.trim();
    if (!chosen && q.length >= MIN_QUERY && q !== initial?.trim()) later(q);
  });
  input.addEventListener("keydown", (e) => {
    const expanded = !list.hidden && options.length > 0;
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (list.hidden && options.length) open(true);
      highlight(moveActive(active, options.length, e.key));
    } else if ((e.key === "Home" || e.key === "End") && expanded && active >= 0) {
      e.preventDefault();
      highlight(moveActive(active, options.length, e.key));
    } else if (e.key === "Enter" && expanded) {
      // Enter takes the highlighted place, or the best match, rather than submitting the form.
      e.preventDefault();
      pick(active >= 0 ? active : 0);
    } else if (e.key === "Escape" && !list.hidden) {
      // Close the list without closing a dialog around it.
      e.preventDefault();
      e.stopPropagation();
      open(false);
    }
  });
  input.addEventListener("blur", () => {
    open(false);
    if (input.value.trim() && !chosen) {
      const message = placeError({ text: input.value, picked: chosen, initial, required, searchDown });
      if (message) setError(message);
    }
  });

  return {
    el,
    input,
    get picked() { return chosen; },
    get text() { return input.value.trim(); },
    // Shows an error from the api, such as a place it couldn't find.
    showError(message) { setError(message); },
    // Shows the inline error and returns false when the place still needs picking.
    validate() {
      const message = placeError({ text: input.value, picked: chosen, initial, required, searchDown });
      if (message) {
        setError(message);
        return false;
      }
      if (!error.classList.contains("is-note")) setError(null);
      return true;
    },
  };
}

// The labeled field around a place input. It isn't a <label> wrapper, since the list of places can't sit inside one.
export function placeField(label, place, hint) {
  const caption = h("label", { for: place.input.id }, label);
  place.input.removeAttribute("aria-label");
  return h("div", { class: "field" }, caption, place.el, hint ? h("span", { class: "hint" }, hint) : null);
}
