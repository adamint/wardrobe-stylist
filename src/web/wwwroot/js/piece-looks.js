// Pure helpers for "Ways to wear it" on the garment page, kept apart from the DOM so they can be tested.

// Opens the designer with exactly this look, the styled piece pinned.
export function designerHref(look, pinId, occasion) {
  const items = look.pieces.map((p) => p.garmentId).filter((id) => id !== pinId);
  const params = new URLSearchParams({ items: items.join(","), pin: pinId });
  if (occasion) params.set("occasion", occasion);
  return `#/designer?${params}`;
}

// Companions already shown, so "More ideas" asks for different ones. Once a set brings nothing new, the
// wardrobe has run out and the count starts again from that set. Capped so the URL stays short.
export function shownCompanions(previous, looks, pinId, max = 60) {
  const fresh = looks.flatMap((l) => l.look.pieces.map((p) => p.garmentId)).filter((id) => id !== pinId);
  const seen = new Set(previous);
  const ids = fresh.length && fresh.every((id) => seen.has(id)) ? new Set() : seen;
  for (const id of fresh) ids.add(id);
  return [...ids].slice(-max);
}
