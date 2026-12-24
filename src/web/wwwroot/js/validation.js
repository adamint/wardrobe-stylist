// Form checks shared by the views, matching what the api enforces, so a bad value is caught beside its field before
// it's sent. The pure checks return a message or null; `showFieldError` puts one under its control.

export const LIMITS = {
  displayName: 100,
  email: 256,
  passwordMin: 10,
  garmentName: 200,
  outfitName: 200,
  tripName: 200,
  listName: 100,
  itemLabel: 200,
  link: 2000,
  size: 40,
  maxQuantity: 99,
  daysPerPlace: 60,
};

const EMAIL = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;

export function checkEmail(value, { required = true } = {}) {
  const v = (value ?? "").trim();
  if (!v) return required ? "Enter your email address." : null;
  if (v.length > LIMITS.email) return `Use an email address of ${LIMITS.email} characters or fewer.`;
  return EMAIL.test(v) ? null : "Enter an email address like name@example.com.";
}

export function checkPassword(value) {
  return (value ?? "").length < LIMITS.passwordMin ? `Use a password with at least ${LIMITS.passwordMin} characters.` : null;
}

export function checkLength(value, max, what, { required = false } = {}) {
  const v = (value ?? "").trim();
  if (!v) return required ? `Enter ${what}.` : null;
  return v.length > max ? `Keep ${what} under ${max} characters.` : null;
}

// Product and listing links must be web addresses, so a pasted note or a javascript: link is refused.
export function isHttpUrl(value) {
  try {
    const u = new URL(String(value ?? "").trim());
    return (u.protocol === "http:" || u.protocol === "https:") && !!u.hostname && u.hostname.includes(".");
  } catch {
    return false;
  }
}

export function checkLink(value, { required = false } = {}) {
  const v = (value ?? "").trim();
  if (!v) return required ? "Paste a link to the product page." : null;
  if (v.length > LIMITS.link) return "That link is too long.";
  return isHttpUrl(v) ? null : "Use a full link starting with https://.";
}

export function checkWholeNumber(value, min, max, what) {
  const text = String(value ?? "").trim();
  if (!/^\d+$/.test(text)) return `Enter ${what} as a whole number.`;
  const n = Number(text);
  return n < min || n > max ? `Enter ${what} from ${min} to ${max}.` : null;
}

// Trips start within a sensible window and never end before they begin.
export function checkTripDates(start, end, today) {
  if (!start) return "Choose the day you leave.";
  const year = (iso, n) => `${Number(iso.slice(0, 4)) + n}${iso.slice(4)}`;
  if (start < year(today, -5) || start > year(today, 3)) return "Pick a start date between five years ago and three years from now.";
  if (end && end < start) return "The end date can't be before the start date.";
  return null;
}

// Shows `message` under `control` (or clears it). The message is linked to the control for screen readers.
export function showFieldError(control, message) {
  if (!control) return;
  const host = control.closest(".field, .combo") ?? control.parentElement;
  let note = host?.querySelector(":scope > .field-error[data-for]");
  if (!note && message) {
    note = document.createElement("p");
    note.className = "field-error";
    note.dataset.for = "";
    note.id = `err-${Math.random().toString(36).slice(2, 9)}`;
    host.append(note);
  }
  if (note) {
    note.hidden = !message;
    note.textContent = message ?? "";
    const ids = (control.getAttribute("aria-describedby") ?? "").split(" ").filter((x) => x && x !== note.id);
    if (message) ids.push(note.id);
    if (ids.length) control.setAttribute("aria-describedby", ids.join(" "));
    else control.removeAttribute("aria-describedby");
  }
  if (message) control.setAttribute("aria-invalid", "true");
  else control.removeAttribute("aria-invalid");
}

// Checks each [control, message] pair, shows every error and focuses the first. True when all pass.
export function checkFields(pairs) {
  let first = null;
  for (const [control, message] of pairs) {
    showFieldError(control, message);
    if (message && !first) first = control;
  }
  first?.focus();
  return !first;
}

// Clears a field's error as soon as it's edited.
export function clearOnInput(...controls) {
  for (const c of controls) c?.addEventListener("input", () => showFieldError(c, null));
}
