import { get, post, del, upload, qs } from "../api.js";
import { h, clear, act, toast, dialog, confirmAction, icon, lookCard, garmentTile, shortDate } from "../ui.js";
import { addGarments, pickFiles, isImage } from "../upload.js";
import { colorSwatch } from "./settings.js";
import { adviceView } from "./sizes.js";

const PROMPTS = [
  "What should I wear today?",
  "Dress me for a dinner party",
  "Rate this outfit",
  "What's missing from my wardrobe?",
  "What are my colors?",
];

export async function render(root, { params: [id], query, ctx, isCurrent }) {
  ctx.title("Stylist");
  const [threads, wardrobe] = await Promise.all([get("/api/stylist"), get("/api/garments")]);
  let conversation = id ? await get(`/api/stylist/${id}`) : null;
  // Preference cards are stored as asked; the profile says whether the note was saved since.
  const savedNotes = new Set(conversation ? (await get("/api/profile")).notes ?? [] : []);
  const byId = new Map(wardrobe.map((g) => [g.id, g]));
  let context = (conversation?.context ?? (query.get("context") ?? "").split(",")).filter((x) => byId.has(x));

  // On a phone the list and the chat take turns. A new conversation, or one opened with pieces or a message, shows the chat.
  const composing = !id && (query.has("new") || context.length > 0 || !!query.get("message"));
  const layout = h("div", { class: `stylist${id || composing ? " in-thread" : ""}` });
  const messages = h("div", { class: "messages", "aria-live": "polite" });
  const chips = h("div", { class: "context-chips", "aria-label": "Pieces in this conversation" });
  const input = h("textarea", { name: "message", rows: 3, placeholder: "Ask about an outfit, a piece, a trip or your colors", "aria-label": "Message the stylist" });
  if (query.get("message")) input.value = query.get("message");

  const drawChips = () => clear(chips,
    context.map((gid) => {
      const g = byId.get(gid);
      return h("span", { class: "context-chip" }, g.name || g.category,
        h("button", { type: "button", "aria-label": `Remove ${g.name} from the conversation`, onclick: () => { context = context.filter((x) => x !== gid); drawChips(); } }, icon("close")));
    }),
    h("button", { class: "quiet small-btn", type: "button", onclick: act(choosePieces) }, context.length ? "Change pieces" : "Add pieces"));

  const choosePieces = async () => {
    const picked = new Set(context);
    const ok = await dialog({
      title: "Pieces for the stylist",
      wide: true,
      body: [h("p", { class: "muted" }, "The stylist sees only these pieces and your saved preferences."),
        wardrobe.length ? h("div", { class: "grid tight" }, wardrobe.map((g) => garmentTile(g, { selectable: true, selected: picked.has(g.id),
          onToggle: (x, on) => (on ? picked.add(x.id) : picked.delete(x.id)) }))) : h("p", null, "Your wardrobe is empty.")],
      actions: [{ label: "Cancel", value: false }, { label: "Use these", primary: true, value: true }],
    });
    if (!ok) return;
    context = [...picked].slice(0, 8);
    drawChips();
  };

  const send = async (text) => {
    text = (text ?? input.value).trim();
    if (!text) { input.focus(); return; }
    messages.append(bubble({ role: "user", text }), h("p", { class: "status-text", role: "status" }, h("span", { class: "spinner" }), " Thinking…"));
    input.value = "";
    try {
      const view = await post("/api/stylist", { message: text, context, conversationId: conversation?.id });
      if (!conversation) { if (isCurrent()) ctx.go(`#/stylist/${view.id}`); return; }
      conversation = view;
      drawMessages();
    } catch (e) {
      messages.lastChild.remove();
      input.value = text;
      throw e;
    }
  };

  const attach = async () => {
    const files = (await pickFiles({ multiple: true })).filter(isImage);
    if (!files.length) return;
    const choice = await dialog({
      title: "What's this photo for?",
      body: [],
      actions: [{ label: "Cancel", value: null }, { label: "Use as a portrait", value: "portrait" }, { label: "Add to wardrobe", primary: true, value: "garment" }],
    });
    if (choice === "garment") {
      await addGarments(files, { onDone: (res) => { context = [...new Set([...context, res.id])]; byId.has(res.id) || refreshWardrobe(); } });
    } else if (choice === "portrait") {
      for (const f of files) {
        const form = new FormData();
        form.append("photo", f);
        await upload("/api/portraits", form);
      }
      // Look boards always work with a portrait; only the AI try-on preview depends on setup and permission.
      const tryOn = await get("/api/visualizations").then((v) => v.tryOnAvailable, () => false);
      toast([`Saved as a private portrait. Use it${tryOn ? " for a try-on preview" : ""} in `, h("a", { href: "#/visualize" }, "See it on me"), "."]);
    }
  };

  const refreshWardrobe = async () => {
    for (const g of await get("/api/garments?status=all")) byId.set(g.id, g);
    drawChips();
  };

  const drawMessages = () => {
    clear(messages, conversation?.messages?.length
      ? conversation.messages.map((m) => bubble(m, { ctx, wardrobe: byId, onSend: send, savedNotes }))
      : h("div", { class: "stack" },
        h("h1", null, "Stylist"),
        h("p", { class: "lead" }, "Ask about anything in your wardrobe."),
        h("div", { class: "prompts" }, PROMPTS.map((p) => h("button", { class: "secondary small-btn", type: "button", onclick: act(() => send(p)) }, p)))));
    requestAnimationFrame(() => messages.lastElementChild?.scrollIntoView({ block: "end" }));
  };

  clear(root, put(layout,
    h("aside", { class: "threads", "aria-label": "Conversations" },
      h("div", { class: "row spread mb-3" },
        h("h2", { class: "title-sm" }, "Conversations"),
        h("a", { class: "secondary small-btn", href: "#/stylist?new=1" }, "New")),
      threads.length ? h("ul", null, threads.map((t) => h("li", null, h("a", { href: `#/stylist/${t.id}`, "aria-current": t.id === id ? "page" : null },
        h("span", null, t.title), h("span", { class: "small muted" }, shortDate(t.updatedAt)))))) : h("p", { class: "small muted" }, "Nothing yet.")),
    h("div", { class: "chat" },
      id || composing ? h("div", { class: "row spread" },
        h("a", { class: "back", href: "#/stylist" }, "← Conversations"),
        id ? h("button", { class: "quiet small-btn", type: "button", onclick: act(async () => {
          if (!(await confirmAction("Delete this conversation?", "The messages are deleted. Anything you saved from it stays."))) return;
          await del(`/api/stylist/${id}`);
          if (isCurrent()) ctx.go("#/stylist");
        }) }, icon("trash"), " Delete") : null) : null,
      messages,
      h("form", { class: "composer", onsubmit: act(() => send()) },
        chips,
        input,
        h("div", { class: "row spread" },
          h("button", { class: "quiet small-btn", type: "button", onclick: act(attach) }, "Attach a photo"),
          h("button", { class: "primary", type: "submit" }, "Send"))))));

  input.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && (e.metaKey || e.ctrlKey)) { e.preventDefault(); input.form.requestSubmit(); }
  });
  drawChips();
  drawMessages();
  if (!id && query.get("message")) input.focus();
}

function put(el, ...kids) { el.append(...kids.flat().filter(Boolean)); return el; }

function bubble(m, opts = {}) {
  return h("div", { class: `msg ${m.role}` },
    h("div", { class: "text" }, m.text),
    (m.cards ?? []).map((c) => card(c, opts)));
}

function card({ type, data }, { onSend, savedNotes = new Set() }) {
  const designerLink = (look, occasion) => h("a", { class: "secondary small-btn", href: `#/designer${qs({ items: look.pieces.map((p) => p.garmentId).join(","), occasion })}` }, "Open in designer");
  const seeItLink = (look) => h("a", { class: "secondary small-btn", href: `#/visualize${qs({ items: look.pieces.map((p) => p.garmentId).join(",") })}` }, "See it on me");
  switch (type) {
    case "looks":
      return h("div", { class: "stack" },
        data.weather && !data.weather.isForecast ? h("p", { class: "small muted" }, data.weather.assumption) : null,
        data.looks.map((l, i) => lookCard(l, { title: `Option ${i + 1}`, actions: [designerLink(l, data.occasion), seeItLink(l)] })));
    case "styled":
      return h("div", { class: "stack" }, data.results.map((r) => h("div", { class: "stack" },
        h("h3", null, r.label),
        r.looks.length ? r.looks.map((l) => lookCard(l, { actions: [designerLink(l, r.occasion), seeItLink(l)] })) : h("p", { class: "muted" }, "Nothing suits this yet."))));
    case "garments":
      return h("div", { class: "grid tight" }, data.map((g) => garmentTile(g)));
    case "comparison":
      return h("div", { class: "panel stack" },
        h("div", { class: "grid tight" }, data.items.map((g) => garmentTile(g))),
        data.differences?.length ? h("p", { class: "small" }, `They differ in ${data.differences.map((d) => (d === "wearCount" ? "how often they're worn" : d)).join(", ")}.`) : h("p", { class: "small" }, "These look very alike."),
        h("a", { class: "secondary small-btn", href: `#/compare?ids=${data.items.map((g) => g.id).join(",")}` }, "Open the full comparison"));
    case "rating":
      return h("div", { class: "rating-card stack" },
        h("p", null, h("span", { class: "score" }, data.score), h("span", { class: "muted" }, " / 10")),
        h("ul", { class: "stack small" }, data.observations.map((o) => h("li", null, o))),
        data.items?.length ? h("a", { class: "secondary small-btn", href: `#/designer${qs({ items: data.items.map((g) => g.id).join(","), occasion: data.occasion })}` }, "Adjust in the designer") : null);
    case "gaps":
      return data.gaps.length
        ? h("ul", { class: "list" }, data.gaps.map((g) => h("li", null, h("div", null, h("strong", null, g.title), h("div", { class: "small muted" }, g.detail)))),
          h("li", null, h("a", { href: "#/gaps" }, "Decide on these in Wardrobe")))
        : h("p", { class: "muted" }, "No gaps for the occasions you've saved outfits for.");
    case "palette":
      return h("div", { class: "panel stack" },
        data.palette.length ? [h("p", { class: "label" }, "Your palette"), h("div", { class: "swatches" }, data.palette.map((c) => colorSwatch(c)))] : null,
        data.mostWorn.length ? [h("p", { class: "label" }, "Most worn"), h("div", { class: "swatches" }, data.mostWorn.map((c) => colorSwatch(c.color, `${c.wears}×`)))] : null,
        data.mostOwned.length ? [h("p", { class: "label" }, "Most owned"), h("div", { class: "swatches" }, data.mostOwned.map((c) => colorSwatch(c.color, `${c.count}`)))] : null,
        h("p", { class: "small muted" }, data.uncertainty),
        h("a", { class: "secondary small-btn", href: "#/colors" }, "Find my colors"));
    case "trip-start":
      return h("a", { class: "primary small-btn", href: `#/trips/new${qs({ place: data.place })}` }, data.place ? `Plan the trip to ${data.place}` : "Plan a trip");
    case "trip":
      return h("div", { class: "panel stack" },
        h("h3", null, data.name),
        h("p", { class: "small muted" }, data.destination ? `${data.destination}${data.startDate ? ` · ${shortDate(data.startDate)}` : ""}` : "Destination and dates still needed"),
        h("a", { class: "primary small-btn", href: `#/trips/${data.id}` }, "Continue planning"));
    case "preference": {
      const btn = h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
        await post("/api/profile/remember", { note: data.note });
        savedNotes.add(data.note);
        btn.parentElement.replaceWith(h("span", { class: "small muted" }, "Saved to your preferences"));
      }) }, "Remember this");
      return h("div", { class: "panel row spread" }, h("span", null, `“${data.note}”`),
        data.saved || savedNotes.has(data.note) ? h("span", { class: "small muted" }, "Saved to your preferences") : h("div", { class: "row" }, btn,
          h("button", { class: "quiet small-btn", type: "button", onclick: (e) => e.currentTarget.parentElement.replaceWith(h("span", { class: "small muted" }, "Not saved")) }, "Don't")));
    }
    case "sizing":
      return h("div", { class: "panel stack" }, adviceView(data),
        h("a", { class: "secondary small-btn", href: "#/sizes" }, "See all your sizes"));
    default:
      return null;
  }
}
