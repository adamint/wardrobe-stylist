import { get, post, del } from "../api.js";
import { h, clear, frame, act, toast, emptyState, confirmAction, shortDate, plural, icon } from "../ui.js";

// Garments and portraits deleted in the last 30 days. Restore puts one back exactly as it was.
export async function render(root) {
  const data = await get("/api/recently-deleted");
  const days = data.retentionDays;
  if (!data.items.length) {
    clear(root, emptyState("Nothing recently deleted",
      `Deleted garments and portraits stay here for ${days} days.`));
    return;
  }
  const kept = (item) => item.daysLeft <= 1 ? "Removed for good tomorrow" : `${plural(item.daysLeft, "day")} left`;
  clear(root,
    h("p", { class: "lead mb-5" }, `Anything you deleted in the last ${days} days.`),
    h("div", { class: "grid" }, data.items.map((item) => h("article", { class: "tile with-actions" },
      item.type === "portrait" ? h("span", { class: "badge" }, "Portrait") : item.draft ? h("span", { class: "badge" }, "Draft") : null,
      frame(item.image, item.name),
      h("span", { class: "tile-name" }, item.name),
      h("span", { class: "tile-meta", title: `Deleted ${shortDate(item.deletedAt)}` }, kept(item)),
      h("div", { class: "row tile-actions" },
        h("button", { class: "secondary small-btn", type: "button", "aria-label": `Restore ${item.type === "portrait" ? "portrait" : item.name}`, onclick: act(async () => {
          const restored = await post(`/api/recently-deleted/${item.type}/${item.id}/restore`);
          toast(item.type === "portrait" ? "Portrait restored." : item.draft ? `${item.name} is back in Review.` : `${item.name} is back in your wardrobe.`);
          if (restored?.type === "garment") location.hash = `#/wardrobe/${item.id}`;
          else render(root);
        }) }, "Restore"),
        h("button", { class: "icon-btn danger-icon", type: "button", "aria-label": `Delete ${item.type === "portrait" ? "portrait" : item.name} now`, title: "Delete now", onclick: act(async () => {
          const what = item.type === "portrait" ? "this portrait" : item.name;
          if (!(await confirmAction(`Delete ${what} now?`, "This can't be undone."))) return;
          await del(`/api/recently-deleted/${item.type}/${item.id}?confirm=true`);
          toast("Deleted for good.");
          render(root);
        }) }, icon("trash")))))));
}
