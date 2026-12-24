import { upload } from "./api.js";
import { h, dialog, toast } from "./ui.js";
import { pickFiles } from "./upload.js";
import { PORTRAIT_VIEWS, guessView } from "./portraits.js";

export const VIEW_HELP = "Front, 45°, side and back: full-length photos for try-ons and look boards. Face close-up: daylight, no filter, for likeness and color advice.";

export const guessFileView = async (file) => guessView(file.name, ...(await size(file)));

async function size(file) {
  try {
    const bitmap = await createImageBitmap(file);
    const out = [bitmap.width, bitmap.height];
    bitmap.close();
    return out;
  } catch { return [0, 0]; }
}

// Picks one or more photos (or takes one with the camera), asks what each shows with a first guess filled in, then
// uploads them. Resolves to how many were saved.
export async function addPortraits({ camera = false } = {}) {
  const files = await pickFiles({ multiple: !camera, capture: camera });
  if (!files.length) return 0;
  const rows = await Promise.all(files.map(async (file) => {
    const url = URL.createObjectURL(file);
    const guess = await guessFileView(file);
    const choice = h("select", { "aria-label": `What ${file.name} shows`, value: guess },
      PORTRAIT_VIEWS.map(([value, label]) => h("option", { value }, label)));
    return { file, url, choice };
  }));
  const go = await dialog({
    title: files.length === 1 ? "What does this photo show?" : "What does each photo show?",
    wide: files.length > 2,
    body: [
      h("p", { class: "small muted" }, VIEW_HELP),
      h("div", { class: "grid tight" }, rows.map((r) => h("label", { class: "stack" },
        h("div", { class: "frame" }, h("img", { src: r.url, alt: "" })), r.choice))),
    ],
    actions: [{ label: "Cancel", value: false }, { label: files.length === 1 ? "Save photo" : `Save ${files.length} photos`, primary: true, value: true }],
  });
  const views = rows.map((r) => r.choice.value);
  rows.forEach((r) => URL.revokeObjectURL(r.url));
  if (!go) return 0;
  let saved = 0;
  const failed = [];
  for (const [n, r] of rows.entries()) {
    const form = new FormData();
    form.append("photo", r.file);
    form.append("view", views[n]);
    try { await upload("/api/portraits", form); saved++; } catch (e) { failed.push(`${r.file.name}: ${e.message}`); }
  }
  if (failed.length) toast(`Couldn't save ${failed.join("; ")}`, { error: true });
  else toast(saved === 1 ? "Portrait saved." : `${saved} portraits saved.`);
  return saved;
}
