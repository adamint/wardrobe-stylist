// Pure helpers for the garment page, kept apart from the DOM so they can be tested.

const LISTING_JOBS = new Set(["listing", "listing-web"]);
const LIVE = new Set(["queued", "running"]);

export const hostOf = (url) => { try { return new URL(url).hostname.replace(/^www\./, ""); } catch { return null; } };

// Options are "value|label". A size chip saves straight away; "tag" opens the photo picker and "unsure" stops the question.
export function sizeChoice(option) {
  const bar = option.indexOf("|");
  const value = bar < 0 ? option : option.slice(0, bar);
  const label = bar < 0 ? option : option.slice(bar + 1);
  const kind = value === "tag" ? "tag" : value === "unsure" ? "unsure" : "size";
  return { kind, value, label };
}

// What to send to the size endpoint for a choice, or null when the choice isn't an answer.
export function sizeAnswer(choice, fit) {
  if (choice.kind === "unsure") return { unsure: true };
  if (choice.kind !== "size") return null;
  const size = choice.value.trim();
  if (!size) return null;
  return fit ? { size, fit } : { size };
}

// One line about where the piece is from, drawn from both the shop listing search and the purchase match, so the
// page never says a search ran in one place and that none has run in another.
export function sourceStatus(g) {
  const id = g.identification ?? {};
  const status = g.listingStatus ?? "none";
  // Jobs come newest first.
  const jobs = (g.jobs ?? []).filter((j) => LISTING_JOBS.has(j.kind));
  const searching = status === "searching" || jobs.some((j) => LIVE.has(j.status));
  const searched = jobs.length > 0 || (id.checkedSources?.length ?? 0) > 0 || status !== "none";
  const images = g.listingImages ?? [];
  const host = hostOf((images.find((i) => i.chosen) ?? images[0])?.sourceUrl ?? id.retailerUrl);
  const matched = id.matchStatus === "confirmed";

  if (searching) return { searching: true, searched, text: "Looking for the shop's listing…" };
  const failed = jobs[0]?.status === "failed" ? jobs[0] : null;
  if (failed) {
    const what = failed.kind === "listing-web" ? "The web search" : "The search";
    return { searched, failed: true, text: [`${what} didn't finish.`, failed.error].filter(Boolean).join(" ") };
  }
  const listing = status === "found" ? g.listingNote || (host ? `Found on ${host}.` : "Found the shop's listing.")
    : status === "not-found" ? g.listingNote || "Couldn't find it online."
    : status === "question" ? g.listingNote
    : images.length ? g.listingNote
    : null;
  if (matched) return { searched, text: ["Matched to your purchase.", status === "found" ? listing : null].filter(Boolean).join(" ") };
  if (listing) return { searched, text: listing };
  if (id.matchStatus === "skipped") return { searched, text: "Not looked up." };
  if (status === "question" || id.question) return { searched, text: "Cloakroom has a question." };
  if (searched) return { searched, text: "No match yet." };
  return { searched, text: "Not looked up yet." };
}

// The progress bar for a photo job: the worker's stage and percent, or a sensible start while it waits in the queue.
export function catalogProgress(job) {
  if (!job) return null;
  const percent = Math.max(2, Math.min(99, Math.round(job.progress ?? (job.status === "running" ? 4 : 2))));
  const text = job.stage ? `${job.stage}…` : job.status === "queued" ? "Waiting to start…" : job.kind === "revise" ? "Making your revision…" : "Preparing the catalog photo and labels…";
  return { percent, text };
}

// Poll every 4 s while the page is in view. While it's hidden, back off to 15 s, 30 s, then once a minute.
export function pollDelay(hiddenPolls, base = 4000) {
  if (!hiddenPolls) return base;
  return Math.min(60_000, 15_000 * 2 ** Math.max(0, hiddenPolls - 1));
}

// "brand, color" for the fields filled in automatically, in a stable order, or null when nothing was.
export function autoFillNote(filled, labels = {}) {
  const fields = [...new Set((filled ?? []).map((a) => a.field))];
  if (!fields.length) return null;
  return fields.map((f) => (labels[f] ?? f).toLowerCase()).join(", ");
}

// The bulk redo bar: "12 of 40 done, 2 didn't work". Failed pieces count as finished.
export function batchSummary(status) {
  if (!status) return null;
  const finished = status.done + status.failed;
  const percent = status.total ? Math.round((finished / status.total) * 100) : 100;
  const text = `${status.done} of ${status.total} done` + (status.failed ? `, ${status.failed} didn't work` : "");
  return { finished: finished >= status.total, percent, text };
}
