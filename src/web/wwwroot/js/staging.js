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

// The 1-based numbers of the garments with too many photos.
export function oversized(rows, max = MAX_VIEWS) {
  return groupRows(rows).flatMap((g, i) => (g.length > max ? [i + 1] : []));
}

export function oversizedMessage(numbers, max = MAX_VIEWS) {
  if (!numbers.length) return null;
  const which = numbers.length === 1 ? `Garment ${numbers[0]} has` : `Garments ${numbers.join(", ")} have`;
  return `${which} more than ${max} photos. Untick "Same garment as the photo above" on some of them to start a new garment.`;
}
