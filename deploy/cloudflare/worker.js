// Serves Cloakroom at the custom domain. Scripts, styles, fonts and icons come from Cloudflare's edge without running
// this script (see run_worker_first in wrangler.jsonc). Pages come through here to get a CSP nonce, and the api paths
// go straight to the always-on api.

const API_PATHS = ["/api/", "/media/", "/mcp", "/oauth/", "/.well-known/"];

// The same headers web.cs adds, since these responses skip web.
const SECURITY_HEADERS = {
  "X-Content-Type-Options": "nosniff",
  "Referrer-Policy": "same-origin",
  "X-Frame-Options": "DENY",
  "Permissions-Policy": "camera=(self), geolocation=()",
};
const csp = (scriptSrc) =>
  `default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src ${scriptSrc}; connect-src 'self'; form-action 'self' https: http://localhost:* http://127.0.0.1:*; frame-ancestors 'none'; base-uri 'none'`;

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const api = API_PATHS.some((p) => url.pathname === p.replace(/\/$/, "") || url.pathname.startsWith(p));
    return api ? proxy(request, url, new URL(env.ORIGIN)) : page(request, env);
  },
};

// Cloudflare's bot checks add an inline script to every page and copy the nonce from the CSP header onto it
// (https://developers.cloudflare.com/cloudflare-challenges/challenge-types/javascript-detections/), so each page gets
// a fresh one. Pages are never stored, so a nonce is never reused.
async function page(request, env) {
  const asset = await env.ASSETS.fetch(request);
  const response = new Response(asset.body, asset);
  for (const [name, value] of Object.entries(SECURITY_HEADERS)) response.headers.set(name, value);
  if (!(response.headers.get("Content-Type") ?? "").startsWith("text/html")) {
    response.headers.set("Content-Security-Policy", csp("'self'"));
    return response;
  }
  const nonce = btoa(String.fromCharCode(...crypto.getRandomValues(new Uint8Array(18))));
  response.headers.set("Content-Security-Policy", csp(`'self' 'nonce-${nonce}'`));
  response.headers.set("Cache-Control", "no-store");
  return response;
}

async function proxy(request, url, origin) {
  const headers = new Headers(request.headers);
  headers.delete("host");
  headers.set("X-Forwarded-Host", url.host);
  headers.set("X-Forwarded-Proto", "https");
  const client = request.headers.get("CF-Connecting-IP");
  if (client) headers.set("X-Forwarded-For", client);

  const response = await fetch(new URL(url.pathname + url.search, origin), {
    method: request.method,
    headers,
    body: request.method === "GET" || request.method === "HEAD" ? null : request.body,
    redirect: "manual",
  });

  // Streams (MCP's server-sent events included) pass straight through.
  const proxied = new Response(response.body, response);
  for (const [name, value] of Object.entries(SECURITY_HEADERS)) proxied.headers.set(name, value);
  // MCP keeps its own rules, and media already carries the stricter policy the api sets.
  if (!url.pathname.startsWith("/mcp") && !url.pathname.startsWith("/api/media") && !url.pathname.startsWith("/media/"))
    proxied.headers.set("Content-Security-Policy", csp("'self'"));
  const location = proxied.headers.get("Location");
  if (location) {
    const target = new URL(location, origin);
    if (target.host === origin.host) {
      target.protocol = "https:";
      target.host = url.host;
      proxied.headers.set("Location", target.href);
    }
  }
  return proxied;
}
