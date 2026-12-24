import { get, patch, upload } from "../api.js";
import { h, clear, act, toast, field, fullDate } from "../ui.js";
import { pickFiles } from "../upload.js";
import { colorSwatch } from "./settings.js";
import { analyze, average } from "../colors.js";
import { colorOrder, viewLabel } from "../portraits.js";
import { guessFileView } from "../portrait-upload.js";

export async function render(root, { ctx }) {
  ctx.title("Find my colors");
  let [palette, profile, portraits] = await Promise.all([get("/api/palette"), get("/api/profile"), get("/api/portraits")]);
  const split = (s) => s.split(",").map((x) => x.trim()).filter(Boolean);
  const list = (values) => h("input", { type: "text", value: values.join(", ") });

  // The color fields below. A field the person hasn't edited follows every save, so a later
  // "Save colors" never sends back values from before a photo was saved. A half-typed edit is kept.
  const normal = (values) => [...new Set(values.map((x) => x.toLowerCase()))].join("\n");
  const handFields = [
    { key: "likedColors", current: () => profile.likedColors },
    { key: "avoidedColors", current: () => profile.avoidedColors },
    { key: "palette", current: () => palette.palette },
  ];
  for (const f of handFields) { f.saved = f.current(); f.input = list(f.saved); }
  const edited = (f) => normal(split(f.input.value)) !== normal(f.saved);

  // A field typed into while the save is in flight keeps the newer text and stays unsaved, rather than being
  // overwritten by the server's copy of what was there before.
  const save = async (changes, message, fromHandForm = false) => {
    const before = new Map(handFields.map((f) => [f, f.input.value]));
    const follow = handFields.filter((f) => fromHandForm || !edited(f));
    await patch("/api/profile", changes);
    palette = await get("/api/palette");
    profile = await get("/api/profile");
    for (const f of handFields) {
      if (f.key in changes) f.saved = f.current();
      if (!follow.includes(f) || f.input.value !== before.get(f)) continue;
      f.saved = f.current();
      f.input.value = f.saved.join(", ");
    }
    drawSummary();
    toast(message ?? "Saved.");
  };

  // What the wardrobe says
  const summary = h("section", { class: "stack" });
  const drawSummary = () => clear(summary,
    h("h2", { class: "section-title" }, h("span", null, "What you already reach for")),
    palette.mostWorn.length ? [h("p", { class: "label" }, "Worn most"), h("div", { class: "swatches" }, palette.mostWorn.map((c) => colorSwatch(c.color, `${c.wears}×`)))] : null,
    palette.mostOwned.length ? [h("p", { class: "label" }, "Owned most"), h("div", { class: "swatches" }, palette.mostOwned.map((c) => colorSwatch(c.color, String(c.count))))] : null,
    !palette.mostWorn.length && !palette.mostOwned.length ? h("p", { class: "muted" }, "Fills in as you add garments and log what you wear.") : null,
    palette.palette.length ? [h("p", { class: "label" }, "Your saved palette"), h("div", { class: "swatches" }, palette.palette.map((c) => colorSwatch(c)))] : null,
    palette.notes ? h("p", null, palette.notes) : null);

  // From a photo
  const photoBox = h("section", { class: "stack" });
  const result = h("div", { class: "stack", "aria-live": "polite" });
  let samples = { skin: null, hair: null };
  let step = "skin";
  const canvas = h("canvas", { class: "sample-canvas", hidden: true, "aria-label": "Your photo. Tap your cheek, then your hair." });
  const prompt = h("p", { class: "status-text", role: "status" });
  const ctx2d = canvas.getContext("2d", { willReadFrequently: true });

  const drawPrompt = () => {
    if (canvas.hidden) { prompt.textContent = ""; return; }
    prompt.textContent = step === "skin" ? "Tap your cheek, on a well-lit spot away from shadow and makeup."
      : step === "hair" ? "Now tap your hair, or skip it." : "";
  };

  const loadPhoto = (url) => new Promise((resolve, reject) => {
    const img = new Image();
    img.onload = () => {
      const scale = Math.min(1, 720 / Math.max(img.width, img.height));
      canvas.hidden = false;
      canvas.width = Math.round(img.width * scale);
      canvas.height = Math.round(img.height * scale);
      ctx2d.drawImage(img, 0, 0, canvas.width, canvas.height);
      samples = { skin: null, hair: null };
      step = "skin";
      drawPrompt();
      clear(result);
      resolve();
    };
    img.onerror = () => reject(new Error("This photo can't be read here. Try a JPEG or PNG."));
    img.src = url;
  });

  const sampleAt = (x, y) => {
    const r = 5;
    const sx = Math.max(0, Math.min(canvas.width - 2 * r, Math.round(x) - r));
    const sy = Math.max(0, Math.min(canvas.height - 2 * r, Math.round(y) - r));
    const data = ctx2d.getImageData(sx, sy, 2 * r, 2 * r).data;
    const pixels = [];
    for (let i = 0; i < data.length; i += 4) pixels.push([data[i], data[i + 1], data[i + 2]]);
    return average(pixels);
  };

  canvas.addEventListener("click", (e) => {
    if (step === "done") return;
    const rect = canvas.getBoundingClientRect();
    const rgb = sampleAt((e.clientX - rect.left) * (canvas.width / rect.width), (e.clientY - rect.top) * (canvas.height / rect.height));
    samples[step] = rgb;
    step = step === "skin" ? "hair" : "done";
    drawPrompt();
    drawResult();
  });

  const drawResult = () => {
    syncShades();
    if (!samples.skin) { clear(result); return; }
    const a = analyze(samples.skin, samples.hair);
    const avoidToo = h("input", { type: "checkbox" });
    clear(result,
      h("div", { class: "row" },
        h("span", { class: "chip-sample", style: `background:rgb(${samples.skin.join(",")})`, title: "Skin sample" }),
        samples.hair ? h("span", { class: "chip-sample", style: `background:rgb(${samples.hair.join(",")})`, title: "Hair sample" }) : null,
        h("strong", null, a.summary)),
      a.warnings.map((w) => h("p", { class: "status-text warn" }, w)),
      h("p", { class: "label" }, "Colors that tend to suit this"),
      h("div", { class: "swatches" }, a.suits.map((c) => colorSwatch(c))),
      h("p", { class: "label" }, "Often less flattering near the face"),
      h("div", { class: "swatches" }, a.avoid.map((c) => colorSwatch(c))),
      a.advice.map((t) => h("p", null, t)),
      h("p", { class: "small muted" }, "Lighting and screen color affect this, so treat it as a starting point."),
      h("label", { class: "check" }, avoidToo, h("span", null, "Also add the less flattering colors to the ones I avoid")),
      h("div", { class: "row" },
        step === "hair" ? h("button", { class: "quiet", type: "button", onclick: () => { step = "done"; drawPrompt(); drawResult(); } }, "Skip hair") : null,
        h("button", { class: "primary", type: "button", onclick: act(async () => {
          const changes = {
            palette: [...new Set([...palette.palette, ...a.suits])],
            paletteNotes: `${a.summary} Estimated from a photo on ${fullDate(new Date())}.`,
          };
          if (avoidToo.checked) changes.avoidedColors = [...new Set([...profile.avoidedColors, ...a.avoid])];
          await save(changes, "Added to your palette.");
        }) }, "Save to my palette"),
        h("button", { class: "quiet", type: "button", onclick: () => { samples = { skin: null, hair: null }; step = "skin"; drawPrompt(); drawResult(); } }, "Start again")));
  };

  // Without tapping a photo: pick the closest shades directly. Also the keyboard route.
  const hex = (rgb) => `#${rgb.map((v) => v.toString(16).padStart(2, "0")).join("")}`;
  const rgbOf = (value) => [1, 3, 5].map((i) => parseInt(value.slice(i, i + 2), 16));
  const skinShade = h("input", { type: "color", value: "#c99a7a" });
  const hairShade = h("input", { type: "color", value: "#3b2a20" });
  const shadeForm = h("form", { class: "row shade-form", onsubmit: (e) => {
    e.preventDefault();
    samples = { skin: rgbOf(skinShade.value), hair: rgbOf(hairShade.value) };
    step = "done";
    drawPrompt();
    drawResult();
  } },
  h("span", { class: "small muted" }, "Or choose the closest shades:"),
  h("label", { class: "check small" }, skinShade, h("span", null, "Skin")),
  h("label", { class: "check small" }, hairShade, h("span", null, "Hair")),
  h("button", { class: "quiet small-btn", type: "submit" }, "Use these"));
  const syncShades = () => {
    if (samples.skin) skinShade.value = hex(samples.skin);
    if (samples.hair) hairShade.value = hex(samples.hair);
  };

  const portraitPicker = h("div", { class: "row" });
  const drawPortraits = () => clear(portraitPicker,
    colorOrder(portraits).map((p) => h("button", { class: "portrait-pick", type: "button", "aria-label": `Use portrait, ${viewLabel(p.view)}`, title: viewLabel(p.view),
      onclick: act(() => loadPhoto(p.url)) }, h("img", { src: p.url, alt: "" }))),
    h("button", { class: "secondary", type: "button", onclick: act(async () => {
      const files = await pickFiles({ multiple: false });
      if (!files.length) return;
      const form = new FormData();
      form.append("photo", files[0]);
      form.append("view", await guessFileView(files[0]));
      const saved = await upload("/api/portraits", form);
      portraits = await get("/api/portraits");
      drawPortraits();
      await loadPhoto((portraits.find((p) => p.id === saved.id) ?? portraits[0]).url);
    }) }, portraits.length ? "Upload another" : "Upload a photo"));
  drawPortraits();
  clear(photoBox,
    h("h2", { class: "section-title" }, h("span", null, "From a photo")),
    h("p", null, "Use a recent daylight photo, facing a window, with no filter. It stays private, and the sampling happens on this device."),
    portraitPicker,
    h("div", { class: "sample-area" }, canvas, prompt),
    shadeForm,
    result);
  drawPrompt();

  // By hand. Only the fields the person changed are sent.
  const [likedI, avoidedI, paletteI] = handFields.map((f) => f.input);
  const handForm = h("form", { class: "stack", onsubmit: act(async () => {
    const changes = Object.fromEntries(handFields.filter(edited).map((f) => [f.key, split(f.input.value)]));
    if (!Object.keys(changes).length) return;
    await save(changes, "Colors saved.", true);
  }) },
    h("h2", { class: "section-title" }, h("span", null, "Your colors")),
    h("div", { class: "form-grid" },
      field("Colors I like", likedI, "Separate with commas."),
      field("Colors I avoid", avoidedI, "Suggestions leave these out."),
      field("Palette that suits me", paletteI, "From a photo above, or your own list.")),
    h("div", null, h("button", { class: "secondary", type: "submit" }, "Save colors")));

  drawSummary();
  clear(root,
    h("div", { class: "page-head" }, h("div", null, h("h1", null, "Find my colors"),
      h("p", { class: "lead" }, "The colors outfit suggestions lean toward."))),
    h("div", { class: "colors-layout" }, summary, photoBox),
    handForm,
    h("p", { class: "small muted" }, palette.uncertainty));
}
