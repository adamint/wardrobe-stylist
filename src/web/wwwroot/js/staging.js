// How a batch of staged photos maps onto garments. The api takes at most MAX_VIEWS photos of one garment.
export const MAX_VIEWS = 6;

// Each photo starts a new garment unless it's marked as the same garment as the photo above.
export function groupRows(rows) {
  const groups = [];
  for (const r of rows) {
    if (!r.same || !groups.length) groups.push([]);
    groups.at(-1).push(r);
  }
  return groups;
}

// The views a staged photo can be marked as, in the order the chips show them.
export const VIEW_CHOICES = [["front", "Front"], ["back", "Back"], ["label", "Tag or label"], ["detail", "Detail"]];

// The api builds the catalog photo from the first photo of a garment, so a front view goes first when there is one.
export function uploadOrder(photos) {
  const front = photos.findIndex((p) => (p.view ?? "front") === "front");
  return front > 0 ? [photos[front], ...photos.slice(0, front), ...photos.slice(front + 1)] : [...photos];
}

// The 1-based numbers of the garments with too many photos.
export function oversized(rows, max = MAX_VIEWS) {
  return groupRows(rows).flatMap((g, i) => (g.length > max ? [i + 1] : []));
}

export function oversizedMessage(numbers, max = MAX_VIEWS) {
  if (!numbers.length) return null;
  const which = numbers.length === 1 ? `Garment ${numbers[0]} has` : `Garments ${numbers.join(", ")} have`;
  return `${which} more than ${max} photos. Untick "Same garment as the photo above" on some of them to start a new garment.`;
}

// What the person says about a garment when adding it. The api reads a size and a product link out of the text too.
export const MAX_DETAILS = 1000;
export const MAX_SIZE = 40;

export const isWebLink = (value) => {
  try { return /^https?:$/.test(new URL(value).protocol); } catch { return false; }
};

// People paste "rei.com/product/…" as often as the full address, so a bare domain gets https:// in front.
export function asWebLink(value) {
  const v = (value ?? "").trim();
  if (!v || /^[a-z][a-z\d+.-]*:\/\//i.test(v)) return v;
  return /^[a-z\d-]+(\.[a-z\d-]+)*\.[a-z]{2,}([/?#]|$)/i.test(v) ? `https://${v}` : v;
}

// The fields sent with a garment's upload, leaving out anything blank.
export function intakeFields(details = {}) {
  const out = {};
  const text = (details.text ?? "").trim();
  const link = asWebLink(details.link);
  const size = (details.size ?? "").trim();
  if (text) out.details = text.slice(0, MAX_DETAILS);
  if (link) out.link = link;
  if (size) out.size = size.slice(0, MAX_SIZE);
  return out;
}

// The first garment whose product link isn't a web link, as a message, or null.
export function detailsProblem(rows) {
  const groups = groupRows(rows);
  const n = groups.findIndex((g) => { const link = asWebLink(g[0].details?.link); return link && !isWebLink(link); });
  if (n < 0) return null;
  return `${groups.length > 1 ? `Garment ${n + 1}: the` : "The"} product link should be a full link starting with https://.`;
}
