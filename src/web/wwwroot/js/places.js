// The place picker's logic, kept apart from the DOM so it can be tested in node.

export const PICK_ERROR = "Pick a place from the list.";
export const SEARCH_DELAY_MS = 250;
export const MIN_QUERY = 2;

// What a saved place looks like on a profile or trip stop.
export function placeFromCandidate(c) {
  return { place: c.name, label: c.label, latitude: c.latitude, longitude: c.longitude, timeZone: c.timeZone ?? null };
}

// The second line of an option: "District of Columbia, United States".
export function placeDetail(c) {
  return [c.region, c.country ?? c.countryCode].filter((s) => s && s !== c.name).join(", ");
}

// Arrow keys move through the options and wrap. -1 means nothing is highlighted.
export function moveActive(index, count, key) {
  if (count <= 0) return -1;
  if (key === "ArrowDown") return index < 0 || index >= count - 1 ? 0 : index + 1;
  if (key === "ArrowUp") return index <= 0 ? count - 1 : index - 1;
  if (key === "Home") return 0;
  if (key === "End") return count - 1;
  return index;
}

// Free text is fine while it's still the place that was saved before (older cities keep working), when it's empty and
// optional, or when the search is down so nothing could be picked. Anything else has to come from the list.
export function placeError({ text, picked, initial, required = false, searchDown = false }) {
  const typed = (text ?? "").trim();
  if (!typed) return required ? "Enter a place." : null;
  if (picked && typed === picked.label) return null;
  if (initial && typed === initial.trim()) return null;
  if (searchDown) return null;
  return PICK_ERROR;
}

// Runs `fn` once typing pauses. `cancel` drops a pending call.
export function debounce(fn, ms = SEARCH_DELAY_MS, timers = globalThis) {
  let handle = null;
  const run = (...args) => {
    if (handle !== null) timers.clearTimeout(handle);
    handle = timers.setTimeout(() => { handle = null; fn(...args); }, ms);
  };
  run.cancel = () => {
    if (handle !== null) timers.clearTimeout(handle);
    handle = null;
  };
  return run;
}

// Only the newest search's answer is shown, so a slow reply to "Wash" can't replace the results for "Washington DC".
export function latestOnly() {
  let seq = 0;
  return {
    next: () => ++seq,
    isLatest: (n) => n === seq,
    cancel: () => { seq += 1; },
  };
}

// A small client cache, so going back and forth between steps doesn't search again.
export function searchCache(limit = 50) {
  const map = new Map();
  const key = (q) => q.trim().toLowerCase().replace(/\s+/g, " ");
  return {
    get: (q) => map.get(key(q)),
    set: (q, results) => {
      if (map.size >= limit) map.delete(map.keys().next().value);
      map.set(key(q), results);
    },
  };
}
