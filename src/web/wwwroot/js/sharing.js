// Plain helpers for sharing lists. No DOM, so tests/web can load them in Node.

const time = (v) => Date.parse(v ?? "") || 0;
const newest = (key) => (a, b) => time(b[key]) - time(a[key]);

export const shareKind = (type) => (type === "trip" ? "packing list" : "outfit");

// The page a share opens: your own item when you're sharing it, the view-only copy when it's shared with you.
export const shareHref = (s, mine = false) => mine
  ? `#/${s.resourceType === "trip" ? "trips" : "outfits"}/${s.resourceId}`
  : `#/shared/${s.resourceType === "trip" ? "trips" : "outfits"}/${s.resourceId}`;

export function shareCaption(s, mine = false) {
  const kind = shareKind(s.resourceType);
  const label = kind.charAt(0).toUpperCase() + kind.slice(1);
  return mine ? `${label} · shared with ${s.grantee ?? "someone"}` : `${label} from ${s.from ?? "someone"}`;
}

// The most recent shares, optionally of one type.
export function recentShares(list, { type, limit = 3 } = {}) {
  return (list ?? []).filter((s) => !type || s.resourceType === type).sort(newest("createdAt")).slice(0, limit);
}

// The newest few of a long list, and how many more there are behind "Show all".
export function newestFirst(list, limit = 5, key = "createdAt") {
  const sorted = [...(list ?? [])].sort(newest(key));
  return { shown: sorted.slice(0, limit), hidden: Math.max(0, sorted.length - limit) };
}
