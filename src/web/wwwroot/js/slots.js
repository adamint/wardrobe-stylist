// Mirrors Slots in src/shared/Model.cs. Keep the two in step.
export const SLOTS = ["outerwear", "top", "layer", "dress", "suit", "bottom", "shoes", "accessory", "bag", "swim"];
export const SLOT_LABELS = {
  top: "Top", layer: "Layer", bottom: "Bottoms", dress: "Dress", suit: "Suit", outerwear: "Outerwear",
  shoes: "Shoes", accessory: "Accessory", bag: "Bag", swim: "Swimwear",
};
// The categories people pick from, in American English.
export const CATEGORIES = {
  top: ["shirt", "long sleeve shirt", "t-shirt", "polo", "blouse", "top", "jersey", "bike jersey", "running shirt", "athletic top"],
  layer: ["sweater", "knitwear", "fleece", "hoodie", "sweatshirt", "cardigan"],
  bottom: ["pants", "chinos", "jeans", "shorts", "skirt", "sweatpants", "joggers", "leggings", "tights",
    "athletic shorts", "running shorts", "running tights", "bike shorts", "suit pants"],
  dress: ["dress", "jumpsuit"],
  suit: ["suit"],
  swim: ["swimwear", "swimsuit"],
  outerwear: ["jacket", "coat", "blazer", "vest", "parka", "rain jacket", "running jacket", "suit jacket"],
  shoes: ["shoes", "sneakers", "boots", "loafers", "heels", "sandals", "running shoes", "hiking boots"],
  bag: ["bag"],
  // "accessory" stays selectable so older pieces saved with it keep their category.
  accessory: ["belt", "tie", "bow tie", "pocket square", "scarf", "hat", "cap", "beanie", "gloves", "watch", "watch band", "sunglasses", "glasses",
    "necklace", "bracelet", "earrings", "ring", "cufflinks", "jewelry", "socks", "accessory"],
};
export const ALL_CATEGORIES = Object.values(CATEGORIES).flat();

const exact = new Map(Object.entries(CATEGORIES).flatMap(([slot, names]) => names.map((n) => [n, slot])));
exact.set("tee", "top").set("sneaker", "shoes");
const known = [...exact.keys()].filter((c) => c !== "accessory");
exact.set("shoe", "shoes").set("bottom", "bottom").set("outerwear", "outerwear");

const escape = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
// Longer names first so "running shoes" wins over "shoes".
const knownWord = new RegExp(
  `\\b(?:${[...known].sort((a, b) => b.length - a.length).map(escape).join("|")})s?\\b`, "g");

// Free text like "hiking pants" or "shirt dress" takes the slot of its last known garment word.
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
  ["sunglasses", "eyewear", 1, "pair of sunglasses"], ["glasses", "glasses", 1, "pair of glasses"],
  ["eyeglasses", "glasses", 1, "pair of glasses"], ["tie", "neckwear", 1, "tie"],
  ["belt", "belt", 1, "belt"], ["watch", "watch", 1, "watch"],
  // A spare band goes on the watch: it never counts as a second watch.
  ...["watch band", "watchband", "watch strap", "watch bracelet", "nato strap", "sport band", "sport loop", "solo loop", "milanese loop"]
    .map((word) => [word, "watch band", 1, "watch band"]),
  ["hat", "hat", 1, "hat"], ["cap", "hat", 1, "hat"], ["beanie", "hat", 1, "hat"],
  ["gloves", "gloves", 1, "pair of gloves"], ["glove", "gloves", 1, "pair of gloves"], ["mittens", "gloves", 1, "pair of gloves"],
  ["scarf", "scarf", 1, "scarf"], ["scarves", "scarf", 1, "scarf"], ["socks", "socks", 1, "pair of socks"],
  ["cufflinks", "cufflinks", 1, "pair of cufflinks"], ["earrings", "earrings", 1, "pair of earrings"],
  ["necklace", "necklace", 3, "necklace"], ["bracelet", "bracelet", 3, "bracelet"], ["ring", "ring", 3, "ring"],
  ["jewelry", "jewelry", 3, "piece of jewelry"],
].map(([word, kind, limit, label]) => ({ word, kind, limit, label }));
const accessoryWord = new RegExp(
  `\\b(?:${ACCESSORY_WORDS.map((w) => escape(w.word)).sort((a, b) => b.length - a.length).join("|")})s?\\b`, "g");
const OTHER = { kind: "other", limit: MAX_ACCESSORIES, label: "accessory" };
// "Leather band for Apple Watch" ends on "watch" but is a band.
const bandForWatch = /\b(?:band|strap|loop|bracelet)s?\b.*\bfor\b.*\bwatch/i;

// The category decides; the name only helps when the category is the generic "accessory".
export function accessoryKind(category, name) {
  for (const text of [category, name]) {
    if (bandForWatch.test(String(text ?? ""))) return { kind: "watch band", limit: 1, label: "watch band" };
    const last = [...String(text ?? "").trim().toLowerCase().matchAll(accessoryWord)].at(-1)?.[0];
    if (!last) continue;
    const hit = ACCESSORY_WORDS.find((w) => w.word === last) ?? ACCESSORY_WORDS.find((w) => w.word === last.replace(/s+$/, ""));
    if (hit) return { kind: hit.kind, limit: hit.limit, label: hit.label };
  }
  return OTHER;
}

// Wardrobe sections for accessories, so ties, belts and sunglasses each get their own heading instead of one pile.
const ACCESSORY_GROUPS = [
  ["Ties", ["tie", "bow tie", "pocket square"]], ["Belts", ["belt"]], ["Glasses", ["glasses"]], ["Sunglasses", ["sunglasses"]],
  ["Hats", ["hat", "cap", "beanie"]], ["Scarves", ["scarf"]], ["Gloves", ["gloves"]], ["Watches", ["watch", "watch band"]],
  ["Jewelry", ["necklace", "bracelet", "earrings", "ring", "cufflinks", "jewelry"]], ["Socks", ["socks"]],
];
const accessoryGroupOf = new Map(ACCESSORY_GROUPS.flatMap(([label, names]) => names.map((n) => [n, label])));

export function accessoryGroup(category, name) {
  const c = String(category ?? "").trim().toLowerCase();
  if (accessoryGroupOf.has(c)) return accessoryGroupOf.get(c);
  const kind = accessoryKind(category, name).kind;
  const byKind = { neckwear: "Ties", "pocket square": "Ties", eyewear: "Sunglasses", glasses: "Glasses", belt: "Belts",
    watch: "Watches", "watch band": "Watches", hat: "Hats", gloves: "Gloves", scarf: "Scarves", socks: "Socks" };
  return byKind[kind] ?? (["necklace", "bracelet", "earrings", "ring", "cufflinks", "jewelry"].includes(kind) ? "Jewelry" : "Other accessories");
}
