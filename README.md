# Cloakroom

A private wardrobe app for a small household. Each person gets their own closet: garments and photos, outfits and wear history, trips, sizes and style preferences. Nobody can see anyone else's records unless they share a specific outfit or packing list.

Everything you can do in the app you can also do from ChatGPT through a private MCP server, and switch between the two halfway through.

## What it does

- **Today.** One outfit for the day, with the season, high and low, picked for your city's forecast (or a stated seasonal assumption), the occasion and what you've liked before. Each piece says why it's there. Actionable things, like photos to review or a trip to pack for, sit under "Up next". During a trip it dresses you for the place you're in that day.
- **Wardrobe.** Add photos from a phone or desktop. A background worker proposes labels and a framed catalogue draft. You approve, revise, keep the original or discard, one revision at a time. Or paste product links and skip the photos. Purchase evidence and "which one is yours?" questions live on the garment page.
- **Shop photos.** Each garment can use the real product photos from the shop's listing, which are preferred over your own once the listing is confirmed. Your photo is kept and you can switch back.
- **Outfits.** A designer with slots, locking and swapping. Under each look it shows similar pieces you own, side by side, with a one-tap swap, and related saved looks plus looks that are one swap away. There are saved looks, wear logging with ratings, ideas by category (work, date, dinner party, errands, winter day and more), pairings you haven't worn together yet, and gaps that block outfits you actually want. A look can carry several accessories: one watch, belt, tie, hat or pair of sunglasses, up to three necklaces, bracelets or rings, and six in all. Swapping one leaves the others alone.
- **See it on me.** Upload a portrait and pick up to six pieces. A look board puts your photo beside the pieces with no AI involved. A try-on preview is available once an image provider is configured and you've allowed AI processing. Deleting a portrait deletes its previews.
- **Colours.** What you reach for most, from what you own and wear. Sample your skin and hair from a daylight photo, on your device, to get an undertone, depth and contrast with a palette that suits you. Suggestions lean towards colours you like and leave out ones you avoid.
- **Activities.** Hiking, climbing, running, gym, swimming, skiing, cycling, yoga and tennis each have a kit. Suggestions use pieces made for the activity and list what you don't own yet.
- **Trips.** The planner asks where you're going and how many days in each place, then what you're doing in each one. Every day shows its place, high, low and chance of rain, from the forecast, or labelled as typical weather ("Typical for late June") if it's more than about two weeks out. You get a look for each day and event, a pack list, specialty clothes to buy or borrow, and a checklist. Pinned pieces, your additions and packed items survive a refresh. Save a trip's list as a reusable packing list, like "Beach weekend", and add it to the next trip without doubling up what's already there.
- **Sizes.** Mark how a piece fits (fits well, too small, too big). Pieces that fit well, with a size, become verified sizes. Add sizes you know for things you don't own and optional measurements. When you're buying something new, "Check my size" suggests a size for that brand and kind of piece, says how confident it is, and shows the evidence.
- **Stylist.** A conversation that answers with real wardrobe items: looks, comparisons, ratings, colours, gaps, size advice and trip planning. Preferences are only saved when you say so.

## Layout

Every app is a .NET [file-based app](https://learn.microsoft.com/dotnet/core/sdk/file-based-apps), with no `.csproj` files.

| Path | What it is |
| --- | --- |
| `apphost.cs` | Aspire AppHost: SQL Server, Azurite blobs and queues, api, worker and web |
| `src/api/` | API, auth, ownership checks and the MCP server (`features/Mcp.cs`) |
| `src/worker/` | Photo processing jobs |
| `src/shared/` | Data model, service defaults |
| `src/web/` | Static front end in `wwwroot`, and a proxy that forwards `/api`, `/mcp` and OAuth routes to the API |
| `tests/Cloakroom.Tests/` | Unit tests for styling, similarity, weather, trip planning and sizing |
| `tests/web/` | Front-end tests for the colour analysis (`node --test`) |
| `tests/smoke.py` | End-to-end checks against a running app |

## Run

Requires the .NET 11 SDK, Docker or Podman and the [Aspire CLI](https://aspire.dev/get-started/install-cli/).

```bash
aspire start
```

Aspire asks for two parameters the first time:

- `admin-invite-code`: the code the first account signs up with. That account becomes the household admin and can invite everyone else from Settings.
- `admin-email`: the admin's email.

Open the `web` endpoint from the dashboard and sign up with the code.

### Tests

```bash
dotnet test --project tests/Cloakroom.Tests
node --test tests/web/
```

`global.json` opts `dotnet test` into Microsoft.Testing.Platform. The AppHost is file-based, so Aspire's `DistributedApplicationTestingBuilder` can't load it; end-to-end coverage comes from the smoke test.

### Smoke test

With the app running locally:

```bash
python3 tests/smoke.py <web-url> <admin-invite-code> <admin-email>
```

It creates real accounts, so it refuses any URL that isn't localhost unless you pass `--allow-remote`. Don't point it at a deployed app you care about. Every password it uses is random and never printed. If you want to run it again with the same admin, set `CLOAKROOM_SMOKE_PASSWORD` before the first run and keep it set.

It covers account isolation, duplicate uploads, stale approvals, outfits, similar pieces, related looks, ideas, portraits and look boards, multi-place trips with activities, sizing and MCP calls.

## Deploy

The AppHost publishes to Azure Container Apps. Nothing in this repo provisions anything on its own.

```bash
aspire publish -o ./publish   # writes Bicep you can review
aspire deploy                 # provisions and deploys, asks for subscription and region
```

`admin-invite-code` is a secret parameter and ends up as a Container Apps secret. CI (`.github/workflows/ci.yml`) runs the unit and web tests, Release builds, `aspire publish` and the container image builds on every push.

Optional parameters turn on AI features. Each one is wired only when it has a value:

| Parameter | Secret | Goes to | What it does |
| --- | --- | --- | --- |
| `ai-endpoint`, `ai-model` | no | api | OpenAI-compatible chat endpoint for the stylist |
| `ai-key` | yes | api | Key for that endpoint |
| `image-endpoint`, `image-model` | no | api, worker | OpenAI-compatible image endpoint for try-on previews |
| `image-key` | yes | api, worker | Key for that endpoint |
| `webiq-key` | yes | api, worker | Microsoft Web IQ Web Search, only when someone picks "Search the web for it" (see [Shop photos and orders](#shop-photos-and-orders)) |

Set them like any Aspire parameter: `aspire secret set Parameters:ai-key <value>` locally, or an environment variable in CI or before `aspire deploy`. Shells don't allow hyphens in variable names, so write the hyphen as an underscore: `Parameters__ai_key`, `Parameters__admin_invite_code`. The same goes for `image-*`, `webiq-key` and `admin-email`.

## Connect ChatGPT

Settings → ChatGPT shows the MCP URL (`<your-url>/mcp`). Each person connects with their own account through OAuth, so ChatGPT only ever sees that person's wardrobe. Settings lists connections and lets you revoke them. The server instructions in `Mcp.cs` tell the model how to handle intake, shop photos, order imports, purchase questions, photo approval, trips and sizing.

## Shop photos and orders

Cloakroom looks for each garment's product listing from what it already knows: a product link, the brand or the retailer. It reads the page's product data and photos, and falls back to archive.org when the page is gone. It tries free sources first, in this order: the product link, the retailer's own site search, then archive.org. When those find nothing, it asks "Do you have the product link, an order email, or a tag photo?".

Web search is a paid last resort and only runs when someone picks "Search the web for it" in that question (or asks ChatGPT to have Cloakroom search). It uses Microsoft Web IQ Web Search through the optional `webiq-key` parameter. That costs $7 per 1,000 calls, so the option doesn't appear without a key, and it's capped at 200 calls a month by default (`Cloakroom:WebIq:MonthlyLimit`).

Candidates are never applied on their own. One likely match asks "Is this the one you have?" and several ask "Which one is yours?".

On the garment page, "Shop photos" shows what it found. Pick a photo and "Use this photo", switch back with "Use my photo", paste a product link, or "Find it again" (free sources only). The Add garment dialog has "From a link" for adding pieces straight from product pages, up to 10 at a time.

From ChatGPT you can add things from a shop or an old order, for example "add my Quince order from last spring". ChatGPT searches your connected email, lists what it found and asks before adding anything. It only sends item details (name, link, size, colour, price), never addresses, payment details or whole emails. When an item has no link, ChatGPT finds the product page with its own web search, which costs Cloakroom nothing. Pieces you already have aren't added twice.

## AI and limits

- No AI provider is configured by default. Suggestions, ratings and size advice are rule-based and work offline. The AI parameters above let the stylist use a model, and only for people who allowed AI processing in Settings.
- Cloakroom doesn't read email itself. Order imports go through ChatGPT's own email connector, with your OK. Otherwise purchase evidence comes from receipts, screenshots, links and tag photos you add.
- Try-on previews need an image provider. Without one you still get look boards.
- Image processing uses SkiaSharp, which is MIT licensed, so there's no license key. The worker only decodes JPEG, PNG, WebP and the first frame of a GIF, and refuses photos over 50 megapixels.
- Forecasts come from Open-Meteo and reach about 16 days.
- The schema is created on startup with idempotent upgrades, not EF migrations.
