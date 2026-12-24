import { get, post, del } from "../api.js";
import { h, clear, frame, act, toast, emptyState, confirmAction, shortDate, plural } from "../ui.js";

// Garments and portraits deleted in the last 30 days. Restore puts one back exactly as it was.
export async function render(root) {
  const data = await get("/api/recently-deleted");
  const days = data.retentionDays;
  if (!data.items.length) {
    clear(root, emptyState("Nothing recently deleted",
      `Garments and portraits you delete stay here for ${days} days, so you can restore them. After that they're gone for good.`));
    return;
  }
  const kept = (item) => item.daysLeft <= 1 ? "Removed for good tomorrow" : `${plural(item.daysLeft, "day")} left`;
  clear(root,
    h("p", { class: "lead mb-5" }, `Restore anything you deleted in the last ${days} days. After that it's removed for good.`),
    h("div", { class: "grid" }, data.items.map((item) => h("article", { class: "tile" },
      h("span", { class: "badge" }, item.type === "portrait" ? "Portrait" : "Garment"),
      frame(item.image, item.name),
      h("span", { class: "tile-name" }, item.name),
      h("span", { class: "tile-meta" }, `Deleted ${shortDate(item.deletedAt)} · ${kept(item)}`),
      h("div", { class: "row" },
        h("button", { class: "secondary small-btn", type: "button", onclick: act(async () => {
          const restored = await post(`/api/recently-deleted/${item.type}/${item.id}/restore`);
          toast(item.type === "portrait" ? "Portrait restored." : `${item.name} is back in your wardrobe.`);
          if (restored?.type === "garment") location.hash = `#/wardrobe/${item.id}`;
          else render(root);
        }) }, "Restore"),
        h("button", { class: "danger small-btn", type: "button", onclick: act(async () => {
          const what = item.type === "portrait" ? "this portrait" : item.name;
          if (!(await confirmAction(`Delete ${what} now?`, "It's removed for good straight away and can't be restored from here."))) return;
          await del(`/api/recently-deleted/${item.type}/${item.id}?confirm=true`);
          toast("Deleted for good.");
          render(root);
        }) }, "Delete now"))))));
}
