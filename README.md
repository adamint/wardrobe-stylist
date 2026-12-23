# Cloakroom

A private wardrobe app for a small household. Each person gets their own closet: garments and photos, outfits and wear history, trips, sizes and style preferences. Nobody can see anyone else's records unless they share a specific outfit or packing list.

Everything you can do in the app you can also do from ChatGPT through a private MCP server, and switch between the two halfway through.

## What it does

- **Today.** One outfit for the day, with the season, high and low, picked for your city's forecast (or a stated seasonal assumption), the occasion and what you've liked before. Each piece says why it's there. Actionable things, like photos to review or a trip to pack for, sit under "Up next". During a trip it dresses you for the place you're in that day.
- **Wardrobe.** Add photos from a phone or desktop. A background worker proposes labels and a framed catalogue draft. You approve, revise, keep the original or discard, one revision at a time. Purchase evidence and "which one is yours?" questions live on the garment page.
- **Outfits.** A designer with slots, locking and swapping. Under each look it shows similar pieces you own, side by side, with a one-tap swap, and related saved looks plus looks that are one swap away. There are saved looks, wear logging with ratings, ideas by category (work, date, dinner party, errands, winter day and more), pairings you haven't worn together yet, and gaps that block outfits you actually want.
- **See it on me.** Upload a portrait and pick up to six pieces. A look board puts your photo beside the pieces with no AI involved. A try-on preview is available once an image provider is configured and you've allowed AI processing. Deleting a portrait deletes its previews.
- **Colours.** What you reach for most, from what you own and wear. Sample your skin and hair from a daylight photo, on your device, to get an undertone, depth and contrast with a palette that suits you. Suggestions lean towards colours you like and leave out ones you avoid.
- **Activities.** Hiking, running, gym, swimming, skiing, cycling, yoga and tennis each have a kit. Suggestions use pieces made for the activity and list what you don't own yet.
- **Trips.** The planner asks where you're going and how many days in each place, then what you're doing in each one. Every place gets its own forecast, or typical weather if it's more than about two weeks out. You get a look for each day and event, a pack list, specialty clothes to buy or borrow, and a checklist. Pinned pieces, your additions and packed items survive a refresh.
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

Requires the .NET 10 SDK, Docker and the [Aspire CLI](https://aspire.dev/get-started/install-cli/).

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

Set them like any Aspire parameter, for example `aspire secret set Parameters:ai-key <value>` or `Parameters__ai_key` in CI.

## Connect ChatGPT

Settings → ChatGPT shows the MCP URL (`<your-url>/mcp`). Each person connects with their own account through OAuth, so ChatGPT only ever sees that person's wardrobe. Settings lists connections and lets you revoke them. The server instructions in `Mcp.cs` tell the model how to handle intake, purchase questions, photo approval, trips and sizing.

## AI and limits

- No AI provider is configured by default. Suggestions, ratings and size advice are rule-based and work offline. The AI parameters above let the stylist use a model, and only for people who allowed AI processing in Settings.
- There's no email purchase connector yet. Purchase evidence comes from receipts, screenshots, links and tag photos you add.
- Try-on previews need an image provider. Without one you still get look boards.
- Image processing uses ImageSharp 3.1.12 under the Six Labors Split License, which is free for open source and for organisations under $1M in revenue. ImageSharp 4 needs a license key to build in Release.
- Forecasts come from Open-Meteo and reach about 16 days.
- The schema is created on startup with idempotent upgrades, not EF migrations.
