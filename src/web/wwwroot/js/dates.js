// Dates read the same on every device, whatever language the browser is set to.
const LOCALE = "en-US";

// A plain yyyy-mm-dd is a calendar day, so it's read at midday to stay on that day in any time zone.
export const asDate = (v) => (typeof v === "string" && /^\d{4}-\d{2}-\d{2}$/.test(v) ? new Date(`${v}T12:00:00`) : new Date(v));

const format = (v, options) => asDate(v).toLocaleDateString(LOCALE, options);

// "Wednesday, December 23"
export const longDate = (v) => format(v, { weekday: "long", day: "numeric", month: "long" });

// "Dec 23", or "Dec 23, 2025" outside this year.
export const shortDate = (v, now = new Date()) =>
  format(v, { day: "numeric", month: "short", year: asDate(v).getFullYear() === now.getFullYear() ? undefined : "numeric" });

// "Dec 25 – 30", "Dec 28 – Jan 2, 2027": a span of days that says the month and year once when it can.
export const dateRange = (from, to, now = new Date()) => {
  if (!to || to === from) return shortDate(from, now);
  const a = asDate(from);
  const b = asDate(to);
  const year = a.getFullYear() === now.getFullYear() && b.getFullYear() === now.getFullYear() ? "" : `, ${b.getFullYear()}`;
  if (a.getFullYear() !== b.getFullYear()) return `${shortDate(from, now)} – ${shortDate(to, new Date(0))}`;
  const end = a.getMonth() === b.getMonth() ? b.getDate() : format(to, { day: "numeric", month: "short" });
  return `${format(from, { day: "numeric", month: "short" })} – ${end}${year}`;
};

// "December 23, 2026"
export const fullDate = (v) => format(v, { day: "numeric", month: "long", year: "numeric" });

// "December 2026"
export const monthYear = (v) => format(v, { month: "long", year: "numeric" });

// "Wed"
export const shortWeekday = (v) => format(v, { weekday: "short" });
