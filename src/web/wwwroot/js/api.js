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
};

// The account this tab is signed in as. Every request names it, reads included, so the api refuses them if
// another tab has since signed in as someone else: otherwise this tab could show or change the other wardrobe.
let account = null;
export function setAccount(id) {
  account = id ?? null;
}

// Only requests that come before a session skip it. Sign-out and sign-out-everywhere act on the current
// session, so a stale tab mustn't be able to end someone else's.
const BEFORE_SESSION = new Set(["/api/auth/signin", "/api/auth/signup"]);
export function accountFor(path, as = account) {
  return BEFORE_SESSION.has(path.split("?")[0]) ? null : as ?? null;
}

export async function api(method, path, body, { form, account: as } = {}) {
  // The api rejects cookie-authenticated writes without this header, which blocks cross-site form posts.
  const headers = { "X-Cloakroom": "1", Accept: "application/json" };
  const sentAccount = accountFor(path, as ?? account);
  if (sentAccount) headers["X-Cloakroom-Account"] = sentAccount;
  let payload;
  if (form) payload = form;
  else if (body !== undefined) {
    headers["Content-Type"] = "application/json";
    payload = JSON.stringify(body);
  }

  let res;
  try {
    res = await fetch(path, { method, headers, body: payload, credentials: "same-origin" });
  } catch {
    throw new ApiError(0, "Can't reach Cloakroom. Check your connection and try again.");
  }
  if (res.status === 204) return null;
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = text; }
  if (!res.ok) {
    if (res.status === 401 && !path.startsWith("/api/auth/")) window.dispatchEvent(new CustomEvent("cloakroom:signedout"));
    // Cloakroom's own errors carry { error }; framework rejections (bad form data, say) are problem details.
    const message = (data && typeof data === "object" && (data.error || data.detail)) || fallback[res.status] || "Something went wrong. Try again.";
    const err = new ApiError(res.status, message, data);
    err.accountMismatch = res.status === 409 && !!sentAccount && data?.code === "account-mismatch";
    if (err.accountMismatch) window.dispatchEvent(new CustomEvent("cloakroom:accountchanged", { detail: { message } }));
    throw err;
  }
  return data;
}

export const get = (path) => api("GET", path);
export const post = (path, body) => api("POST", path, body ?? {});
export const patch = (path, body) => api("PATCH", path, body);
export const del = (path) => api("DELETE", path);
export const upload = (path, form, options) => api("POST", path, undefined, { ...options, form });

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
