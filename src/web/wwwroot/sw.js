// Keeps Cloakroom's own files (the page, scripts, styles, fonts and icons) on this device, so a visit after the
// server has scaled to zero opens straight away. Account data never goes through here: the api, sign-in and
// ChatGPT routes always go to the network, and the app keeps its own per-account copy (see js/cache.js).
//
// The files are served from this device and checked in the background. When any of them has changed, every kept
// file is fetched again, so the next visit runs one release rather than a mix. While developing on localhost the
// network comes first, so edits show up on reload.

const SHELL = "cloakroom-shell-v1";
const CORE = ["/", "/app.css", "/css/listings.css", "/js/app.js", "/js/boot.js", "/manifest.webmanifest", "/favicon.svg"];
const NETWORK_ONLY = ["/api/", "/media/", "/mcp", "/oauth", "/.well-known/", "/health", "/alive", "/sw.js"];
const local = ["localhost", "127.0.0.1", "[::1]"].includes(self.location.hostname);

self.addEventListener("install", (event) => {
  event.waitUntil(caches.open(SHELL).then((cache) => cache.addAll(CORE)).then(() => self.skipWaiting()));
});

self.addEventListener("activate", (event) => {
  event.waitUntil(caches.keys()
    .then((keys) => Promise.all(keys.filter((k) => k.startsWith("cloakroom-shell-") && k !== SHELL).map((k) => caches.delete(k))))
    .then(() => self.clients.claim()));
});

function keepable(url) {
  if (url.origin !== self.location.origin) return false;
  return !NETWORK_ONLY.some((p) => url.pathname === p.replace(/\/$/, "") || url.pathname.startsWith(p));
}

// The page lists the files it loaded, including ones fetched before this worker was in charge.
self.addEventListener("message", (event) => {
  if (event.data?.type !== "keep" || !Array.isArray(event.data.urls)) return;
  const urls = [...new Set(event.data.urls)].map((u) => new URL(u, self.location.origin)).filter(keepable);
  event.waitUntil(caches.open(SHELL).then(async (cache) => {
    for (const url of urls) {
      const key = url.pathname;
      if (!(await cache.match(key))) await store(cache, key).catch(() => {});
    }
  }));
});

self.addEventListener("fetch", (event) => {
  const { request } = event;
  if (request.method !== "GET") return;
  const url = new URL(request.url);
  if (!keepable(url)) return;
  // Everything else is a single-page app under "/", so only the home page is kept as a page.
  if (request.mode === "navigate" && url.pathname !== "/" && url.pathname !== "/index.html") return;
  const key = request.mode === "navigate" ? "/" : url.pathname;
  event.respondWith(local ? networkFirst(key, request) : savedFirst(key, event));
});

async function networkFirst(key, request) {
  const cache = await caches.open(SHELL);
  try {
    const res = await fetch(request);
    if (res.ok && res.type === "basic") await cache.put(key, res.clone());
    return res;
  } catch (e) {
    const saved = await cache.match(key);
    if (saved) return saved;
    throw e;
  }
}

async function savedFirst(key, event) {
  const cache = await caches.open(SHELL);
  const saved = await cache.match(key);
  const checking = check(cache, key, saved);
  if (saved) {
    event.waitUntil(checking.catch(() => {}));
    return saved;
  }
  return checking;
}

// Fetches the file again. If it differs from the kept one, the release has changed, so every file is replaced.
async function check(cache, key, saved) {
  const res = await fetch(key, { cache: "no-cache" });
  if (!res.ok || res.type !== "basic") return res;
  if (saved && changed(saved, res)) await refreshAll(cache, key, res.clone());
  else await cache.put(key, res.clone());
  return res;
}

function changed(a, b) {
  const tag = (r) => r.headers.get("ETag") || r.headers.get("Last-Modified");
  return !!tag(a) && !!tag(b) && tag(a) !== tag(b);
}

let refreshing = null;
function refreshAll(cache, key, res) {
  refreshing ??= (async () => {
    const keys = (await cache.keys()).map((r) => new URL(r.url).pathname).filter((k) => k !== key);
    // Fetch everything first, then swap, so a failure partway keeps the old release whole.
    const fresh = await Promise.all(keys.map(async (k) => [k, await fetch(k, { cache: "no-cache" })]));
    if (fresh.some(([, r]) => !r.ok)) return;
    await Promise.all([...fresh, [key, res]].map(([k, r]) => cache.put(k, r)));
  })().finally(() => { refreshing = null; });
  return refreshing;
}

async function store(cache, key) {
  const res = await fetch(key, { cache: "no-cache" });
  if (res.ok && res.type === "basic") await cache.put(key, res);
}
