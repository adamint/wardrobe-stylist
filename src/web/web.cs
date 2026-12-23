#:sdk Microsoft.NET.Sdk.Web

var builder = WebApplication.CreateBuilder(args);

var apiUrl = builder.Configuration["services:api:http:0"]
    ?? throw new InvalidOperationException("The 'api' service reference is missing. Run this app through the Aspire AppHost.");
builder.Services.AddHttpClient("api", client => client.BaseAddress = new Uri(apiUrl));

var app = builder.Build();

app.MapGet("/", () => Results.Content(Page.Html, "text/html"));

// Forward /api/* to the API service so the browser only talks to this origin.
app.Map("/api/{**path}", async (HttpContext context, IHttpClientFactory factory, string? path) =>
{
    var client = factory.CreateClient("api");
    using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), $"/{path}{context.Request.QueryString}");
    if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
    {
        request.Content = new StreamContent(context.Request.Body);
        if (context.Request.ContentType is { } contentType)
        {
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
    }

    using var response = await client.SendAsync(request, context.RequestAborted);
    context.Response.StatusCode = (int)response.StatusCode;
    context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
    await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
});

app.Run();

static class Page
{
    public const string Html = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>Wardrobe Stylist</title>
          <style>
            body { font-family: system-ui, sans-serif; max-width: 760px; margin: 2rem auto; padding: 0 1rem; color: #222; }
            h1 { margin-bottom: .25rem; }
            section { margin-top: 2rem; }
            ul { padding-left: 1.2rem; }
            li { margin: .25rem 0; }
            form, .row { display: flex; gap: .5rem; flex-wrap: wrap; align-items: center; }
            input, select, button { font: inherit; padding: .35rem .5rem; }
            .tag { font-size: .8rem; color: #666; }
            .outfit { background: #f6f3ee; border-radius: 8px; padding: 1rem; margin-top: 1rem; }
          </style>
        </head>
        <body>
          <h1>Wardrobe Stylist</h1>
          <p>Keep track of your clothes and get an outfit for the occasion.</p>

          <section>
            <h2>Style me</h2>
            <div class="row">
              <select id="occasion">
                <option>casual</option>
                <option>work</option>
                <option>formal</option>
              </select>
              <button id="style">Suggest an outfit</button>
            </div>
            <div id="outfit"></div>
          </section>

          <section>
            <h2>Wardrobe</h2>
            <form id="add">
              <input name="name" placeholder="Item name" required>
              <select name="category">
                <option>Top</option><option>Bottom</option><option>Shoes</option>
                <option>Outerwear</option><option>Accessory</option>
              </select>
              <input name="color" placeholder="Color">
              <input name="occasions" placeholder="Occasions (comma separated)">
              <button>Add</button>
            </form>
            <ul id="items"></ul>
          </section>

          <script>
            const el = (tag, text) => Object.assign(document.createElement(tag), { textContent: text });

            async function loadItems() {
              const items = await (await fetch('/api/items')).json();
              const list = document.getElementById('items');
              list.replaceChildren(...items.map(i => {
                const li = el('li', `${i.name} (${i.color}, ${i.category}) `);
                li.append(el('span', i.occasions.join(', ')));
                li.lastChild.className = 'tag';
                const remove = el('button', 'Remove');
                remove.onclick = async () => { await fetch(`/api/items/${i.id}`, { method: 'DELETE' }); loadItems(); };
                li.append(' ', remove);
                return li;
              }));
            }

            document.getElementById('add').onsubmit = async e => {
              e.preventDefault();
              const f = new FormData(e.target);
              await fetch('/api/items', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                  name: f.get('name'),
                  category: f.get('category'),
                  color: f.get('color') || 'unknown',
                  occasions: f.get('occasions').split(',').map(s => s.trim().toLowerCase()).filter(Boolean)
                })
              });
              e.target.reset();
              loadItems();
            };

            document.getElementById('style').onclick = async () => {
              const occasion = document.getElementById('occasion').value;
              const res = await fetch(`/api/outfit?occasion=${encodeURIComponent(occasion)}`);
              const box = document.getElementById('outfit');
              box.className = 'outfit';
              if (!res.ok) { box.replaceChildren(el('p', await res.text())); return; }
              const outfit = await res.json();
              const list = el('ul');
              list.append(...outfit.pieces.map(p => el('li', `${p.category}: ${p.name}`)));
              box.replaceChildren(el('strong', `Your ${outfit.occasion} look`), list);
            };

            loadItems();
          </script>
        </body>
        </html>
        """;
}
