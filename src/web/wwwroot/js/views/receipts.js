import { get, post, upload } from "../api.js";
import { h, clear, act, toast, field, shortDate } from "../ui.js";
import { receiptLine, isLive, isLink, RECEIPT_ACCEPT } from "../receipt-state.js";

// The garment page's receipt block: read an order email, PDF, screenshot or pasted text the person has.
// Built once per page and re-attached on each redraw, so it keeps its own state and polling.
export function receiptsBlock(garmentId, { onFound, isCurrent }) {
  const root = h("div", { class: "receipts stack mt-3", "aria-labelledby": "receipts-h" });
  let status = null;
  let timer = null;
  let open = false;
  const file = h("input", { type: "file", name: "file", accept: RECEIPT_ACCEPT });
  const text = h("textarea", { name: "text", rows: 4, placeholder: "Paste the order email or a product link" });

  const load = async () => {
    const wasLive = isLive(status);
    status = await get(`/api/garments/${garmentId}/receipts`);
    if (!isCurrent()) return;
    draw();
    if (wasLive && !isLive(status)) onFound();
    poll();
  };
  const poll = () => {
    clearTimeout(timer);
    if (!isLive(status)) return;
    timer = setTimeout(() => { if (isCurrent()) load().catch(() => poll()); }, 2500);
  };

  function draw() {
    clear(root,
      h("h3", { id: "receipts-h" }, "Receipts"),
      h("p", { class: "small muted" }, "Add the order email or receipt and Cloakroom finds this piece's line. Only the item details are saved."),
      status.receipts.length ? h("ul", { class: "list small", "aria-live": "polite" }, status.receipts.slice(0, 3).map((r) => {
        const line = receiptLine(r);
        return h("li", null, h("span", { class: line.failed ? "" : "muted" }, line.live ? [h("span", { class: "spinner", "aria-hidden": "true" }), " "] : null, line.text,
          r.completedAt ? ` (${shortDate(r.completedAt)})` : ""));
      })) : null,
      h("div", { class: "row" },
        h("button", { id: "receipt-toggle", class: "disclosure-toggle", type: "button", "aria-expanded": String(open), "aria-controls": "receipt-panel", onclick: (ev) => {
          open = !open;
          ev.currentTarget.setAttribute("aria-expanded", String(open));
          document.getElementById("receipt-panel").hidden = !open;
        } }, "Add a receipt"),
        h("form", { id: "receipt-panel", class: "disclosure-panel stack", hidden: !open, onsubmit: act(async () => {
          const chosen = file.files[0];
          const pasted = text.value.trim();
          if (!chosen && !pasted) { toast("Choose a file or paste the receipt.", { error: true }); return; }
          if (chosen) {
            const form = new FormData();
            form.append("file", chosen);
            status = await upload(`/api/garments/${garmentId}/receipts`, form);
          } else status = await post(`/api/garments/${garmentId}/receipts`, { text: pasted });
          file.value = "";
          text.value = "";
          open = false;
          if (isLink(pasted) && !chosen) onFound();
          draw();
          poll();
        }) },
          field("Email, PDF or screenshot", file, "An .eml file saved from your email, a PDF receipt or a screenshot of the order."),
          field("Or paste it", text, "The order email's text, or the product link."),
          h("div", null, h("button", { class: "secondary", type: "submit" }, "Read receipt")))));
  }

  load().catch(() => clear(root));
  return { el: root };
}
