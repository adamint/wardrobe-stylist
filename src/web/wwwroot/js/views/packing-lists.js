import { get, post, patch, del } from "../api.js";
import { h, clear, act, toast, confirmAction, field, emptyState, cap, plural, saveLatest, serialized, icon } from "../ui.js";
import { EVERYDAY, SPECIALTY } from "./trips.js";
import { LIMITS, checkLength, checkWholeNumber, checkFields, showFieldError } from "../validation.js";

export async function render(root, { mode, params: [id], ctx, isCurrent, setLeaveGuard }) {
  if (mode === "detail") return detail(root, id, ctx, isCurrent, setLeaveGuard);
  return list(root, ctx);
}

async function list(root, ctx) {
  ctx.title("Packing lists");
  const lists = await get("/api/packing-lists");
  const name = h("input", { type: "text", maxlength: "100", required: true, autocomplete: "off", placeholder: "e.g. Beach weekend", "aria-label": "New list name", oninput: () => showFieldError(name, null) });
  const create = async () => {
    const value = name.value.trim();
    if (!checkFields([[name, value ? null : "Give the list a name."]])) return;
    const created = await post("/api/packing-lists", { name: value, items: [] });
    ctx.go(`#/packing-lists/${created.id}`);
  };
  clear(root,
    h("a", { class: "back", href: "#/trips" }, "← Trips"),
    h("div", { class: "page-head" },
      h("div", null, h("h1", null, "Packing lists"),
        h("p", { class: "lead" }, "Start a trip from a list, or add one to a trip you've planned."))),
    h("form", { class: "row", novalidate: true, onsubmit: act(create) }, h("div", { class: "field field-grow" }, name), h("button", { class: "primary", type: "submit" }, "New list")),
    lists.length
      ? h("ul", { class: "trip-list mt-5" }, lists.map((l) => h("li", null, h("a", { href: `#/packing-lists/${l.id}` },
        h("div", null, h("h3", null, l.name)),
        h("div", { class: "small muted" }, plural(l.items, "item"))))))
      : emptyState("No saved lists yet", "Make one here, or open a trip and choose Save as a list."));
}

const ACTIVITIES = [...EVERYDAY, ...SPECIALTY];

async function detail(root, id, ctx, isCurrent, setLeaveGuard) {
  let saved = await get(`/api/packing-lists/${id}`);
  if (!isCurrent()) return;
  let state = copy(saved);
  const dirty = () => JSON.stringify(state) !== JSON.stringify(copy(saved));
  setLeaveGuard?.(dirty);

  function copy(l) {
    return { name: l.name, items: l.items.map((i) => ({ id: i.id, label: i.label, quantity: i.quantity ?? "", activity: i.activity ?? "", garmentId: i.garmentId ?? null })) };
  }

  // Adding an item redraws the page, Save button included, so saves queue one behind another rather than racing
  // with the same version.
  const queue = serialized();
  const save = () => queue(saveNow);

  const saveNow = async () => {
    // Problems show beside the field rather than failing the save.
    const nameError = state.name.trim() ? checkLength(state.name, LIMITS.listName, "the name") : "Give the list a name.";
    const pairs = [[root.querySelector("[data-field='list-name']"), nameError]];
    root.querySelectorAll("[data-field='quantity']").forEach((input, i) => {
      const item = state.items[i];
      pairs.push([input, item?.label.trim() && String(item.quantity).trim() !== "" ? checkWholeNumber(item.quantity, 1, LIMITS.maxQuantity, "how many") : null]);
    });
    if (!checkFields(pairs)) return;
    const items = () => state.items.filter((i) => i.label.trim()).map((i) => ({
      id: i.id, label: i.label.trim(), quantity: i.quantity === "" ? null : Number(i.quantity), activity: i.activity || null, garmentId: i.garmentId,
    }));
    let latest;
    try {
      // Edits made during the save stay on screen and go in a second round. The list is replaced wholesale on the
      // server, so resending rows without ids doesn't duplicate them.
      latest = await saveLatest({
        snapshot: () => JSON.stringify(state),
        send: () => patch(`/api/packing-lists/${id}`, { name: state.name.trim(), items: items(), expectedVersion: saved.version }),
        apply: (res) => { saved = res; state = copy(saved); },
        adopt: (res) => { saved = res; },
      });
    } catch (e) {
      if (e.status !== 409) throw e;
      // Keep what's on screen. Taking the newer version number means the next Save replaces the other device's copy.
      saved = await get(`/api/packing-lists/${id}`);
      if (!isCurrent()) return;
      draw();
      toast("This list changed on another device. Save again to keep your edits.", { error: true });
      return;
    }
    if (!isCurrent()) return;
    if (latest) {
      toast("List saved.");
      draw();
    } else {
      toast("Some of your latest changes aren't saved yet. Save again.", { error: true });
    }
  };

  const remove = async () => {
    if (!(await confirmAction(`Delete ${saved.name}?`, "Trips you've already planned keep their items. This can't be undone."))) return;
    await del(`/api/packing-lists/${id}?confirm=true`);
    setLeaveGuard?.(null);
    toast("List deleted.");
    ctx.go("#/packing-lists");
  };

  function itemRow(item) {
    const remove = () => {
      state.items = state.items.filter((x) => x !== item);
      draw();
    };
    const activities = ACTIVITIES.includes(item.activity) || !item.activity ? ACTIVITIES : [item.activity, ...ACTIVITIES];
    return h("li", null,
      field("Item", h("input", { type: "text", maxlength: "200", value: item.label, class: "min-200",
        oninput: (e) => { item.label = e.target.value; } })),
      field("How many", h("input", { type: "number", min: "1", max: "99", step: "1", inputmode: "numeric", value: item.quantity, class: "input-narrow", "data-field": "quantity",
        oninput: (e) => { item.quantity = e.target.value; showFieldError(e.target, null); } })),
      field("Only for", h("select", { onchange: (e) => { item.activity = e.target.value; } },
        h("option", { value: "", selected: !item.activity }, "Any trip"),
        activities.map((a) => h("option", { value: a, selected: item.activity === a }, cap(a))))),
      h("button", { class: "icon-btn", type: "button", onclick: remove, "aria-label": `Remove ${item.label || "item"}`, title: "Remove" }, icon("close")));
  }

  function draw() {
    ctx.title(saved.name);
    const newItem = h("input", { type: "text", maxlength: "200", placeholder: "e.g. Phone charger", "aria-label": "New item" });
    const add = () => {
      const label = newItem.value.trim();
      if (!label) return;
      state.items.push({ id: null, label, quantity: "", activity: "", garmentId: null });
      draw();
      root.querySelector("input[aria-label='New item']")?.focus();
    };
    clear(root,
      h("a", { class: "back", href: "#/packing-lists" }, "← Packing lists"),
      h("div", { class: "page-head" },
        h("div", null, h("h1", null, saved.name)),
        h("div", { class: "row tile-actions" },
          h("button", { class: "primary", type: "button", onclick: act(save) }, "Save"),
          h("button", { class: "icon-btn danger-icon", type: "button", onclick: act(remove), "aria-label": "Delete list", title: "Delete list" }, icon("trash")))),
      field("Name", h("input", { type: "text", maxlength: "100", autocomplete: "off", value: state.name, "data-field": "list-name", oninput: (e) => { state.name = e.target.value; showFieldError(e.target, null); } })),
      h("p", { class: "small muted pack-hint" }, "Items marked for an activity are only added to trips that include it."),
      state.items.length
        ? h("ul", { class: "plain-list pack-items" }, state.items.map(itemRow))
        : h("p", { class: "muted" }, "Nothing on this list yet."),
      h("form", { class: "row", onsubmit: (e) => { e.preventDefault(); add(); } },
        newItem, h("button", { class: "secondary", type: "submit" }, "Add item")));
  }

  draw();
}
