import { get, post } from "../api.js";
import { h, field, busy, toast } from "../ui.js";
import { resetToken } from "../reset.js";
import { LIMITS, checkEmail, checkPassword, checkLength, checkFields, clearOnInput } from "../validation.js";

export function render(root, { mode, query, ctx }) {
  if (mode === "forgot") return forgot(root, query, ctx);
  if (mode === "reset") return reset(root, query, ctx);
  const next = query.get("next") ?? "";
  const join = mode === "join";
  ctx.title(join ? "Accept your invite" : "Sign in");
  if (ctx.me?.signedIn && !join) {
    finish(next, ctx);
    return;
  }

  const error = h("p", { class: "error-text", role: "alert" });
  const submit = h("button", { type: "submit", class: "primary" }, join ? "Create my wardrobe" : "Sign in");
  // Ids, names and autocomplete tokens tell password managers which field is which. The invite code is kept out of
  // them on purpose, and the email is marked as the username right above the password.
  const prefix = join ? "join" : "signin";
  const form = h("form", { id: `${prefix}-form`, method: "post", action: "#", novalidate: true },
    join ? field("Invite code", h("input", { type: "text", id: "join-code", name: "code", required: true, autocomplete: "off", autocapitalize: "characters", spellcheck: "false",
      "data-1p-ignore": "", "data-lpignore": "true", "data-keeper-lockout": "", value: query.get("code") ?? "" })) : null,
    join ? field("Your name", h("input", { type: "text", id: "join-name", name: "displayName", autocomplete: "name", maxlength: LIMITS.displayName }), "Shown to people you share outfits or trips with.") : null,
    field("Email", h("input", { type: "email", id: `${prefix}-email`, name: "email", required: true, autocomplete: "username", autocapitalize: "none", spellcheck: "false", value: query.get("email") ?? "" })),
    field("Password", h("input", { type: "password", id: `${prefix}-password`, name: "password", required: true, minlength: join ? 10 : null, autocomplete: join ? "new-password" : "current-password" }),
      join ? "At least 10 characters." : null),
    error,
    submit);

  const input = (name) => form.querySelector(`[name="${name}"]`);
  clearOnInput(...form.querySelectorAll("input"));
  form.addEventListener("submit", (e) => {
    e.preventDefault();
    error.textContent = "";
    const data = Object.fromEntries(new FormData(form));
    const ok = checkFields([
      [input("code"), join && !data.code?.trim() ? "Enter the invite code from your invite." : null],
      [input("displayName"), join ? checkLength(data.displayName, LIMITS.displayName, "your name") : null],
      [input("email"), checkEmail(data.email)],
      [input("password"), join ? checkPassword(data.password) : data.password ? null : "Enter your password."],
    ]);
    if (!ok) return;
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

  const help = h("p", { class: "small" });
  root.append(h("div", { class: "auth-card" },
    h("h1", null, "Cloakroom"),
    form,
    join ? null : help,
    h("p", { class: "small" }, join
      ? h("a", { href: `#/signin${next ? `?next=${encodeURIComponent(next)}` : ""}` }, "Already have an account? Sign in")
      : h("a", { href: `#/join${next ? `?next=${encodeURIComponent(next)}` : ""}` }, "Have an invite code? Create your account"))));
  form.querySelector("input").focus();

  if (!join) {
    get("/api/auth/options").then((options) => {
      help.append(options?.emailReset
        ? h("a", { href: "#/forgot" }, "Forgot your password?")
        : "Forgot your password? Ask your household admin for a reset link.");
    }, () => help.append("Forgot your password? Ask your household admin for a reset link."));
  }
}

function card(title, intro, ...kids) {
  return h("div", { class: "auth-card" },
    h("h1", null, title),
    intro ? h("p", { class: "muted" }, intro) : null,
    ...kids);
}

const backToSignIn = () => h("p", { class: "small" }, h("a", { href: "#/signin" }, "Back to sign in"));

async function forgot(root, query, ctx) {
  ctx.title("Forgot your password");
  let options = null;
  try {
    options = await get("/api/auth/options");
  } catch {
    // Treated as unavailable below.
  }
  if (!options?.emailReset) {
    root.append(card("Forgot your password", "Ask your household admin for a reset link. They can make one in Settings, under Family access.", backToSignIn()));
    return;
  }

  const error = h("p", { class: "error-text", role: "alert" });
  const submit = h("button", { type: "submit", class: "primary" }, "Email me a link");
  const email = h("input", { type: "email", id: "forgot-email", name: "email", required: true, autocomplete: "username", autocapitalize: "none", spellcheck: "false", value: query.get("email") ?? "" });
  const form = h("form", { id: "forgot-form", method: "post", action: "#", novalidate: true }, field("Email", email), error, submit);
  const box = card("Forgot your password", "We'll email you a link to choose a new one.", form, backToSignIn());

  clearOnInput(email);
  form.addEventListener("submit", (e) => {
    e.preventDefault();
    error.textContent = "";
    if (!checkFields([[email, checkEmail(email.value)]])) return;
    busy(submit, async () => {
      let reply;
      try {
        reply = await post("/api/auth/forgot", { email: email.value });
      } catch (err) {
        error.textContent = err.message;
        return;
      }
      form.replaceWith(h("p", { role: "status" }, reply?.message ?? "Check your email."));
    });
  });

  root.append(box);
  email.focus();
}

function reset(root, query, ctx) {
  ctx.title("Choose a new password");
  const token = resetToken(query);
  if (!token) {
    root.append(card("Choose a new password", "This reset link isn't complete. Copy the whole link, or ask for a new one.", backToSignIn()));
    return;
  }

  const error = h("p", { class: "error-text", role: "alert" });
  const submit = h("button", { type: "submit", class: "primary" }, "Save and sign in");
  const password = h("input", { type: "password", id: "reset-password", name: "password", required: true, minlength: 10, autocomplete: "new-password" });
  // Tells password managers which login the new password is for. Filled in once the link checks out.
  const username = h("input", { type: "email", id: "reset-username", name: "username", autocomplete: "username", readonly: true });
  const account = field("Account", username);
  account.hidden = true;
  const form = h("form", { id: "reset-form", method: "post", action: "#", novalidate: true }, account, field("New password", password, "At least 10 characters."), error, submit);
  post("/api/auth/reset/account", { token }).then(({ email }) => {
    username.value = email;
    account.hidden = false;
  }, () => {});

  clearOnInput(password);
  form.addEventListener("submit", (e) => {
    e.preventDefault();
    error.textContent = "";
    if (!checkFields([[password, checkPassword(password.value)]])) return;
    busy(submit, async () => {
      try {
        await post("/api/auth/reset", { token, password: password.value });
      } catch (err) {
        error.textContent = err.message;
        return;
      }
      ctx.me = null;
      // Drop the token from the address bar and history.
      location.replace("#/");
      toast("Password changed. You're signed out everywhere else.");
    });
  });

  root.append(card("Choose a new password", "This signs you out everywhere else, ChatGPT included.", form, backToSignIn()));
  password.focus();
}

function finish(next, ctx) {
  // Only follow same-site targets: the app's own routes, or the OAuth consent page for ChatGPT.
  if (next.startsWith("#/")) location.hash = next;
  else if (next.startsWith("/oauth/") && !next.startsWith("//")) location.assign(next);
  else ctx.go("#/");
}
