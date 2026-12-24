// iPhone photos can arrive as HEIC on a Mac (dragged from Finder or Photos), which the server can't process. Safari can
// open HEIC, so it's turned into a JPEG here before upload. Browsers that can't open it get told straight away instead
// of after filling in the upload form.

export const HEIC_ADVICE = "This browser can't open HEIC photos. Save them as JPEG first, or add them from Safari. On iPhone: Settings → Camera → Formats → Most Compatible.";

// Big enough for a 12 MP iPhone photo at full size, and under Safari's canvas limit for larger ones.
export const MAX_EDGE = 4032;

export const isHeic = (f) => /^image\/hei[cf](-sequence)?$/i.test(f.type) || /\.(heic|heif)$/i.test(f.name);

export const jpegName = (name) => `${name.replace(/\.(heic|heif)$/i, "") || "photo"}.jpg`;

export function fit(width, height, max = MAX_EDGE) {
  const scale = Math.min(1, max / Math.max(width, height));
  return { width: Math.max(1, Math.round(width * scale)), height: Math.max(1, Math.round(height * scale)) };
}

// Resolves with the JPEG, or null when this browser can't decode the file.
export async function heicToJpeg(file) {
  const url = URL.createObjectURL(file);
  try {
    const img = new Image();
    img.src = url;
    try { await img.decode(); } catch { return null; }
    if (!img.naturalWidth) return null;
    const size = fit(img.naturalWidth, img.naturalHeight);
    const canvas = document.createElement("canvas");
    canvas.width = size.width;
    canvas.height = size.height;
    canvas.getContext("2d").drawImage(img, 0, 0, size.width, size.height);
    const blob = await new Promise((resolve) => canvas.toBlob(resolve, "image/jpeg", 0.9));
    return blob ? new File([blob], jpegName(file.name), { type: "image/jpeg", lastModified: file.lastModified }) : null;
  } finally {
    URL.revokeObjectURL(url);
  }
}

// Swaps each HEIC for a JPEG. Ones this browser can't open are left out and counted.
export async function convertHeic(files, toJpeg = heicToJpeg) {
  const out = [];
  let skipped = 0;
  for (const f of files) {
    if (!isHeic(f)) { out.push(f); continue; }
    const jpeg = await toJpeg(f);
    if (jpeg) out.push(jpeg);
    else skipped++;
  }
  return { files: out, skipped };
}
