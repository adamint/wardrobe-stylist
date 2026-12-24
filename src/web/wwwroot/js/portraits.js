// Portrait views, in the order they're shown. The api stores the same names (src/shared/Portraits.cs).
export const PORTRAIT_VIEWS = [["front", "Front"], ["three-quarter", "45°"], ["side", "Side"], ["back", "Back"], ["face", "Face close-up"]];
export const FULL_LENGTH = ["front", "three-quarter", "side", "back"];
// A try-on is drawn fresh, so it can be seen from any of these, whether or not there's a photo from that angle.
export const TRY_ON_ANGLES = [["front", "Front"], ["three-quarter", "45°"], ["side", "Side"], ["back", "Back"], ["walking", "Walking"]];

export const viewLabel = (view) => (PORTRAIT_VIEWS.find(([v]) => v === view) ?? TRY_ON_ANGLES.find(([v]) => v === view) ?? PORTRAIT_VIEWS[0])[1];

// A first guess at what a new photo shows, from its file name, else its shape: a near-square crop is usually a face
// close-up and a tall one a full-length photo. The person can always change it.
export function guessView(name = "", width = 0, height = 0) {
  const words = new Set(name.toLowerCase().replace(/\.[a-z0-9]+$/, "").split(/[^a-z0-9]+/));
  const has = (...w) => w.some((x) => words.has(x));
  if (has("face", "head", "headshot", "closeup", "close", "selfie")) return "face";
  if (has("45", "45deg", "three", "quarter", "threequarter", "angle", "angled")) return "three-quarter";
  if (has("side", "profile", "left", "right")) return "side";
  if (has("back", "rear", "behind")) return "back";
  if (has("front")) return "front";
  if (width > 0 && height > 0 && height / width < 1.15) return "face";
  return "front";
}

const rank = (view) => { const i = PORTRAIT_VIEWS.findIndex(([v]) => v === view); return i < 0 ? 0 : i; };

// Front, 45°, side, back, face; newest first within a view.
export const sortPortraits = (list) => [...list].sort((a, b) => rank(a.view) - rank(b.view) || String(b.createdAt).localeCompare(String(a.createdAt)));

// The angle a preview starts on: front if there's a front photo, else 45°, else any full-length one.
export function defaultAngle(portraits) {
  const have = new Set(portraits.map((p) => p.view));
  return FULL_LENGTH.find((v) => have.has(v)) ?? "front";
}

// A look board shows a real photo, so it only offers the full-length views there are photos for.
export const boardAngles = (portraits) => FULL_LENGTH.filter((v) => portraits.some((p) => p.view === v));

// Color advice reads the face close-up when there is one (daylight skin, hair and eyes), else the front view.
export const colorOrder = (portraits) => sortPortraits(portraits).sort((a, b) => (b.view === "face") - (a.view === "face"));
