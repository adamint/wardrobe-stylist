import { cacheable, claim, forget, recall, remember } from "./cache.js";

export class ApiError extends Error {
  constructor(status, message, body) {
    super(message);
    this.status = status;
    this.body = body;
  }
}

const fallback = {
  401: "You're signed out. Sign in again to continue.",
  403: "You don't have access to that.",
  404: "That couldn't be found. It may have been deleted.",
  409: "This changed on another device. Showing the latest version.",
  413: "That file is too large.",
  429: "Too many attempts. Wait a minute and try again.",
  502: "Cloakroom is still waking up. Try again in a moment.",
  503: "Cloakroom is still waking up. Try again in a moment.",
  504: "Cloakroom is still waking up. Try again in a moment.",
};

// The account this tab is signed in as. Every request names it, reads included, so the api refuses them if
// another tab has since signed in as someone else: otherwise this tab could show or change the other wardrobe.
let account = null;
export function setAccount(id) {
  account = id ?? null;
  // Saved answers belong to one account. Anyone else, or nobody, wipes them.
  claim(account);
}

// While the api starts after scaling to zero, reads of the main screens come from this device's saved copy
// (see cache.js) so the app shows something straight away. `fresh` skips it.
let showingSaved = false;
export function showSaved(on) {
  showingSaved = !!on;
}
export const isShowingSaved = () => showingSaved;

// Only requests that come before a session skip it. Sign-out and sign-out-everywhere act on the current
// session, so a stale tab mustn't be able to end someone else's. Password resets are for people who can't sign in.
const BEFORE_SESSION = new Set(["/api/auth/signin", "/api/auth/signup", "/api/auth/forgot", "/api/auth/reset"]);
export function accountFor(path, as = account) {
  return BEFORE_SESSION.has(path.split("?")[0]) ? null : as ?? null;
}

export async function api(method, path, body, { form, account: as, blob = false, fresh = false } = {}) {
  // The api rejects cookie-authenticated writes without this header, which blocks cross-site form posts.
  const headers = { "X-Cloakroom": "1", Accept: "application/json" };
  const sentAccount = accountFor(path, as ?? account);
  if (sentAccount) headers["X-Cloakroom-Account"] = sentAccount;
  const saves = method === "GET" && !blob && !!sentAccount && cacheable(path);
  if (saves && showingSaved && !fresh) {
    const saved = await recall(sentAccount, path);
    if (saved !== undefined) return saved;
  }
  let payload;
  if (form) payload = form;
  else if (body !== undefined) {
    headers["Content-Type"] = "application/json";
    payload = JSON.stringify(body);
  }

  // Cloakroom sleeps when nobody's using it, so the first calls after a while can fail while it starts.
  // Requests that are safe to repeat try again until it's up; anything else fails as it would have.
  const retryable = isRetryable(method, body, form);
  const started = clock.now();
  let stopWatching = retryable ? watchSlowStart() : () => {};
  let res;
  let failed;
  try {
    for (let attempt = 1; ; attempt++) {
      let transient;
      let limited = false;
      // While Cloakroom starts, the gateway can hold a request for minutes, so a repeatable one gives up when the budget runs out.
      const abort = retryable ? new AbortController() : null;
      const deadline = abort ? clock.timer(() => abort.abort(), Math.max(0, RETRY_BUDGET_MS - (clock.now() - started))) : null;
      try {
        res = await fetch(path, { method, headers, body: payload, credentials: "same-origin", signal: abort?.signal });
        failed = res.ok ? null : await readBody(res);
        // A 429 comes from Cloudflare's rate limit in front of the site: repeatable requests wait it out.
        limited = res.status === 429;
        transient = !res.ok && (limited || isTransient(res.status, failed.data));
      } catch {
        res = null;
        transient = true;
      } finally {
        if (deadline) clock.cancel(deadline);
      }
      if (!transient) break;
      if (!retryable) break;
      const wait = retryDelay(attempt, res?.headers.get("Retry-After"));
      if (clock.now() - started + wait > RETRY_BUDGET_MS) {
        if (!limited) wakeState("failed");
        break;
      }
      if (!limited) wakeState("waking");
      else {
        // The edge answered, so this isn't a cold start: waiting out its limit doesn't show the waking state.
        stopWatching();
        stopWatching = () => {};
      }
      await clock.sleep(wait);
    }
  } finally {
    stopWatching();
  }
  if (!res) throw new ApiError(0, "Can't reach Cloakroom. Check your connection and try again.");
  // Any answer from the api, even a refusal, means it's awake.
  if (!isTransient(res.status, failed?.data)) wakeState("awake");
  // Sign-in, sign-up (joining included) and password resets switch the session cookie, so the tab adopts the account they return,
  // and signing out clears it. Otherwise the next request would still name the old account and be refused.
  const route = path.split("?")[0];
  if (res.ok && (route === "/api/auth/signout" || route === "/api/auth/signout-everywhere")) setAccount(null);
  if (res.status === 204) return null;
  if (res.ok && blob) return { blob: await res.blob(), filename: filenameOf(res.headers.get("Content-Disposition")) };
  const { data } = failed ?? await readBody(res);
  if (res.ok && BEFORE_SESSION.has(route) && data?.id) setAccount(data.id);
  if (res.ok && saves) remember(sentAccount, path, data);
  // A change the api accepted for this account means it's up and the saved copy is out of date, so reads go to it again.
  if (res.ok && method !== "GET" && sentAccount) showingSaved = false;
  if (!res.ok) {
    if (res.status === 401 && !path.startsWith("/api/auth/")) {
      forget();
      window.dispatchEvent(new CustomEvent("cloakroom:signedout"));
    }
    const message = errorMessage(res.status, data);
    const err = new ApiError(res.status, message, data);
    err.accountMismatch = res.status === 409 && !!sentAccount && data?.code === "account-mismatch";
    if (err.accountMismatch) forget();
    if (err.accountMismatch) window.dispatchEvent(new CustomEvent("cloakroom:accountchanged", { detail: { message } }));
    throw err;
  }
  return data;
}

// Cloakroom's own errors carry { error }; framework rejections (bad form data, say) are problem details.
// Cloudflare's rate-limit answers also have a detail, written for site owners ("You are being rate-limited by the
// website owner's configuration"), so those get ours, whatever status they came with.
const EDGE_TEXT = /rate.?limit|error code:? ?10\d\d|cloudflare/i;
export function errorMessage(status, data) {
  const own = status !== 429 && data && typeof data === "object" && (data.error || data.detail);
  if (typeof own === "string" && own && !EDGE_TEXT.test(own)) return own;
  if (status === 429 || (typeof own === "string" && EDGE_TEXT.test(own))) return fallback[429];
  return fallback[status] || "Something went wrong. Try again.";
}

async function readBody(res) {
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = text; }
  return { data };
}

export const RETRY_BUDGET_MS = 90_000;
const SLOW_START_MS = 2_000;
// Container Apps scales to zero a few minutes after the last request, so after this long the next call may be a cold start.
const ASLEEP_AFTER_MS = 5 * 60_000;

const clock = { now: () => Date.now(), sleep: (ms) => new Promise((r) => setTimeout(r, ms)), timer: (fn, ms) => setTimeout(fn, ms), cancel: (t) => clearTimeout(t) };
// Tests swap in a fake clock.
export function setClock(overrides) {
  Object.assign(clock, overrides);
}

// Reads, and writes carrying a requestId the api dedupes, can be sent again without doing anything twice.
export function isRetryable(method, body, form) {
  if (method === "GET" || method === "HEAD") return true;
  if (typeof body?.requestId === "string" && body.requestId) return true;
  return typeof form?.get === "function" && !!form.get("requestId");
}

// Gateway failures while a container starts, and the api's own "waking-up" while the database resumes.
// Cloakroom's other 503s (photo processing paused, say) carry an error message and aren't retried.
export function isTransient(status, data) {
  if (status === 502 || status === 504) return true;
  if (data && typeof data === "object" && data.code === "waking-up") return true;
  return status === 503 && !(data && typeof data === "object" && data.error);
}

// 1, 2, 4 then 8 seconds between tries, or what the api asks for, up to 15.
export function retryDelay(attempt, retryAfter) {
  const seconds = Number(retryAfter);
  if (retryAfter != null && retryAfter !== "" && Number.isFinite(seconds) && seconds >= 0) return Math.min(seconds * 1000, 15_000);
  return Math.min(1000 * 2 ** (attempt - 1), 8000);
}

// "waking" while a call is held up by a cold start, "awake" once the api answers, "failed" when a call gives up.
let wakeStatus = "awake";
// Kept on this device too (boot.js reads it), so reloading a page soon after doesn't treat the api as asleep.
const AWAKE_KEY = "cloakroom.awakeAt";
let lastAnswer = Number(globalThis.localStorage?.getItem(AWAKE_KEY)) || 0;
function wakeState(next) {
  if (next === "awake") {
    lastAnswer = clock.now();
    try { globalThis.localStorage?.setItem(AWAKE_KEY, String(lastAnswer)); } catch { /* private mode */ }
  }
  if (next === wakeStatus && next !== "failed") return;
  wakeStatus = next;
  window.dispatchEvent(new CustomEvent("cloakroom:wake", { detail: { state: next } }));
}

// Only a call that's slow while Cloakroom may be asleep shows the waking state. A slow stylist reply mid-session doesn't.
function watchSlowStart() {
  if (clock.now() - lastAnswer < ASLEEP_AFTER_MS) return () => {};
  const t = clock.timer(() => wakeState("waking"), SLOW_START_MS);
  return () => clock.cancel(t);
}

// Screens and their parts often ask for the same read at once. One request goes out and each caller gets its own copy,
// which keeps a page well under the rate limit in front of the site.
const reading = new Map();
export function get(path, options) {
  if (options?.blob) return api("GET", path, undefined, options);
  const key = `${accountFor(path, options?.account ?? account)}|${options?.fresh ? 1 : 0}|${path}`;
  const pending = reading.get(key);
  if (pending) return pending.then((data) => (data == null ? data : structuredClone(data)));
  const request = api("GET", path, undefined, options).finally(() => reading.delete(key));
  reading.set(key, request);
  return request;
}
export const post = (path, body) => api("POST", path, body ?? {});
export const patch = (path, body) => api("PATCH", path, body);
export const del = (path) => api("DELETE", path);
export const upload = (path, form, options) => api("POST", path, undefined, { ...options, form });

// A plain download link can't name the account, so after a switch in another tab it would fetch the other
// person's file. Downloads go through api() instead and are saved from the blob.
export async function download(path) {
  const { blob, filename } = await api("GET", path, undefined, { blob: true });
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = filename ?? "";
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

export function filenameOf(disposition) {
  const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition ?? "");
  return match ? decodeURIComponent(match[1]) : null;
}

export function qs(params) {
  const s = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) if (v !== undefined && v !== null && v !== "") s.set(k, v);
  const out = s.toString();
  return out ? `?${out}` : "";
}

// Media links come back absolute. Keep them relative so they work from any host the app is served on.
export function media(url) {
  if (!url) return null;
  try {
    const u = new URL(url, location.origin);
    return u.pathname + u.search;
  } catch {
    return url;
  }
}
