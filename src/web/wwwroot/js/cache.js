// The last answers to the main screens' reads, kept on this device for one account at a time. After Cloakroom has
// scaled to zero, the app shows these straight away, marked as updating, while the api starts.
// Only the account that saved them can read them back: switching account or signing out wipes the lot.

const DB_NAME = "cloakroom-cache";
const STORE = "responses";
const OWNER_KEY = "cloakroom:cache-owner";
// Sign-in cookies last 60 days from the last visit, so anything older belongs to a session that's gone.
const MAX_AGE_MS = 60 * 24 * 60 * 60_000;
const MAX_ENTRIES = 300;

// Reads behind the main screens. Shares stay out: a revoked share must disappear at once.
const PREFIXES = ["/api/me", "/api/occasions", "/api/today", "/api/garments", "/api/outfits", "/api/trips", "/api/packing-lists",
  "/api/profile", "/api/sizes", "/api/wear", "/api/reminders", "/api/palette", "/api/gaps", "/api/discover"];

export function cacheable(path) {
  const route = path.split("?")[0];
  return PREFIXES.some((p) => route === p || route.startsWith(`${p}/`));
}

const clock = { now: () => Date.now() };
export function setCacheClock(now) {
  clock.now = now;
}

// localStorage can be missing or throw (private modes, tests), so the owner falls back to memory.
let memoryOwner = null;
function readOwner() {
  try { return globalThis.localStorage?.getItem(OWNER_KEY) ?? memoryOwner; } catch { return memoryOwner; }
}
function writeOwner(id) {
  memoryOwner = id;
  try {
    if (id) globalThis.localStorage?.setItem(OWNER_KEY, id);
    else globalThis.localStorage?.removeItem(OWNER_KEY);
  } catch { /* memory only */ }
}

// IndexedDB when the browser has it, a Map otherwise.
let backend = null;
function store() {
  backend ??= globalThis.indexedDB ? indexedDbStore() : memoryStore();
  return backend;
}
export function useMemoryStore() {
  backend = memoryStore();
  memoryOwner = null;
}

function memoryStore() {
  const rows = new Map();
  return {
    get: async (key) => rows.get(key),
    put: async (row) => { rows.set(row.key, row); },
    all: async () => [...rows.values()],
    remove: async (keys) => { for (const k of keys) rows.delete(k); },
    clear: async () => rows.clear(),
  };
}

function indexedDbStore() {
  let opening = null;
  const open = () => opening ??= new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, 1);
    req.onupgradeneeded = () => req.result.createObjectStore(STORE, { keyPath: "key" });
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
  const run = async (mode, fn) => {
    const db = await open();
    return new Promise((resolve, reject) => {
      const tx = db.transaction(STORE, mode);
      const result = fn(tx.objectStore(STORE));
      tx.oncomplete = () => resolve(result?.result);
      tx.onerror = () => reject(tx.error);
      tx.onabort = () => reject(tx.error);
    });
  };
  return {
    get: (key) => run("readonly", (s) => s.get(key)),
    put: (row) => run("readwrite", (s) => { s.put(row); }),
    all: () => run("readonly", (s) => s.getAll()),
    remove: (keys) => run("readwrite", (s) => { for (const k of keys) s.delete(k); }),
    clear: () => run("readwrite", (s) => { s.clear(); }),
  };
}

const keyFor = (owner, path) => `${owner}|${path}`;

// The account whose saved answers this device holds, if they're still recent enough to belong to a live session.
export function savedOwner() {
  return readOwner();
}

// Called whenever the tab learns who's signed in. Someone else, or nobody, wipes what was saved.
export async function claim(id) {
  const owner = readOwner();
  if (id && id === owner) return;
  writeOwner(id ?? null);
  if (owner || !id) await safely(() => store().clear());
}

export async function forget() {
  writeOwner(null);
  await safely(() => store().clear());
}

export async function remember(owner, path, data) {
  if (!owner || owner !== readOwner() || !cacheable(path)) return;
  await safely(async () => {
    await store().put({ key: keyFor(owner, path), owner, path, data, at: clock.now() });
    await prune();
  });
}

let writes = 0;
async function prune() {
  if (++writes % 25) return;
  const rows = await store().all();
  if (rows.length <= MAX_ENTRIES) return;
  rows.sort((a, b) => b.at - a.at);
  await store().remove(rows.slice(MAX_ENTRIES).map((r) => r.key));
}

// The saved answer for this account and path, or undefined.
export async function recall(owner, path) {
  if (!owner || owner !== readOwner()) return undefined;
  const row = await safely(() => store().get(keyFor(owner, path)));
  if (!row || row.owner !== owner || clock.now() - row.at > MAX_AGE_MS) return undefined;
  return row.data;
}

async function safely(fn) {
  try {
    return await fn();
  } catch {
    return undefined;
  }
}
