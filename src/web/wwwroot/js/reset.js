// Reset links look like #/reset?token=…. Anything that isn't a plausible token is treated as no token,
// so a mangled link gets a clear message instead of a failed request.
export function resetToken(query) {
  const token = (query?.get("token") ?? "").trim();
  return /^[A-Za-z0-9_-]{20,100}$/.test(token) ? token : null;
}
