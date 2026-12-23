import { post } from "../api.js";
import { h, mark, field, busy } from "../ui.js";

export function render(root, { mode, query, ctx }) {
  const next = query.get("next") ?? "";
  const join = mode === "join";
  ctx.title(join ? "Accept your invite" : "Sign in");
  if (ctx.me?.signedIn && !join) {
    finish(next, ctx);
    return;
  }

  const error = h("p", { class: "error-text", role: "alert" });
  const submit = h("button", { type: "submit", class: "primary" }, join ? "Create my wardrobe" : "Sign in");
  const form = h("form", { novalidate: true },
    join ? field("Invite code", h("input", { type: "text", name: "code", required: true, autocomplete: "one-time-code", autocapitalize: "characters", value: query.get("code") ?? "" })) : null,
    field("Email", h("input", { type: "email", name: "email", required: true, autocomplete: "email", value: query.get("email") ?? "" })),
    join ? field("Your name", h("input", { type: "text", name: "displayName", autocomplete: "given-name" }), "Shown to people you share outfits or trips with.") : null,
    field("Password", h("input", { type: "password", name: "password", required: true, minlength: join ? 10 : null, autocomplete: join ? "new-password" : "current-password" }),
      join ? "At least 10 characters." : null),
    error,
    submit);

  form.addEventListener("submit", (e) => {
    e.preventDefault();
    error.textContent = "";
    const data = Object.fromEntries(new FormData(form));
    busy(submit, async () => {
      try {
        await post(join ? "/api/auth/signup" : "/api/auth/signin", data);
      } catch (err) {
        error.textContent = err.message;
        return;
      }
      ctx.me = null;
      finish(next, ctx);
    });
  });

  root.append(h("div", { class: "auth-card" },
    mark("ornament center"),
    h("h1", null, "Cloakroom"),
    h("p", { class: "muted" }, join ? "Your invite opens a private wardrobe. Only you can see it." : "Your wardrobe, outfits and trips."),
    form,
    h("p", { class: "small" }, join
      ? h("a", { href: `#/signin${next ? `?next=${encodeURIComponent(next)}` : ""}` }, "Already have an account? Sign in")
      : h("a", { href: `#/join${next ? `?next=${encodeURIComponent(next)}` : ""}` }, "Have an invite code? Create your account"))));
  form.querySelector("input").focus();
}

function finish(next, ctx) {
  // Only follow same-site targets: the app's own routes, or the OAuth consent page for ChatGPT.
  if (next.startsWith("#/")) location.hash = next;
  else if (next.startsWith("/oauth/") && !next.startsWith("//")) location.assign(next);
  else ctx.go("#/");
}
