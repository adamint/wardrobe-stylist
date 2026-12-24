// Runs before the app itself loads, as a plain script so it starts as early as possible.

// After Cloakroom scales to zero, the api's container and the database each take a while to start, so nudge both
// straight away instead of after the page has loaded and asked who's signed in. Nothing reads the answer. When the
// api answered in the last few minutes (api.js keeps the time), it's still up and the nudge is skipped.
let awakeAt = 0;
try { awakeAt = Number(localStorage.getItem("cloakroom.awakeAt")) || 0; } catch { /* private mode */ }
if (Date.now() - awakeAt > 4 * 60_000) fetch("/api/wake", { cache: "no-store", credentials: "same-origin" }).catch(() => {});

// The service worker keeps the app's own files on this device, so the next visit opens without waiting for the
// server (see sw.js). Once the page has loaded, it's told every file the page used, lazy ones included.
if ("serviceWorker" in navigator) {
  navigator.serviceWorker.register("/sw.js").catch(() => {});
  addEventListener("load", () => {
    navigator.serviceWorker.ready.then((reg) => {
      const urls = performance.getEntriesByType("resource").map((e) => e.name).filter((u) => u.startsWith(location.origin));
      reg.active?.postMessage({ type: "keep", urls: ["/", ...urls] });
    }).catch(() => {});
  });
}
