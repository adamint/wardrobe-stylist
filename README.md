# Cloakroom

A private wardrobe app for a small household. Each person gets their own closet: garments and photos, outfits and wear history, trips, sizes and style preferences. Nobody can see anyone else's records unless they share a specific outfit or packing list.

Everything you can do in the app you can also do from ChatGPT through a private MCP server, and switch between the two halfway through.

## What it does

- **Today.** One outfit for the day, picked for your city's forecast (or a stated seasonal assumption), the occasion and what you've liked before. Each piece says why it's there. Actionable things, like photos to review or a trip to pack for, sit under "Up next". During a trip it dresses you for the place you're in that day.
- **Wardrobe.** Add photos from a phone or desktop. A background worker proposes labels and a framed catalogue draft. You approve, revise, keep the original or discard, one revision at a time. Purchase evidence and "which one is yours?" questions live on the garment page.
- **Outfits.** A designer with slots, locking and swapping, saved looks, wear logging, pairings you haven't worn together yet, and gaps that block outfits you actually want.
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

### Smoke test

With the app running:

```bash
python3 tests/smoke.py <web-url> <admin-invite-code> <admin-email>
```

It covers account isolation, duplicate uploads, stale approvals, outfits, multi-place trips with activities, sizing and an MCP call.

## Connect ChatGPT

Settings → ChatGPT shows the MCP URL (`<your-url>/mcp`). Each person connects with their own account through OAuth, so ChatGPT only ever sees that person's wardrobe. Settings lists connections and lets you revoke them. The server instructions in `Mcp.cs` tell the model how to handle intake, purchase questions, photo approval, trips and sizing.

## AI and limits

- No AI provider is configured by default. Suggestions, ratings and size advice are rule-based and work offline. Set `Cloakroom:Ai:Endpoint`, `Cloakroom:Ai:Key` and `Cloakroom:Ai:Model` to let the stylist use a model, and only for people who allowed AI processing in Settings.
- There's no email purchase connector yet. Purchase evidence comes from receipts, screenshots, links and tag photos you add.
- The try-on visualizer is off until an image provider passes a fidelity check.
- Forecasts come from Open-Meteo and reach about 16 days.
- The schema is created on startup with idempotent upgrades, not EF migrations.
