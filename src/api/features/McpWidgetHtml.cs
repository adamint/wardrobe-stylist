namespace Cloakroom.Api;

// The ChatGPT widgets. Each is one self-contained page with no external requests: data and photos arrive with the
// tool result, and the buttons call Cloakroom's own tools through the host.
public static class McpWidgetHtml
{
    private const string Style = """
        :root{--paper:#faf8f3;--plate:#f2eee6;--card:#fdfcf9;--ink:#1f1d1a;--muted:#5c574f;--rule:#e0dbd1;--rule-strong:#8c8478;--accent:#3a5470;--accent-tint:rgba(58,84,112,.08);--ok:#2d5c3b;--danger:#9b2c22;--serif:"Newsreader","Iowan Old Style",Palatino,Georgia,serif;--sans:system-ui,-apple-system,"Segoe UI",Roboto,"Helvetica Neue",sans-serif}
        *{box-sizing:border-box}
        html,body{margin:0;background:var(--paper);color:var(--ink);font:15px/1.45 var(--sans);-webkit-font-smoothing:antialiased}
        main{padding:16px;max-width:960px;margin:0 auto}
        h1{font:700 1.3rem/1.2 var(--serif);letter-spacing:-.01em;margin:0}
        h2{font:700 1.05rem/1.25 var(--serif);letter-spacing:-.01em;margin:0}
        p{margin:0}
        .meta{color:var(--muted);font-size:.85rem}
        .head{display:flex;flex-wrap:wrap;align-items:baseline;justify-content:space-between;gap:4px 16px;padding-bottom:12px;border-bottom:1px solid var(--rule);margin-bottom:16px}
        .btn{min-height:44px;padding:0 16px;border:1px solid var(--rule-strong);background:var(--card);color:var(--ink);border-radius:2px;font:600 .9rem/1 var(--sans);cursor:pointer}
        .btn.primary{background:var(--accent);border-color:var(--accent);color:#fff}
        .btn:disabled{opacity:.45;cursor:default}
        .btn:focus-visible,a:focus-visible,input:focus-visible,textarea:focus-visible{outline:2px solid var(--accent);outline-offset:2px}
        a.open{color:var(--accent);font-weight:600;font-size:.9rem;text-decoration:underline;text-underline-offset:3px;display:inline-flex;align-items:center;min-height:44px}
        .status{min-height:1.45em;font-size:.88rem;color:var(--muted);margin-top:8px}
        .status.error{color:var(--danger)}.status.ok{color:var(--ok)}
        .empty{color:var(--muted);padding:8px 0}
        .ph{display:flex;align-items:center;justify-content:center;text-align:center;padding:12px;color:var(--muted);font-size:.85rem;background:var(--plate)}
        """;

    // Talks to ChatGPT through window.openai when it's there, otherwise through the MCP Apps bridge (JSON-RPC over
    // postMessage). start(render) gets {data, meta} for every tool result; call() runs a tool; open() opens a link.
    private const string Bridge = """
        const app = (() => {
          const oa = window.openai;
          let seq = 0, onResult = () => {}, last;
          const pending = new Map();
          const post = m => window.parent.postMessage(m, "*");
          const request = (method, params) => new Promise((resolve, reject) => {
            const id = ++seq; pending.set(id, { resolve, reject }); post({ jsonrpc: "2.0", id, method, params });
          });
          const notify = (method, params) => post({ jsonrpc: "2.0", method, params });
          const shape = r => r ? { data: r.structuredContent ?? null, meta: r._meta ?? {} } : null;
          if (!oa) {
            window.addEventListener("message", e => {
              if (e.source !== window.parent) return;
              const m = e.data;
              if (!m || m.jsonrpc !== "2.0") return;
              if (m.method === undefined && pending.has(m.id)) {
                const p = pending.get(m.id); pending.delete(m.id);
                m.error ? p.reject(new Error(m.error.message || "That didn't work.")) : p.resolve(m.result);
              } else if (m.method === "ui/notifications/tool-result") onResult(shape(m.params));
              else if ((m.method === "ui/resource-teardown" || m.method === "ping") && m.id !== undefined) post({ jsonrpc: "2.0", id: m.id, result: {} });
            });
            request("ui/initialize", { appCapabilities: {}, clientInfo: { name: "cloakroom", version: "1.0.0" }, protocolVersion: "2026-01-26" })
              .then(() => notify("ui/notifications/initialized", {})).catch(() => {});
          }
          const fromOpenAI = () => {
            if (oa.toolOutput === last) return;
            last = oa.toolOutput;
            onResult({ data: oa.toolOutput ?? null, meta: oa.toolResponseMetadata ?? {} });
          };
          const text = r => (r?.content || []).filter(c => c.type === "text").map(c => c.text).join("\n") || (typeof r?.result === "string" ? r.result : "");
          const parse = s => { try { return JSON.parse(s); } catch { return null; } };
          const size = () => {
            const height = Math.ceil(document.documentElement.getBoundingClientRect().height);
            if (oa?.notifyIntrinsicHeight) oa.notifyIntrinsicHeight(height);
            else if (!oa) notify("ui/notifications/size-changed", { height });
          };
          document.addEventListener("click", e => {
            const a = e.target.closest && e.target.closest("a[data-open]");
            if (a && open(a.href)) e.preventDefault();
          });
          function open(url) {
            if (!/^https?:\/\//.test(url)) return false;
            if (oa?.openExternal) { oa.openExternal({ href: url }); return true; }
            if (!oa) { request("ui/open-link", { url }).catch(() => window.open(url, "_blank", "noopener")); return true; }
            return false;
          }
          return {
            start(render) {
              onResult = render;
              // Waits for the rest of the page script, so render can use anything declared after start().
              if (oa) { queueMicrotask(fromOpenAI); window.addEventListener("openai:set_globals", fromOpenAI); }
              new ResizeObserver(size).observe(document.body);
            },
            async call(name, args) {
              try {
                const r = oa ? await oa.callTool(name, args) : await request("tools/call", { name, arguments: args });
                const t = text(r);
                return { ok: !r?.isError, text: t, data: r?.structuredContent ?? parse(t), meta: r?._meta ?? {} };
              } catch (e) {
                return { ok: false, text: e?.message || "That didn't work. Try again from the chat.", data: null, meta: {} };
              }
            },
          };
        })();
        function h(tag, attrs, ...children) {
          const el = document.createElement(tag);
          for (const [k, v] of Object.entries(attrs || {})) {
            if (v === false || v == null) continue;
            if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
            else el.setAttribute(k, v === true ? "" : String(v));
          }
          for (const c of children.flat()) if (c != null && c !== false) el.append(c.nodeType ? c : String(c));
          return el;
        }
        const safeUrl = u => typeof u === "string" && /^https?:\/\//.test(u) ? u : null;
        const safeImage = u => typeof u === "string" && /^data:image\/(jpeg|png|webp|gif);base64,/.test(u) ? u : null;
        const openLink = (url, label) => safeUrl(url) ? h("a", { class: "open", href: url, target: "_blank", rel: "noopener", "data-open": true }, label || "Open in Cloakroom") : null;
        """;

    private static string Page(string title, string css, string script) => $"""
        <!doctype html>
        <html lang="en-US">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{title}</title>
        <style>{Style}{css}</style>
        </head>
        <body>
        <main id="root" aria-live="polite"><p class="empty">Loading…</p></main>
        <script>{Bridge}{script}</script>
        </body>
        </html>
        """;

    public static readonly string PhotoReview = Page("Photo review", """
        .pair{display:grid;grid-template-columns:1fr 1fr;gap:12px}
        figure{margin:0}
        figure img,figure .ph{width:100%;aspect-ratio:4/5;object-fit:contain;background:var(--plate);border:1px solid var(--rule);display:block}
        figcaption{font-size:.82rem;color:var(--muted);margin-top:6px}
        figcaption b{color:var(--ink);font-weight:600}
        .asked{margin-top:12px;font-size:.88rem;color:var(--muted)}
        .actions{display:flex;flex-wrap:wrap;gap:8px;margin-top:16px}
        .change{margin-top:12px;display:grid;gap:8px}
        .change label{font-weight:600;font-size:.88rem}
        textarea{width:100%;min-height:72px;padding:10px;border:1px solid var(--rule-strong);border-radius:2px;background:var(--card);color:var(--ink);font:inherit;resize:vertical}
        .foot{margin-top:8px;border-top:1px solid var(--rule);display:flex;justify-content:flex-end}
        @media (max-width:420px){.actions .btn{flex:1 1 100%}}
        """, """
        const root = document.getElementById("root");
        let state = null, busy = false, asking = false, message = "", tone = "", stale = false;
        const statusLabel = { ready: "ready to review", approved: "approved", pending: "being made" };
        app.start(r => { if (r?.data) { state = r; asking = false; message = ""; stale = false; render(); } });

        function figure(src, caption) {
          const img = safeImage(src);
          return h("figure", {},
            img ? h("img", { src: img, alt: caption }) : h("div", { class: "ph" }, "Open in Cloakroom to see it."),
            h("figcaption", {}, caption));
        }

        function render() {
          const d = state.data, images = state.meta?.["cloakroom/images"] || {}, rev = d.revision;
          const approved = rev && !d.usingOriginal && (rev.status === "approved" || d.approvedRevisionId === rev.id);
          const canApprove = rev && rev.status === "ready" && !busy;
          const children = [
            h("div", { class: "head" },
              h("h1", {}, d.garment || "Garment"),
              h("p", { class: "meta" }, rev ? `Revision ${rev.number}, ${statusLabel[rev.status] || rev.status}` : "No catalog draft yet")),
            h("div", { class: "pair" },
              figure(images.original, "Original" + (d.usingOriginal ? " (in use)" : "")),
              figure(images.draft, rev ? `Draft, revision ${rev.number}` + (approved ? " (in use)" : "") : "Draft")),
            rev?.instruction ? h("p", { class: "asked" }, `Asked for: ${rev.instruction}`) : null,
            h("div", { class: "actions" },
              h("button", { class: "btn primary", disabled: !canApprove || approved, onclick: approve },
                approved ? `Revision ${rev.number} approved` : rev ? `Approve revision ${rev.number}` : "Approve"),
              h("button", { class: "btn", disabled: busy || d.usingOriginal, onclick: keepOriginal }, d.usingOriginal ? "Using the original" : "Keep original"),
              h("button", { class: "btn", disabled: busy, "aria-expanded": asking ? "true" : "false", onclick: () => { asking = !asking; render(); focusChange(); } }, "Request a change")),
          ];
          if (asking) children.push(h("form", { class: "change", onsubmit: requestChange },
            h("label", { for: "instruction" }, "What should change?"),
            h("textarea", { id: "instruction", name: "instruction", maxlength: "500", placeholder: "For example, a looser crop or straighten the collar", required: true }),
            h("div", { class: "actions" }, h("button", { class: "btn primary", type: "submit", disabled: busy }, "Send request"),
              h("button", { class: "btn", type: "button", onclick: () => { asking = false; render(); } }, "Cancel"))));
          children.push(h("p", { class: "status " + tone, role: "status" }, message));
          if (stale) children.push(h("button", { class: "btn", disabled: busy, onclick: refresh }, "Show the current version"));
          children.push(h("div", { class: "foot" }, openLink(d.url)));
          root.replaceChildren(...children);
        }

        function focusChange() { document.getElementById("instruction")?.focus(); }

        async function run(label, name, args, done) {
          busy = true; message = label; tone = ""; render();
          const r = await app.call(name, args);
          busy = false;
          if (r.ok) { message = done; tone = "ok"; stale = false; await refresh(true); }
          else { message = r.text || "That didn't work."; tone = "error"; stale = true; render(); }
        }

        async function refresh(quiet) {
          busy = true; if (quiet !== true) { message = "Fetching the current version…"; tone = ""; } render();
          const r = await app.call("render_photo_review", { id: state.data.id });
          busy = false;
          if (r.ok && r.data) { const keep = quiet === true ? [message, tone] : ["", ""]; state = { data: r.data, meta: r.meta }; [message, tone] = keep; stale = false; }
          else if (quiet !== true) { message = r.text || "Couldn't fetch the current version."; tone = "error"; }
          render();
        }

        function approve() {
          const d = state.data, rev = d.revision;
          run(`Approving revision ${rev.number}…`, "decide_photo_revision",
            { id: d.id, revision_id: rev.id, decision: "approve", revision_number: rev.number, expected_version: d.version },
            `Approved revision ${rev.number}.`);
        }

        function keepOriginal() { run("Switching to the original…", "use_original_photo", { id: state.data.id }, "Using the original photo."); }

        function requestChange(e) {
          e.preventDefault();
          const instruction = new FormData(e.target).get("instruction")?.toString().trim();
          if (!instruction) return;
          asking = false;
          run("Requesting a new edit…", "request_photo_revision",
            { id: state.data.id, instruction, request_id: crypto.randomUUID() },
            "Requested. Ask in the chat to see the new draft in a minute or two.");
        }
        """);

    public static readonly string Cards = Page("Cloakroom", """
        .grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:12px}
        .card{background:var(--card);border:1px solid var(--rule);display:flex;flex-direction:column}
        .card img,.card .ph{width:100%;aspect-ratio:4/5;object-fit:cover;background:var(--plate);display:block;border-bottom:1px solid var(--rule)}
        .card .body{padding:10px 12px 4px;display:grid;gap:2px;flex:1}
        .card .body a.open{min-height:40px}
        .card h2{font-size:1rem}
        .looks{display:grid;gap:12px;margin-top:16px}
        .look{background:var(--card);border:1px solid var(--rule);padding:12px}
        .look .reason{margin-top:4px;font-size:.9rem}
        .look-body{display:grid;gap:12px;margin-top:10px}
        .look-body:has(.mockup){grid-template-columns:minmax(150px,220px) minmax(0,1fr);align-items:start}
        .mockup{width:100%;aspect-ratio:4/5;background:var(--plate);display:block}
        .look-body .pieces{margin-top:0;flex-wrap:wrap}
        @media (max-width:520px){.look-body:has(.mockup){grid-template-columns:minmax(0,1fr)}.mockup{max-width:280px;justify-self:center}.look-body .pieces{flex-wrap:nowrap}}
        .pieces{display:flex;gap:8px;overflow-x:auto;margin-top:10px;padding-bottom:4px}
        .piece{flex:0 0 96px;font-size:.78rem;color:var(--muted)}
        .piece img,.piece .ph{width:96px;height:120px;object-fit:cover;background:var(--plate);border:1px solid var(--rule);display:block;font-size:.7rem;padding:4px}
        .piece span{display:block;margin-top:4px;color:var(--ink);line-height:1.25}
        .tag{display:inline-block;font-size:.72rem;font-weight:600;letter-spacing:.04em;text-transform:uppercase;color:var(--accent);background:var(--accent-tint);padding:2px 6px;margin-left:6px;vertical-align:middle}
        h1+.meta{margin-top:2px}
        .section{font:600 .78rem/1 var(--sans);letter-spacing:.06em;text-transform:uppercase;color:var(--muted);margin:20px 0 8px}
        """, """
        const root = document.getElementById("root");
        app.start(r => { if (r?.data) render(r.data, r.meta?.["cloakroom/images"] || {}); });

        const photo = (images, id, name) => {
          const src = safeImage(images[id]);
          return src ? h("img", { src, alt: name, loading: "lazy" }) : h("div", { class: "ph" }, "Open in Cloakroom to see it.");
        };
        const details = g => [g.category, g.color, g.brand].filter(x => x && x !== "unknown").join(" · ");

        function render(d, images) {
          const garments = d.garments || [], looks = d.looks || [];
          const count = garments.length + looks.length;
          const children = [h("div", { class: "head" },
            h("div", {}, h("h1", {}, d.title || (looks.length && !garments.length ? "Looks" : "Pieces")),
              h("p", { class: "meta" }, count === 1 ? "1 item" : `${count} items`)),
            openLink(d.url, "Open wardrobe"))];
          if (!count) children.push(h("p", { class: "empty" }, "Nothing to show."));
          if (garments.length) {
            if (looks.length) children.push(h("p", { class: "section" }, "Pieces"));
            children.push(h("div", { class: "grid" }, garments.map(g => h("article", { class: "card" },
              photo(images, g.id, g.name),
              h("div", { class: "body" }, h("h2", {}, g.name), h("p", { class: "meta" }, details(g)), openLink(g.url))))));
          }
          if (looks.length) {
            if (garments.length) children.push(h("p", { class: "section" }, "Looks"));
            children.push(h("div", { class: "looks" }, looks.map(l => h("article", { class: "look" },
              h("h2", {}, l.name, l.saved ? h("span", { class: "tag" }, "Saved") : null),
              l.reason ? h("p", { class: "reason" }, l.reason) : null,
              h("div", { class: "look-body" },
                l.mockup && safeImage(images[l.mockup]) ? h("img", { class: "mockup", src: safeImage(images[l.mockup]), alt: `The look laid out: ${(l.pieces || []).map(p => p.name).join(", ")}` }) : null,
                h("div", { class: "pieces" }, (l.pieces || []).map(p => h("a", { class: "piece", href: safeUrl(p.url), target: "_blank", rel: "noopener", "data-open": true, "aria-label": `Open ${p.name} in Cloakroom` },
                  photo(images, p.id, p.name), h("span", {}, p.name))))),
              openLink(l.url, l.saved ? "Open in Cloakroom" : "Compare in Cloakroom")))));
          }
          if (d.missing?.length) children.push(h("p", { class: "meta" }, d.missing.length === 1 ? "One piece wasn't found." : `${d.missing.length} pieces weren't found.`));
          root.replaceChildren(...children);
        }
        """);

    public static readonly string PackingList = Page("Packing list", """
        .progress{height:4px;background:var(--plate);margin:-4px 0 16px}
        .progress span{display:block;height:100%;background:var(--accent);transition:width .2s}
        ul{list-style:none;margin:0 0 16px;padding:0;border-top:1px solid var(--rule)}
        li{border-bottom:1px solid var(--rule)}
        label.item{display:flex;align-items:center;gap:12px;min-height:44px;padding:6px 2px;cursor:pointer}
        input[type=checkbox]{width:20px;height:20px;margin:0;accent-color:var(--accent);flex:none}
        .label{flex:1}
        .packed .label{color:var(--muted);text-decoration:line-through}
        .note{font-size:.75rem;color:var(--muted);white-space:nowrap}
        .note.missing{color:var(--danger)}
        .section{font:600 .78rem/1 var(--sans);letter-spacing:.06em;text-transform:uppercase;color:var(--muted);margin:16px 0 8px}
        """, """
        const root = document.getElementById("root");
        let trip = null, message = "", tone = "";
        const saving = new Set();
        app.start(r => { if (r?.data) { trip = r.data; render(); } });

        const groups = [
          ["Clothes", e => e.kind === "garment"],
          ["Still to find", e => e.kind === "missing"],
          ["Everything else", e => e.kind !== "garment" && e.kind !== "missing"],
        ];
        const dates = t => {
          if (!t.startDate) return "";
          const f = s => new Date(s + "T00:00:00").toLocaleDateString("en-US", { day: "numeric", month: "short" });
          return t.endDate && t.endDate !== t.startDate ? `${f(t.startDate)} to ${f(t.endDate)}` : f(t.startDate);
        };

        function render() {
          const entries = trip.entries || [];
          const packed = entries.filter(e => e.packed).length, total = entries.length;
          const children = [
            h("div", { class: "head" },
              h("div", {}, h("h1", {}, trip.name || "Packing list"),
                h("p", { class: "meta" }, [trip.destination, dates(trip)].filter(Boolean).join(" · "))),
              h("p", { class: "meta", id: "count" }, `${packed} of ${total} packed`)),
            h("div", { class: "progress", role: "progressbar", "aria-labelledby": "count", "aria-valuemin": "0", "aria-valuemax": String(total), "aria-valuenow": String(packed) },
              h("span", { style: `width:${total ? Math.round(packed / total * 100) : 0}%` })),
          ];
          if (!total) children.push(h("p", { class: "empty" }, "Nothing on the list yet. Ask in the chat to plan what to pack."));
          for (const [name, test] of groups) {
            const list = entries.filter(test);
            if (!list.length) continue;
            children.push(h("p", { class: "section" }, name));
            children.push(h("ul", {}, list.map(e => h("li", { class: e.packed ? "packed" : "" },
              h("label", { class: "item" },
                h("input", { type: "checkbox", checked: !!e.packed, disabled: saving.has(e.id), onchange: ev => toggle(e, ev.target.checked) }),
                h("span", { class: "label" }, e.label || "Item"),
                e.kind === "missing" ? h("span", { class: "note missing" }, "Not in wardrobe") : e.day ? h("span", { class: "note" }, `Day ${e.day}`) : null)))));
          }
          children.push(h("p", { class: "status " + tone, role: "status" }, message));
          children.push(openLink(trip.url));
          root.replaceChildren(...children);
        }

        async function toggle(entry, packed) {
          saving.add(entry.id); entry.packed = packed; message = ""; tone = ""; render();
          const r = await app.call("set_trip_item", { id: trip.id, entry_id: entry.id, packed });
          saving.delete(entry.id);
          if (r.ok) {
            const fresh = (r.data?.entries || []).find(e => e.id === entry.id);
            if (fresh) entry.packed = !!fresh.packed;
            if (r.data?.version != null) trip.version = r.data.version;
          } else {
            entry.packed = !packed; message = r.text || "Couldn't save that. Try again."; tone = "error";
          }
          render();
        }
        """);
}
