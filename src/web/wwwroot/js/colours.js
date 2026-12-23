// Colour analysis helpers. Pure functions, so they're tested without a browser.

export function srgbToLab([r, g, b]) {
  const lin = (c) => { c /= 255; return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4; };
  const [R, G, B] = [lin(r), lin(g), lin(b)];
  // D65 white point.
  const x = (R * 0.4124 + G * 0.3576 + B * 0.1805) / 0.95047;
  const y = R * 0.2126 + G * 0.7152 + B * 0.0722;
  const z = (R * 0.0193 + G * 0.1192 + B * 0.9505) / 1.08883;
  const f = (t) => (t > 0.008856 ? Math.cbrt(t) : 7.787 * t + 16 / 116);
  return { L: 116 * f(y) - 16, a: 500 * (f(x) - f(y)), b: 200 * (f(y) - f(z)) };
}

export function average(pixels) {
  const n = pixels.length || 1;
  const sum = pixels.reduce((s, p) => [s[0] + p[0], s[1] + p[1], s[2] + p[2]], [0, 0, 0]);
  return sum.map((v) => Math.round(v / n));
}

const PALETTES = {
  warm: { suits: ["cream", "camel", "olive", "rust", "mustard", "teal", "coral", "chocolate"], avoid: ["icy blue", "fuchsia", "silver grey"] },
  cool: { suits: ["white", "navy", "charcoal", "berry", "emerald", "icy blue", "plum", "burgundy"], avoid: ["orange", "mustard", "camel"] },
  neutral: { suits: ["soft white", "navy", "taupe", "teal", "dusty rose", "jade", "grey", "denim"], avoid: ["neon"] },
};

// Estimate undertone, depth and contrast from a skin sample and an optional hair sample.
// The thresholds are deliberately broad: this is a starting point, not a measurement.
export function analyse(skinRgb, hairRgb) {
  const skin = srgbToLab(skinRgb);
  const warnings = [];
  if (skin.L < 25) warnings.push("The skin sample looks shadowed. Tap a well-lit spot on your cheek.");
  if (skin.L > 92) warnings.push("The skin sample looks overexposed. A photo in softer daylight works better.");
  const chroma = Math.hypot(skin.a, skin.b);
  if (chroma < 6) warnings.push("The sample has very little colour, which usually means mixed or artificial light.");

  const hue = (Math.atan2(skin.b, skin.a) * 180) / Math.PI;
  const undertone = hue >= 58 ? "warm" : hue <= 46 ? "cool" : "neutral";
  const depth = skin.L >= 70 ? "light" : skin.L >= 52 ? "medium" : "deep";
  let contrast = null;
  if (hairRgb) {
    const diff = Math.abs(skin.L - srgbToLab(hairRgb).L);
    contrast = diff >= 40 ? "high" : diff >= 20 ? "medium" : "low";
  }

  const base = PALETTES[undertone];
  const suits = [...base.suits];
  // Deep complexions carry saturated colour well; light ones often look best with softer versions.
  if (depth === "deep") suits.push(undertone === "cool" ? "cobalt" : "emerald");
  if (depth === "light" && undertone !== "cool") suits.push("sage");
  const advice = [];
  if (contrast === "high") advice.push("Strong contrast, like navy with white, echoes your colouring.");
  if (contrast === "low") advice.push("Tonal outfits in close shades suit you more than stark contrasts.");
  if (contrast === "medium") advice.push("Moderate contrast works best, like camel with navy or grey with white.");

  const summary = `${cap(undertone)} undertone, ${depth} depth${contrast ? `, ${contrast} contrast` : ""}.`;
  return { undertone, depth, contrast, hue: Math.round(hue), lightness: Math.round(skin.L), suits, avoid: base.avoid, advice, warnings, summary };
}

const cap = (s) => s.charAt(0).toUpperCase() + s.slice(1);
