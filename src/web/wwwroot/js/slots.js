// Mirrors Slots in src/shared/Model.cs. Keep the two in step.
export const SLOTS = ["outerwear", "top", "layer", "dress", "suit", "bottom", "shoes", "accessory", "bag", "swim"];
export const SLOT_LABELS = {
  top: "Top", layer: "Layer", bottom: "Bottoms", dress: "Dress", suit: "Suit", outerwear: "Outerwear",
  shoes: "Shoes", accessory: "Accessory", bag: "Bag", swim: "Swimwear",
};
// The categories people pick from, in British English. US words people or older pieces use are in CATEGORY_ALIASES.
export const CATEGORIES = {
  top: ["shirt", "long sleeve shirt", "t-shirt", "polo", "blouse", "top", "jersey", "bike jersey", "running shirt", "athletic top"],
  layer: ["jumper", "knitwear", "fleece", "hoodie", "sweatshirt", "cardigan"],
  bottom: ["trousers", "chinos", "jeans", "shorts", "skirt", "joggers", "leggings", "tights",
    "athletic shorts", "running shorts", "running tights", "bike shorts", "suit trousers"],
  dress: ["dress", "jumpsuit"],
  suit: ["suit"],
  swim: ["swimwear", "swimsuit"],
  outerwear: ["jacket", "coat", "blazer", "gilet", "waistcoat", "parka", "rain jacket", "running jacket", "suit jacket"],
  shoes: ["shoes", "trainers", "boots", "loafers", "heels", "sandals", "running shoes", "hiking boots"],
  bag: ["bag"],
  // "accessory" stays selectable so older pieces saved with it keep their category.
  accessory: ["belt", "tie", "bow tie", "pocket square", "scarf", "hat", "cap", "beanie", "gloves", "watch", "sunglasses",
    "necklace", "bracelet", "earrings", "ring", "cufflinks", "jewellery", "socks", "accessory"],
};
export const ALL_CATEGORIES = Object.values(CATEGORIES).flat();

// Mirrors Categories in src/shared/Model.cs. Whole categories first, then words that change wherever they appear.
const CATEGORY_EXACT = { vest: "gilet", tee: "t-shirt", sneaker: "trainers" };
const CATEGORY_WORDS = { pants: "trousers", sneakers: "trainers", sweatpants: "joggers", sweater: "jumper", jewelry: "jewellery" };
export const CATEGORY_ALIASES = { ...CATEGORY_WORDS, ...CATEGORY_EXACT };
const categoryWord = new RegExp(`\\b(?:${Object.keys(CATEGORY_WORDS).sort((a, b) => b.length - a.length).join("|")})\\b`, "g");

// The British name for a category, so a piece saved as "pants" shows and edits as "trousers".
export function britishCategory(category) {
  const c = String(category ?? "").trim().toLowerCase();
  return CATEGORY_EXACT[c] ?? c.replace(categoryWord, (w) => CATEGORY_WORDS[w]);
}

const exact = new Map(Object.entries(CATEGORIES).flatMap(([slot, names]) => names.map((n) => [n, slot])));
for (const [us, uk] of Object.entries(CATEGORY_ALIASES)) exact.set(us, exact.get(uk));
const known = [...exact.keys()].filter((c) => c !== "accessory");
exact.set("shoe", "shoes").set("bottom", "bottom").set("outerwear", "outerwear");

const escape = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
// Longer names first so "running shoes" wins over "shoes".
const knownWord = new RegExp(
  `\\b(?:${[...known].sort((a, b) => b.length - a.length).map(escape).join("|")})s?\\b`, "g");

// Free text like "hiking trousers" or "shirt dress" takes the slot of its last known garment word.
export function slotFor(category) {
  const c = String(category ?? "").trim().toLowerCase();
  if (exact.has(c)) return exact.get(c);
  const last = [...c.matchAll(knownWord)].at(-1)?.[0];
  if (!last) return "accessory";
  return exact.get(last) ?? exact.get(last.replace(/s+$/, "")) ?? "accessory";
}

// Mirrors Accessories in src/api/features/Styling.cs. One look holds one watch, belt, tie, hat or pair of
// sunglasses, up to three necklaces, bracelets or rings, and six accessories in all.
export const MAX_ACCESSORIES = 6;
const ACCESSORY_WORDS = [
  ["bow tie", "neckwear", 1, "tie"], ["pocket square", "pocket square", 1, "pocket square"],
  ["sunglasses", "eyewear", 1, "pair of sunglasses"], ["tie", "neckwear", 1, "tie"],
  ["belt", "belt", 1, "belt"], ["watch", "watch", 1, "watch"],
  ["hat", "hat", 1, "hat"], ["cap", "hat", 1, "hat"], ["beanie", "hat", 1, "hat"],
  ["gloves", "gloves", 1, "pair of gloves"], ["glove", "gloves", 1, "pair of gloves"], ["mittens", "gloves", 1, "pair of gloves"],
  ["scarf", "scarf", 1, "scarf"], ["scarves", "scarf", 1, "scarf"], ["socks", "socks", 1, "pair of socks"],
  ["cufflinks", "cufflinks", 1, "pair of cufflinks"], ["earrings", "earrings", 1, "pair of earrings"],
  ["necklace", "necklace", 3, "necklace"], ["bracelet", "bracelet", 3, "bracelet"], ["ring", "ring", 3, "ring"],
  ["jewelry", "jewellery", 3, "piece of jewellery"], ["jewellery", "jewellery", 3, "piece of jewellery"],
].map(([word, kind, limit, label]) => ({ word, kind, limit, label }));
const accessoryWord = new RegExp(
  `\\b(?:${ACCESSORY_WORDS.map((w) => escape(w.word)).sort((a, b) => b.length - a.length).join("|")})s?\\b`, "g");
const OTHER = { kind: "other", limit: MAX_ACCESSORIES, label: "accessory" };

// The category decides; the name only helps when the category is the generic "accessory".
export function accessoryKind(category, name) {
  for (const text of [category, name]) {
    const last = [...String(text ?? "").trim().toLowerCase().matchAll(accessoryWord)].at(-1)?.[0];
    if (!last) continue;
    const hit = ACCESSORY_WORDS.find((w) => w.word === last) ?? ACCESSORY_WORDS.find((w) => w.word === last.replace(/s+$/, ""));
    if (hit) return { kind: hit.kind, limit: hit.limit, label: hit.label };
  }
  return OTHER;
}
