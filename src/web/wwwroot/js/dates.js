// Dates read the same on every device, whatever language the browser is set to.
const LOCALE = "en-GB";

// A plain yyyy-mm-dd is a calendar day, so it's read at midday to stay on that day in any time zone.
export const asDate = (v) => (typeof v === "string" && /^\d{4}-\d{2}-\d{2}$/.test(v) ? new Date(`${v}T12:00:00`) : new Date(v));

const format = (v, options) => asDate(v).toLocaleDateString(LOCALE, options);

// "Wednesday 23 December"
export const longDate = (v) => format(v, { weekday: "long", day: "numeric", month: "long" }).replace(",", "");

// "23 Dec", or "23 Dec 2025" outside this year.
export const shortDate = (v, now = new Date()) =>
  format(v, { day: "numeric", month: "short", year: asDate(v).getFullYear() === now.getFullYear() ? undefined : "numeric" });

// "23 December 2026"
export const fullDate = (v) => format(v, { day: "numeric", month: "long", year: "numeric" });

// "December 2026"
export const monthYear = (v) => format(v, { month: "long", year: "numeric" });

// "Wed"
export const shortWeekday = (v) => format(v, { weekday: "short" });
