import { get, post, patch, del } from "../api.js";
import { precipText, fahrenheit } from "../weather.js";
import { sharedWithYou } from "./shared.js";
import { placeInput } from "../place-input.js";
import { placeFromCandidate } from "../places.js";
import { LIMITS, checkLength, checkTripDates, checkFields, clearOnInput } from "../validation.js";
import {
  h, clear, frame, act, toast, dialog, confirmAction, select, field, icon, emptyState, shortDate, dateRange, cap, todayIso, SLOT_LABELS, disclosure, lookMockup,
} from "../ui.js";

export const EVERYDAY = ["business meetings", "wedding", "dinners out", "sightseeing", "nights out", "family visit"];
export const SPECIALTY = ["hiking", "running", "gym", "swimming or beach", "skiing", "cycling", "yoga", "tennis", "climbing", "dancing"];
const DRESSY = ["wedding", "business meetings", "dinners out", "nights out"];

export async function render(root, { mode, params: [id], query, ctx, isCurrent }) {
  if (mode === "new") return wizard(root, ctx, query?.get("place") ?? "", isCurrent);
  if (mode === "detail") return detail(root, id, ctx, isCurrent);
  return list(root, ctx);
}

async function list(root, ctx) {
  ctx.title("Trips");
  const [trips, shared] = await Promise.all([get("/api/trips"), get("/api/shared").catch(() => [])]);
  const today = todayIso();
  const upcoming = trips.filter((t) => (t.endDate ?? t.startDate ?? today) >= today);
  const past = trips.filter((t) => !upcoming.includes(t));
  // Dates as the eyebrow, the name, then the places only when the name doesn't already say them.
  const placesBeyond = (t) => {
    const places = (t.destination ?? "").split(/\s*→\s*/).filter(Boolean);
    return places.every((p) => (t.name ?? "").toLowerCase().includes(p.split(",")[0].toLowerCase())) ? null : t.destination;
  };
  const item = (t) => h("li", null, h("a", { href: `#/trips/${t.id}` },
    h("div", null,
      t.startDate ? h("p", { class: "eyebrow" }, dateRange(t.startDate, t.endDate)) : null,
      h("h3", null, t.name),
      placesBeyond(t) ? h("div", { class: "small muted" }, placesBeyond(t)) : null),
    h("div", { class: "small trip-progress" },
      t.total
        ? [h("span", { class: "trip-count", title: `${t.packed} of ${t.total} packed` }, icon("trips"), h("span", { "aria-hidden": "true" }, `${t.packed}/${t.total}`), h("span", { class: "sr" }, `${t.packed} of ${t.total} packed`)),
          h("div", { class: "progress", "aria-hidden": "true" }, h("span", { style: `width:${Math.round((t.packed / t.total) * 100)}%` }))]
        : h("span", { class: "muted" }, "Not planned yet"))));
  clear(root,
    h("div", { class: "page-head" },
      h("div", null, h("h1", null, "Trips")),
      h("div", { class: "row" },
        h("a", { class: "secondary", href: "#/packing-lists" }, "Packing lists"),
        h("a", { class: "primary", href: "#/trips/new" }, "Plan a trip"))),
    sharedWithYou(shared, { type: "trip", title: "Packing lists shared with you" }),
    trips.length ? [
      upcoming.length ? h("section", null, h("h2", { class: "section-title" }, h("span", null, "Coming up")), h("ul", { class: "trip-list" }, upcoming.map(item))) : null,
      past.length ? h("section", { class: "section-break" }, h("h2", { class: "section-title" }, h("span", null, "Past")), h("ul", { class: "trip-list" }, past.map(item))) : null,
    ] : emptyState("No trips yet", "Say where you're going and Cloakroom suggests outfits for each day.", h("a", { class: "primary", href: "#/trips/new" }, "Plan a trip")));
}

const addDays = (iso, n) => {
  const d = new Date(`${iso}T12:00:00`);
  d.setDate(d.getDate() + n);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
};
const totalDays = (stops) => stops.reduce((n, s) => n + (Number(s.days) || 0), 0);

function dressCodes(activities) {
  if (activities.includes("wedding")) return ["black tie", "cocktail", "smart casual", "casual"];
  if (activities.includes("business meetings")) return ["business", "smart casual", "casual"];
  return ["smart casual", "casual", "cocktail"];
}

// What the api gets for a stop: the place, plus its coordinates when it was picked from the list.
const stopPayload = (s) => ({
  place: s.place.trim(), days: s.days, activities: s.activities,
  ...(Number.isFinite(s.latitude) && Number.isFinite(s.longitude) ? { label: s.label, latitude: s.latitude, longitude: s.longitude, timeZone: s.timeZone } : {}),
});

// Rows of place and number of days. The day you arrive counts as a day there.
function stopsEditor(stops, { onChange, withActivities = false } = {}) {
  const box = h("div", { class: "stops" });
  let fields = [];
  // Each place comes from the search list, so its coordinates are saved with it. A place saved before that existed stays as typed.
  const placeAt = (stop, i) => {
    const f = placeInput({
      value: stop.label ?? stop.place,
      picked: Number.isFinite(stop.latitude) && Number.isFinite(stop.longitude)
        ? { name: stop.place, label: stop.label ?? stop.place, latitude: stop.latitude, longitude: stop.longitude, timeZone: stop.timeZone ?? null } : null,
      initial: stop.saved ?? null,
      required: true,
      label: `Place ${i + 1}`,
      placeholder: i === 0 ? "City or place" : "Next place",
      onChange: (c, text) => {
        Object.assign(stop, c ? placeFromCandidate(c) : { place: text, label: null, latitude: null, longitude: null, timeZone: null });
        const row = f.el.closest(".stop-row");
        const name = stop.place.trim() || `place ${i + 1}`;
        row?.querySelector(".stepper")?.setAttribute("aria-label", `Days in ${name}`);
        row?.querySelector("[data-remove]")?.setAttribute("aria-label", `Remove ${name}`);
        onChange?.();
      },
    });
    fields[i] = f;
    return f.el;
  };
  // Shows an error under each place that still needs picking, and focuses the first.
  box.validate = () => {
    const bad = fields.filter((f) => f && !f.validate());
    bad[0]?.input.focus();
    return bad.length === 0;
  };
  // Puts an error from the api under the place it names, or under the first place.
  box.showError = (message) => {
    const named = stops.findIndex((x) => message.includes(`"${x.place.trim()}"`) || (x.label && message.includes(`"${x.label}"`)));
    const f = fields[named >= 0 ? named : 0];
    f?.showError(message);
    f?.input.focus();
  };
  const paint = () => {
    fields = [];
    clear(box,
      h("ol", { class: "stop-list" }, stops.map((stop, i) => h("li", { class: "stop-row" },
        h("span", { class: "stop-number", "aria-hidden": "true" }, String(i + 1)),
        h("div", { class: "field stop-place" }, placeAt(stop, i)),
        h("div", { class: "stepper", role: "group", "aria-label": `Days in ${stop.place || `place ${i + 1}`}` },
          h("button", { type: "button", class: "icon-btn", "aria-label": "One day fewer", disabled: stop.days <= 1, onclick: () => { stop.days = Math.max(1, stop.days - 1); paint(); onChange?.(); } }, "−"),
          h("output", { "aria-live": "polite" }, `${stop.days} ${stop.days === 1 ? "day" : "days"}`),
          h("button", { type: "button", class: "icon-btn", "aria-label": "One more day", disabled: stop.days >= 60, onclick: () => { stop.days = Math.min(60, stop.days + 1); paint(); onChange?.(); } }, "+")),
        stops.length > 1 ? h("button", { type: "button", class: "icon-btn", "data-remove": "", "aria-label": `Remove ${stop.place || `place ${i + 1}`}`,
          onclick: () => { stops.splice(i, 1); paint(); onChange?.(); } }, icon("close")) : h("span"),
        withActivities ? h("label", { class: "field stop-activities" }, h("span", null, "Doing"),
          h("input", { type: "text", value: stop.activities.join(", "), placeholder: "e.g. business meetings, hiking",
            oninput: (e) => { stop.activities = e.target.value.split(",").map((x) => x.trim().toLowerCase()).filter(Boolean); } })) : null))),
      stops.length < 12 ? h("button", { type: "button", class: "secondary small-btn", onclick: () => {
        stops.push({ place: "", days: 2, activities: [] });
        paint();
        fields[stops.length - 1]?.input.focus();
      } }, "Add another place") : null);
  };
  paint();
  return box;
}

function activityChips(stop, redraw) {
  const chip = (a) => h("label", { class: "chip" },
    h("input", { type: "checkbox", checked: stop.activities.includes(a), onchange: (e) => {
      stop.activities = e.target.checked ? [...stop.activities, a] : stop.activities.filter((x) => x !== a);
    } }), h("span", null, cap(a)));
  const custom = h("input", { type: "text", placeholder: "Something else", "aria-label": `Other activity in ${stop.place}`, class: "field-grow",
    onkeydown: (e) => { if (e.key === "Enter") { e.preventDefault(); addCustom(); } } });
  const addCustom = () => {
    const v = custom.value.trim().toLowerCase();
    if (v && !stop.activities.includes(v)) stop.activities.push(v);
    redraw();
  };
  const extra = stop.activities.filter((a) => !EVERYDAY.includes(a) && !SPECIALTY.includes(a));
  return [
    h("div", { class: "chips", role: "group", "aria-label": "Plans" }, [...EVERYDAY, ...extra].map(chip)),
    h("h2", { class: "label-title" }, "Needs specialty clothes"),
    h("div", { class: "chips", role: "group", "aria-label": "Activities that need specialty clothes" }, SPECIALTY.map(chip)),
    h("div", { class: "row" }, custom, h("button", { class: "secondary", type: "button", onclick: addCustom }, "Add")),
  ];
}

function wizard(root, ctx, place = "", isCurrent = () => true) {
  ctx.title("Plan a trip");
  const t = { name: "", startDate: "", stops: [{ place, days: 3, activities: [] }], dressCode: "", walking: "some", luggage: "carry-on", laundry: false, listId: "" };
  // Saved lists are only offered on the review step, so a failed load just leaves the choice out.
  let savedLists = [];
  get("/api/packing-lists").then((lists) => { savedLists = lists; }).catch(() => {});
  const allActivities = () => [...new Set(t.stops.flatMap((s) => s.activities))];
  const days = () => totalDays(t.stops);
  let whereEditor = null;
  const steps = () => [
    { key: "where", q: "Where are you going, and for how long?", body: () => [
      h("p", { class: "muted" }, "Add each place in order. Count the day you arrive as a day there."),
      (whereEditor = stopsEditor(t.stops)),
      field("Trip name", h("input", { type: "text", name: "name", autocomplete: "off", value: t.name, placeholder: "Optional", maxlength: 200, oninput: (e) => { t.name = e.target.value; } })),
    ], valid: () => (whereEditor?.validate() ? true : "Pick each place from the list, or remove the empty one.") },
    { key: "when", q: "What day do you leave?", body: () => {
      const back = h("p", { class: "hint" });
      const paintBack = () => { back.textContent = t.startDate ? `Back on ${shortDate(addDays(t.startDate, days() - 1))}, after ${days()} days.` : ""; };
      paintBack();
      return [
        field("Leaving", h("input", { type: "date", name: "start", value: t.startDate, min: todayIso(), max: `${Number(todayIso().slice(0, 4)) + 3}${todayIso().slice(4)}`, onchange: (e) => { t.startDate = e.target.value; paintBack(); } })),
        back,
        h("p", { class: "hint" }, "More than about two weeks out, Cloakroom uses typical weather until the forecast is available."),
      ];
    }, valid: () => checkTripDates(t.startDate, null, todayIso()) ?? true },
    ...t.stops.map((stop) => ({ key: `what-${t.stops.indexOf(stop)}`, q: `What are you doing in ${stop.place.trim()}?`,
      body: () => activityChips(stop, draw),
      valid: () => (stop.activities.length ? true : "Pick at least one, even if it's sightseeing.") })),
    { key: "dress", q: () => (allActivities().includes("wedding") ? "What's the wedding dress code?" : allActivities().includes("business meetings") ? "How formal are the meetings?" : "How dressed up for evenings?"),
      skip: () => !allActivities().some((a) => DRESSY.includes(a)), body: () => [
        h("div", { class: "options", role: "radiogroup", "aria-label": "Dress code" }, dressCodes(allActivities()).map((d) => h("label", { class: "chip" },
          h("input", { type: "radio", name: "dress", value: d, checked: t.dressCode === d, onchange: () => { t.dressCode = d; } }), h("span", null, cap(d))))),
      ], valid: () => (t.dressCode ? true : "Choose one.") },
    { key: "walk", q: "How much walking?", body: () => [radio("walking", [["a little", "A little"], ["some", "Some"], ["lots", "Lots, all day"]], t)] },
    { key: "bags", q: "What are you packing into?", body: () => [radio("luggage", [["carry-on", "Carry-on only"], ["checked bag", "Checked bag"], ["backpack", "Backpack"]], t)] },
    { key: "laundry", q: "Can you do laundry while you're away?", skip: () => days() < 5, body: () => [
      radio("laundry", [[true, "Yes, so I can rewear"], [false, "No"]], t),
    ] },
    { key: "review", q: "Ready to plan", body: () => [
      h("dl", { class: "facts" },
        t.stops.flatMap((s) => [h("dt", null, s.place), h("dd", null, `${s.days} ${s.days === 1 ? "day" : "days"} · ${s.activities.map(cap).join(", ")}`)]),
        h("dt", null, "When"), h("dd", null, `${shortDate(t.startDate)} – ${shortDate(addDays(t.startDate, days() - 1))}`),
        t.dressCode ? [h("dt", null, "Dress code"), h("dd", null, cap(t.dressCode))] : null,
        h("dt", null, "Walking"), h("dd", null, cap(t.walking)),
        h("dt", null, "Luggage"), h("dd", null, cap(t.luggage)),
        days() >= 5 ? [h("dt", null, "Laundry"), h("dd", null, t.laundry ? "Yes" : "No")] : null),
      savedLists.length ? field("Start from a saved list",
        select("listId", [{ value: "", label: "No saved list" }, ...savedLists.map((l) => ({ value: l.id, label: `${l.name} (${l.items} ${l.items === 1 ? "item" : "items"})` }))], t.listId,
          { onchange: (e) => { t.listId = e.target.value; } }),
        "Its items join the checklist and stay when suggestions are refreshed.") : null,
    ] },
  ];
  let at = 0;
  const visible = () => steps().filter((s) => !s.skip?.());
  const error = h("p", { class: "error-text", role: "alert" });

  const draw = () => {
    const list = visible();
    at = Math.min(at, list.length - 1);
    const step = list[at];
    error.textContent = "";
    clear(root, h("div", { class: "wizard" },
      h("a", { class: "back", href: "#/trips" }, "← Trips"),
      h("div", { class: "steps", "aria-hidden": "true" }, list.map((_, i) => h("span", { class: i <= at ? "done" : null }))),
      h("p", { class: "eyebrow" }, `Step ${at + 1} of ${list.length}`),
      h("h1", { tabindex: "-1" }, typeof step.q === "function" ? step.q() : step.q),
      h("form", { class: "stack-lg wizard-form mt-5", onsubmit: act(async () => {
        const ok = step.valid?.() ?? true;
        if (ok !== true) { error.textContent = ok; return; }
        if (step.key !== "review") { at += 1; draw(); return; }
        // One id per attempt at this exact form, so a retry after a lost response returns the same trip.
        t.requestId ??= crypto.randomUUID();
        let trip;
        try {
          trip = await post("/api/trips", {
            requestId: t.requestId,
            name: t.name.trim() || undefined,
            startDate: t.startDate,
            stops: t.stops.map(stopPayload),
            dressCode: allActivities().some((a) => DRESSY.includes(a)) ? t.dressCode : undefined,
            walking: t.walking, luggage: t.luggage, laundry: days() >= 5 && t.laundry,
          });
        } catch (e) {
          // A place or date the api refused: show it here, so it can be fixed on the step it came from.
          if (e.status === 400) { error.textContent = `${e.message} Go back to change it.`; return; }
          throw e;
        }
        // The trip is saved before suggestions run. If they fail, retry from the trip itself
        // rather than this form, which would create the trip a second time.
        try {
          await post(`/api/trips/${trip.id}/generate`);
        } catch (e) {
          toast(`Your trip is saved, but outfits couldn't be suggested yet. ${e.message || ""} Try Suggest outfits again.`.replace(/\s+/g, " ").trim(), { error: true });
        }
        if (t.listId) {
          try {
            await post(`/api/trips/${trip.id}/packing-lists/${t.listId}`);
          } catch (e) {
            toast(`Your trip is saved, but the saved list wasn't added. ${e.message || ""} Use Add a saved list on the trip.`.replace(/\s+/g, " ").trim(), { error: true });
          }
        }
        if (isCurrent()) ctx.go(`#/trips/${trip.id}`);
      }) },
        h("div", { class: "stack" }, step.body()),
        error,
        h("div", { class: "row" },
          at > 0 ? h("button", { class: "secondary", type: "button", onclick: () => { at -= 1; t.requestId = undefined; draw(); } }, "Back") : null,
          h("button", { class: "primary", type: "submit", "data-next": "" }, step.key === "review" ? "Plan my packing" : "Next")))));
    root.querySelector("h1").focus();
  };
  draw();
}

// Each day's own weather. Days past the forecast range are muted and say they're typical for the time of year.
function dayWeather(d) {
  const temps = d.high != null && d.low != null ? `${fahrenheit(d.high)}° / ${fahrenheit(d.low)}°F` : null;
  const rain = precipText(d.precipChance, d.summary, d.high, d.low);
  const sky = d.isForecast ? (d.summary ?? "").split(",")[0] : null;
  const label = d.label ?? (d.isForecast ? "Forecast" : "Typical for the season");
  return h("p", { class: `small day-weather${d.isForecast ? "" : " muted"}` },
    h("strong", null, label), " · ", [sky, temps, rain].filter(Boolean).join(" · ") || d.summary);
}

function radio(key, options, t) {
  return h("div", { class: "options", role: "radiogroup" }, options.map(([value, label]) => h("label", { class: "chip" },
    h("input", { type: "radio", name: key, checked: t[key] === value, onchange: () => { t[key] = value; } }), h("span", null, label))));
}

async function detail(root, id, ctx, isCurrent = () => true) {
  const wardrobe = await get("/api/garments");
  // Only this first load asks the server to swap typical weather for a forecast that's now available.
  let trip = await get(`/api/trips/${id}?refresh=weather`);

  // Entry changes run one at a time so quick toggles land in order. A failure redraws from the last
  // list the server confirmed, so no checkbox or pin shows a state that wasn't saved.
  let queue = Promise.resolve();
  const update = (e, body) => {
    const run = queue.catch(() => {}).then(async () => {
      try {
        trip = await patch(`/api/trips/${id}/entries/${e.id}`, body);
      } finally {
        if (isCurrent()) draw();
      }
    });
    queue = run;
    return run;
  };

  const more = { open: false };
  // On a phone the two columns stack, so the checklist sat thousands of pixels down. A switch at the top shows one at a time.
  const view = { pane: "plan" };
  const draw = () => {
    ctx.title(trip.name);
    const packable = trip.entries.filter((e) => e.kind !== "outfit");
    const total = packable.length;
    const packed = packable.filter((e) => e.packed).length;
    // One section per day, holding each event's look and any specialty kit that isn't in the wardrobe.
    const days = new Map((trip.days ?? []).map((d) => [d.day, { day: d.day, info: d, events: new Map() }]));
    for (const e of trip.entries.filter((x) => (x.kind === "outfit" || x.kind === "missing") && x.day)) {
      if (!days.has(e.day)) days.set(e.day, { day: e.day, info: trip.days?.find((d) => d.day === e.day), events: new Map() });
      const events = days.get(e.day).events;
      if (!events.has(e.event ?? "")) events.set(e.event ?? "", { event: e.event, pieces: [], missing: [] });
      events.get(e.event ?? "")[e.kind === "missing" ? "missing" : "pieces"].push(e);
    }
    const pieces = packable.filter((e) => e.garmentId);
    const missing = packable.filter((e) => e.kind === "missing");
    const checklist = packable.filter((e) => !e.garmentId && e.kind !== "missing");
    const pinButton = (e) => h("button", { class: "icon-btn", type: "button", "aria-pressed": String(e.pinned), "aria-label": `${e.pinned ? "Unpin" : "Pin"} ${e.label}`,
      title: "Pinned pieces stay when suggestions are refreshed", onclick: act(() => update(e, { pinned: !e.pinned })) }, icon("pin"));
    const removeButton = (e) => h("button", { class: "icon-btn", type: "button", "aria-label": `Remove ${e.label}`,
      onclick: act(async () => { trip = await del(`/api/trips/${id}/entries/${e.id}`); draw(); }) }, icon("close"));

    const planPiece = (e) => h("li", { class: "plan-piece" },
      h("a", { href: `#/wardrobe/${e.garmentId}` }, frame(e.image, e.label)),
      h("span", { class: "piece-name" }, e.label),
      h("span", { class: "small muted" }, slotLabel(e.slot), e.pinned ? " · pinned" : ""),
      e.reason ? h("span", { class: "piece-reason" }, e.reason) : null,
      h("span", { class: "entry-tools" },
        h("button", { class: "icon-btn", type: "button", "aria-label": `Swap ${e.label}`, onclick: act(() => substitute(e)) }, icon("swap")),
        pinButton(e), removeButton(e)));

    const packRow = (e) => h("li", { class: `${e.packed ? "packed" : ""}${e.image ? "" : " no-photo"}` },
      h("input", { type: "checkbox", checked: e.packed, "aria-label": `Packed ${e.label}`, class: "check-lg",
        onchange: async (ev) => {
          try { await update(e, { packed: ev.target.checked }); }
          catch (err) { toast(err.message || "Couldn't save that. Try again.", { error: true }); }
        } }),
      e.image ? h("a", { href: `#/wardrobe/${e.garmentId}` }, frame(e.image, e.label)) : null,
      h("div", null, h("span", { class: "entry-label" }, e.label),
        e.kind === "missing" && e.reason ? h("div", { class: "small muted" }, e.reason) : null,
        e.slot || e.manual ? h("div", { class: "small muted" }, [slotLabel(e.slot) || null, e.manual ? (e.reason?.replace(/\.$/, "") ?? "Added by you") : null].filter(Boolean).join(" · ")) : null),
      h("div", { class: "entry-tools" }, e.garmentId ? pinButton(e) : null, removeButton(e)));

    const label = h("input", { type: "text", maxlength: LIMITS.itemLabel, placeholder: "Toiletries, charger, umbrella…" });
    clearOnInput(label);
    const garment = select("garment", [{ value: "", label: "Not a wardrobe piece" }, ...wardrobe.map((g) => ({ value: g.id, label: g.name || g.category }))], "");
    const day = select("day", [{ value: "", label: "Any day" }, ...Array.from({ length: (trip.nights ?? 0) + 1 }, (_, i) => ({ value: String(i + 1),
      label: trip.days?.[i] ? `Day ${i + 1} · ${trip.days[i].place.split(",")[0]}` : `Day ${i + 1}` }))], "");

    clear(root,
      h("a", { class: "back", href: "#/trips" }, "← Trips"),
      h("div", { class: "page-head" },
        h("div", null,
          h("p", { class: "eyebrow" }, [trip.destination, trip.startDate && `${shortDate(trip.startDate)} – ${shortDate(trip.endDate)}`].filter(Boolean).join(" · ")),
          h("h1", null, trip.name),
          h("p", { class: "lead" }, trip.weatherSummary ?? "")),
        h("div", { class: "stack min-200" },
          h("p", { class: "small" }, total ? `${packed} of ${total} packed` : "Nothing on the list yet"),
          total ? h("div", { class: "progress", role: "progressbar", "aria-valuemin": "0", "aria-valuemax": String(total), "aria-valuenow": String(packed), "aria-label": "Packed" },
            h("span", { style: `width:${Math.round((packed / total) * 100)}%` })) : null)),
      h("div", { class: "row mb-2" },
        h("button", { class: "primary", type: "button", onclick: act(async () => {
          trip = await post(`/api/trips/${id}/generate`);
          draw();
        }) }, total ? "Refresh suggestions" : "Suggest outfits"),
        h("button", { class: "secondary", type: "button", onclick: act(edit) }, "Edit trip"),
        disclosure("trip-more", "More", more, "row",
            h("button", { class: "secondary small-btn", type: "button", onclick: act(addSavedList) }, "Add a saved list"),
            h("button", { class: "secondary small-btn", type: "button", onclick: act(saveAsList) }, "Save as a list"),
            h("button", { class: "secondary small-btn", type: "button", onclick: act(shareTrip) }, "Share list"),
            h("a", { class: "secondary small-btn", href: `#/stylist?message=${encodeURIComponent(`Help me pack for ${trip.name}`)}` }, "Ask the stylist"),
            h("button", { class: "danger small-btn", type: "button", onclick: act(async () => {
              if (!(await confirmAction("Delete this trip?", "The packing list is deleted. Your garments aren't affected."))) return;
              await del(`/api/trips/${id}`);
              if (isCurrent()) ctx.go("#/trips");
            }) }, "Delete trip"))),
      paneSwitch(view, total ? `Pack · ${packed} of ${total}` : "Pack", draw),
      h("div", { class: "trip-columns", "data-pane": view.pane },
        h("section", { id: "trip-plan", "aria-labelledby": "plan-title" },
          h("h2", { id: "plan-title", class: "section-title" }, h("span", null, "Outfits by day")),
          days.size ? [...days.values()].sort((a, b) => a.day - b.day).map((d) => h("section", { class: "day" },
            h("h3", null, `Day ${d.day}`, d.info ? h("span", { class: "day-event" }, ` · ${shortDate(d.info.date)} · ${d.info.place.split(",")[0]}`) : null),
            d.info ? dayWeather(d.info) : null,
            d.events.size ? null : h("p", { class: "small muted" }, "No outfits planned for this day yet."),
            [...d.events.values()].map((ev) => h("div", { class: "day-plan" },
              ev.event ? h("h4", null, ev.event) : null,
              ev.pieces.length ? h("div", { class: "day-look" },
                lookMockup(ev.pieces.map((e) => ({ garmentId: e.garmentId, name: e.label })), { cls: "day-mockup" }),
                h("ul", { class: "plan-look" }, ev.pieces.map(planPiece))) : null,
              ev.missing.length ? h("p", { class: "status-text warn" }, `Not in your wardrobe yet: ${ev.missing.map((m) => m.label.toLowerCase()).join(", ")}.`) : null))))
            : h("p", { class: "muted" }, "No outfits yet. Choose Suggest outfits to plan each day.")),
        h("section", { id: "trip-pack", "aria-labelledby": "pack-title" },
          h("h2", { id: "pack-title", class: "section-title" }, h("span", null, "Pack")),
          packJumps([[pieces, "pack-clothes", "Clothes"], [missing, "pack-missing", "To buy or borrow"], [checklist, "pack-checklist", "Checklist"]]),
          pieces.length ? h("section", { class: "day", id: "pack-clothes" }, h("h3", null, "Clothes"), h("ul", { class: "entries" }, pieces.map(packRow))) : null,
          missing.length ? h("section", { class: "day", id: "pack-missing" }, h("h3", null, "To buy or borrow"),
            h("p", { class: "small muted" }, "Already own one? ",
              h("a", { href: "#/wardrobe?add=1" }, "Add it"), " and refresh suggestions."),
            h("ul", { class: "entries" }, missing.map(packRow))) : null,
          checklist.length ? h("section", { class: "day", id: "pack-checklist" }, h("h3", null, "Checklist"), h("ul", { class: "entries" }, checklist.map(packRow))) : null)),
      h("section", { class: `panel section-break trip-add${view.pane === "plan" ? " for-pack" : ""}` },
        h("h2", null, "Add to the list"),
        h("form", { class: "stack", onsubmit: act(async () => {
          if (!checkFields([[label, !label.value.trim() && !garment.value ? "Type an item or choose a garment." : null]])) return;
          trip = await post(`/api/trips/${id}/entries`, { label: label.value.trim() || undefined, garmentId: garment.value || undefined, day: day.value ? Number(day.value) : undefined });
          draw();
        }) },
          h("div", { class: "form-grid" }, field("Item", label), field("Or a wardrobe piece", garment), field("For", day)),
          h("div", null, h("button", { class: "secondary", type: "submit" }, "Add")))));
  };

  const substitute = async (e) => {
    const current = wardrobe.find((g) => g.id === e.garmentId);
    const options = wardrobe.filter((g) => g.id !== e.garmentId && (!current || g.slot === current.slot));
    if (!options.length) { toast("Nothing else in that category to swap in.", { error: true }); return; }
    let picked = null;
    await dialog({
      title: `Instead of ${e.label}`,
      wide: true,
      body: [h("div", { class: "grid tight" }, options.map((g) => h("button", { class: "pick", type: "button",
        onclick: (ev) => { picked = g.id; ev.currentTarget.closest("dialog").close(); } },
        frame(g.thumbnail ?? g.image, g.name), h("span", null, g.name || g.category))))],
      actions: [{ label: "Cancel", value: null }],
    });
    if (!picked) return;
    trip = await patch(`/api/trips/${id}/entries/${e.id}`, { substituteGarmentId: picked });
    draw();
  };

  const edit = async () => {
    const stops = (trip.stops ?? []).map((x) => ({ place: x.place, days: x.days, activities: [...(x.activities ?? [])],
      label: x.label ?? null, latitude: x.latitude ?? null, longitude: x.longitude ?? null, timeZone: x.timeZone ?? null,
      // A place saved without a lookup stays valid as typed until it's changed.
      saved: x.latitude == null ? x.place : null }));
    const editor = stopsEditor(stops, { withActivities: true });
    const nameI = h("input", { type: "text", value: trip.name, maxlength: LIMITS.tripName, autocomplete: "off" });
    const startI = h("input", { type: "date", value: trip.startDate ?? "" });
    const dress = select("dressCode", ["", "casual", "smart casual", "business", "cocktail", "black tie"], trip.dressCode ?? "");
    const walkS = select("walking", [{ value: "a little", label: "A little" }, { value: "some", label: "Some" }, { value: "lots", label: "Lots" }], trip.walking ?? "some");
    const bagS = select("luggage", [{ value: "carry-on", label: "Carry-on" }, { value: "checked bag", label: "Checked bag" }, { value: "backpack", label: "Backpack" }], trip.luggage ?? "carry-on");
    const laundryC = h("input", { type: "checkbox", checked: !!trip.laundry });
    clearOnInput(nameI, startI);
    let saved = null;
    let conflict = null;
    let saving = false;
    const ok = await dialog({
      title: "Edit trip",
      wide: true,
      body: [
        h("h3", { class: "label-title" }, "Places, days and plans"),
        editor,
        h("div", { class: "form-grid mt-4" },
          field("Name", nameI), field("Leaving", startI), field("Dress code", dress), field("Walking", walkS), field("Luggage", bagS),
          h("label", { class: "check wide" }, laundryC, h("span", null, "Laundry available")))],
      actions: [{ label: "Cancel", value: false }, { label: "Save", primary: true, value: true,
        // Saves from inside the dialog, so a place or date the api refuses is shown beside it with the edits kept.
        validate: async () => {
          const placesOk = editor.validate();
          const fieldsOk = checkFields([[startI, startI.value ? checkTripDates(startI.value, null, todayIso()) : null], [nameI, checkLength(nameI.value, LIMITS.tripName, "the trip name")]]);
          if (!placesOk || !fieldsOk || saving) return false;
          saving = true;
          try {
            saved = await patch(`/api/trips/${id}`, {
              name: nameI.value, startDate: startI.value || undefined,
              stops: stops.map(stopPayload),
              dressCode: dress.value, walking: walkS.value, luggage: bagS.value,
              laundry: laundryC.checked, expectedVersion: trip.version,
            });
            return true;
          } catch (e) {
            if (e.status === 409) { conflict = e; return true; }
            if (e.status === 400 && /place|find/i.test(e.message)) editor.showError(e.message);
            else if (e.status === 400 && /date/i.test(e.message)) checkFields([[startI, e.message]]);
            else toast(e.message || "Couldn't save that. Try again.", { error: true });
            return false;
          } finally {
            saving = false;
          }
        } }],
    });
    if (conflict) { toast(conflict.message, { error: true }); trip = await get(`/api/trips/${id}`); draw(); return; }
    if (!ok || !saved) return;
    trip = saved;
    draw();
    if (await confirmAction("Refresh suggestions?", "Outfits and weather update for the new details. Pinned pieces, your additions and packed items stay.", "Refresh", false)) {
      trip = await post(`/api/trips/${id}/generate`);
      draw();
    }
  };

  const addSavedList = async () => {
    const lists = await get("/api/packing-lists");
    if (!lists.length) {
      toast("You don't have any saved lists yet. Save this trip's list, or make one under Packing lists.", { error: true });
      return;
    }
    const which = select("listId", lists.map((l) => ({ value: l.id, label: `${l.name} (${l.items} ${l.items === 1 ? "item" : "items"})` })), lists[0].id);
    const listId = await dialog({ title: "Add a saved list",
      body: [h("p", { class: "muted" }, "Its items join the checklist and stay when suggestions are refreshed."), field("List", which)],
      actions: [{ label: "Cancel", value: null }, { label: "Add", primary: true, value: () => which.value }] });
    if (!listId) return;
    const result = await post(`/api/trips/${id}/packing-lists/${listId}`);
    trip = result.trip;
    const notes = [
      result.added ? `Added ${result.added} ${result.added === 1 ? "item" : "items"}.` : "Everything on that list is already here.",
      result.skipped ? `Left out ${result.skipped} for activities this trip doesn't have.` : "",
    ];
    toast(notes.filter(Boolean).join(" "));
    draw();
  };

  const saveAsList = async () => {
    const name = h("input", { type: "text", maxlength: "100", value: trip.name, required: true, autocomplete: "off" });
    const value = await dialog({ title: "Save as a list",
      body: [h("p", { class: "muted" }, "Saves the clothes and checklist for future trips. Things to buy aren't included."), field("Name", name)],
      actions: [{ label: "Cancel", value: null }, { label: "Save", primary: true, value: () => name.value.trim(),
        validate: () => checkFields([[name, name.value.trim() ? null : "Give the list a name."]]) }] });
    if (!value) return;
    const list = await post(`/api/trips/${id}/save-as-list`, { name: value });
    if (await confirmAction(`Saved ${list.name}`, `It has ${list.items.length} ${list.items.length === 1 ? "item" : "items"}.`, "Open the list", false)) {
      ctx.go(`#/packing-lists/${list.id}`);
    }
  };

  const shareTrip = async () => {
    const people = await get("/api/household");
    if (!people.length) { toast("Nobody else has joined Cloakroom yet.", { error: true }); return; }
    const who = select("email", people.map((p) => ({ value: p.email, label: p.label ?? p.displayName })), people[0].email);
    const email = await dialog({ title: "Share this packing list", body: [h("p", { class: "muted" }, "They see this list only. Stop sharing any time in Settings."), field("Share with", who)],
      actions: [{ label: "Cancel", value: null }, { label: "Share", primary: true, value: () => who.value }] });
    if (!email) return;
    await post("/api/shares", { type: "trip", resourceId: id, email });
    toast("Shared.");
  };

  draw();
}

// Entries mark a blazer as "jacket" so it isn't labeled like the coat over it.
const slotLabel = (slot) => (slot === "jacket" ? "Jacket" : SLOT_LABELS[slot] ?? "");

// The "Outfits by day" and "Pack" switch. It only shows on narrow screens; wider ones keep both columns side by side.
function paneSwitch(view, packLabel, draw) {
  const tab = (pane, label) => h("button", { type: "button", class: "trip-pane-tab", "aria-pressed": String(view.pane === pane),
    "aria-controls": `trip-${pane}`, onclick: () => {
      if (view.pane === pane) return;
      view.pane = pane;
      draw();
      // The switch sticks under the header, so after a long scroll the new column starts from its top.
      const columns = document.querySelector(".trip-columns");
      if (columns && columns.getBoundingClientRect().top < 120) columns.scrollIntoView({ block: "start" });
    } }, label);
  return h("div", { class: "trip-panes", role: "group", "aria-label": "Show" }, tab("plan", "Outfits by day"), tab("pack", packLabel));
}

// Quick jumps between the parts of a long packing list. Only worth showing when there's more than one part.
function packJumps(parts) {
  const present = parts.filter(([items]) => items.length);
  if (present.length < 2) return null;
  return h("nav", { class: "pack-jumps small", "aria-label": "Parts of the list" }, present.map(([items, id, label]) => h("button", { type: "button", class: "quiet small-btn",
    onclick: () => document.getElementById(id)?.scrollIntoView({ behavior: "smooth", block: "start" }) }, `${label} (${items.length})`)));
}
