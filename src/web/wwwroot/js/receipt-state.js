// Pure helpers for receipts added to a garment, kept apart from the DOM so they can be tested.

const SOURCE = { file: "Receipt file", text: "Pasted receipt" };

// One line per receipt: what it was, whether it was read, and what it found.
export function receiptLine(r) {
  const what = SOURCE[r.source] ?? "Receipt";
  const name = r.fileName ? ` (${r.fileName})` : "";
  if (r.status === "queued" || r.status === "running") return { text: `${what}${name}: reading now…`, live: true };
  if (r.status === "failed") return { text: `${what}${name}: couldn't be read. ${r.summary ?? ""}`.trim(), live: false, failed: true };
  return { text: `${what}${name}: ${r.summary ?? "Read."}`, live: false };
}

export const isLive = (status) => !!status?.reading || (status?.receipts ?? []).some((r) => r.status === "queued" || r.status === "running");

// A single product link goes through the link flow; anything else is read as receipt text.
export const isLink = (text) => /^https?:\/\/\S+$/i.test(String(text ?? "").trim());

export const RECEIPT_ACCEPT = ".eml,message/rfc822,.pdf,application/pdf,.txt,text/plain,image/jpeg,image/png,image/webp,image/gif";
