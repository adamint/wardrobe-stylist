import { slotFor } from "./slots.js";

// MOCKUP_MAX mirrors MockupService.MaxPieces in src/api/features/Mockups.cs.
export const MOCKUP_MAX = 10;
// TRY_ON_MAX mirrors TryOnLimits.MaxPieces in src/shared/Portraits.cs: the image service takes 16 images, 4 of them portraits.
export const TRY_ON_MAX = 12;

const idOf = (p) => (typeof p === "string" ? p : p?.garmentId ?? p?.id);

// The address of a look's mockup. It's the same for the same pieces in any order, so the browser reuses one copy
// across Today, the stylist and saved outfits.
export function mockupUrl(pieces) {
  const ids = [...new Set((pieces ?? []).map(idOf).filter(Boolean).map((id) => String(id).replace(/-/g, "").toLowerCase()))]
    .slice(0, MOCKUP_MAX)
    .sort();
  return ids.length ? `/media/mockup?items=${ids.join(",")}` : null;
}

// A try-on holds TRY_ON_MAX pieces. Clothes and shoes come first, then outerwear, then bags and accessories, in the
// look's own order within each. Mirrors the cap on the See it on me page.
const PRIORITY = ["top", "dress", "suit", "bottom", "shoes", "outerwear", "layer", "swim", "bag", "accessory"];
export function tryOnPieces(pieces) {
  const rank = (p) => {
    const i = PRIORITY.indexOf(p.slot ?? slotFor(p.category));
    return i < 0 ? PRIORITY.length : i;
  };
  const seen = new Set();
  const unique = (pieces ?? []).filter((p) => idOf(p) && !seen.has(idOf(p)) && seen.add(idOf(p)));
  const kept = unique.map((p, n) => [p, n]).sort((a, b) => rank(a[0]) - rank(b[0]) || a[1] - b[1]).slice(0, TRY_ON_MAX).map(([p]) => p);
  return { kept, left: unique.filter((p) => !kept.includes(p)) };
}

// Splits piece reasons into those worth saying once for the whole look ("Warm for a 42° high.", given for several
// pieces) and those that belong to one piece. Shared reasons keep their first-seen order.
export function splitReasons(pieces) {
  const counts = new Map();
  for (const p of pieces ?? []) if (p?.reason) counts.set(p.reason, (counts.get(p.reason) ?? 0) + 1);
  const shared = [...counts].filter(([, n]) => n > 1).map(([r]) => r);
  const own = (p) => (p?.reason && counts.get(p.reason) === 1 ? p.reason : null);
  return { shared, own };
}
