# Cloakroom

A private wardrobe app for a small household. Each person gets their own closet: garments and photos, outfits and wear history, trips, sizes and style preferences. Nobody can see anyone else's records unless they share a specific outfit or packing list.

Everything you can do in the app you can also do from ChatGPT through a private MCP server, and switch between the two halfway through.

## What it does

- **Today.** One outfit for the day, with the season, high and low, picked for your city's forecast (or a stated seasonal assumption), the occasion and what you've liked before. Each piece says why it's there. Actionable things, like photos to review or a trip to pack for, sit under "Up next". During a trip it dresses you for the place you're in that day.
- **Wardrobe.** Add photos from a phone or desktop. A background worker proposes labels and a framed catalog draft. You approve, revise, keep the original or discard, one revision at a time. Or paste product links and skip the photos. Purchase evidence, receipts and "which one is yours?" questions live on the garment page.
- **Shop photos.** Each garment can use the real product photos from the shop's listing, which are preferred over your own once the listing is confirmed. Your photo is kept and you can switch back.
- **Outfits.** A designer with slots, locking and swapping. Under each look it shows similar pieces you own, side by side, with a one-tap swap, and related saved looks plus looks that are one swap away. There are saved looks, wear logging with ratings, ideas by category (work, date, dinner party, errands, winter day and more), pairings you haven't worn together yet, and gaps that block outfits you actually want. A look can carry several accessories: one watch, belt, tie, hat or pair of sunglasses, up to three necklaces, bracelets or rings, and six in all. Swapping one leaves the others alone.
- **See it on me.** Upload a portrait and pick up to six pieces. A look board puts your photo beside the pieces with no AI involved. A try-on preview is available once an image provider is configured, unless you've turned off AI in Settings. Deleting a portrait hides its previews too.
- **Recently deleted.** Deleting a garment or portrait moves it to Wardrobe → Recently deleted for 30 days, hidden everywhere else (search, styling, trips, sizes, exports, shares and the MCP tools). Restore brings it back with its photos, labels and evidence, and Delete now removes it for good. While it's deleted, outfits, trips and wear history leave it out, and a restore puts it back in its old place. Only the purge or Delete now takes it out of them for good. Older items are purged, rows and blobs, at most once a day when the api is already handling a signed-in request, so it never runs on its own.
- **Colors.** What you reach for most, from what you own and wear. Sample your skin and hair from a daylight photo, on your device, to get an undertone, depth and contrast with a palette that suits you. Suggestions lean toward colors you like and leave out ones you avoid.
- **Activities.** Hiking, climbing, running, gym, swimming, skiing, cycling, yoga and tennis each have a kit. Suggestions use pieces made for the activity and list what you don't own yet.
- **Trips.** The planner asks where you're going and how many days in each place, then what you're doing in each one. Every day shows its place, high, low and chance of rain, from the forecast, or labeled as typical weather ("Typical for late June") if it's more than about two weeks out. You get a look for each day and event, a pack list, specialty clothes to buy or borrow, and a checklist. Pinned pieces, your additions and packed items survive a refresh. Save a trip's list as a reusable packing list, like "Beach weekend", and add it to the next trip without doubling up what's already there.
- **Sizes.** Mark how a piece fits (fits well, too small, too big). Pieces that fit well, with a size, become verified sizes. Add sizes you know for things you don't own and optional measurements. When you're buying something new, "Check my size" suggests a size for that brand and kind of piece, says how confident it is, and shows the evidence.
- **Stylist.** A conversation that answers with real wardrobe items: looks, comparisons, ratings, colors, gaps, size advice and trip planning. Preferences are only saved when you say so.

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
| `tests/web/` | Front-end tests for the color analysis (`node --test`) |
| `tests/smoke.py` | End-to-end checks against a running app |
| `docs/chatgpt/` | ChatGPT app: connect guide, plugin manifest, skill and icon |

Cloakroom is written in American English: color, gray, catalog, pants, sneakers, sweater, jewelry and fall. Dates use en-US formats and temperatures show in °F (they're stored in °C). Write new copy, categories, prompts and tests the same way.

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

It writes to real accounts, so it refuses any URL that isn't localhost unless you pass `--allow-remote`. Don't point it at a deployed app you care about. Every password it uses is random and never printed. If you want to run it again with the same admin, set `CLOAKROOM_SMOKE_PASSWORD` before the first run and keep it set.

It removes everything it makes when it finishes, whether the checks pass or not: garments, outfits and wear logs, trips, the stylist thread and its personal token. Accounts can't be deleted, so the second person is always `smoke-household@example.com`. The first run invites it, later runs restore it and give it a new password, and every run revokes it at the end.

Older versions of the test left records behind. To remove them from the admin's account, and revoke the throwaway `parent-…@example.com` accounts they made:

```bash
CLOAKROOM_SMOKE_PASSWORD=<admin password> python3 tests/smoke.py --cleanup <web-url> <admin-email>
```

It only removes records it can tie to the test (its own photos, order names and trips), never anything in `tests/.seed_demo_state.json` or marked as demo seed data, and it prints each one.

It covers account isolation, duplicate uploads, stale approvals, outfits, similar pieces, related looks, ideas, portraits and look boards, multi-place trips with activities, sizing and MCP calls.

## Deploy

The AppHost publishes to Azure Container Apps. Nothing in this repo provisions anything on its own.

```bash
aspire publish -o ./publish   # writes Bicep you can review
aspire deploy                 # provisions and deploys, asks for subscription and region
```

Deployments use `westus3`, with everything in one region. To deploy without prompts, pin the subscription, region and resource group with environment variables, for example in a `deploy-env.sh` you source and keep out of the repo:

```bash
export Azure__SubscriptionId=<subscription id>
export Azure__Location=westus3
export Azure__ResourceGroup=<resource group>
aspire deploy --non-interactive
```

Aspire caches deployment state for each AppHost in `~/.aspire/deployments`, and that cached state wins over a changed `Azure__Location`. To move to another region, delete the AppHost's folder there first.

`admin-invite-code` is a secret parameter and ends up as a Container Apps secret. CI (`.github/workflows/ci.yml`) runs the unit and web tests, Release builds, `aspire publish` and the container image builds on every push.

Photos purged from Recently deleted stay recoverable in Blob Storage for another 7 days, as a last resort.

The database is Azure SQL Basic (5 DTUs, 2 GB), about $5 a month. It's always on, so nobody waits for it to resume the way they would with the free serverless offer, which pauses after an hour idle and takes most of a minute to come back. One api replica also stays running, about $12 a month idle. web and the worker scale to zero.

Optional parameters turn on AI features and password reset emails. Each one is wired only when it has a value:

| Parameter | Secret | Goes to | What it does |
| --- | --- | --- | --- |
| `ai-endpoint`, `ai-model` | no | api, worker | OpenAI-compatible chat endpoint (with vision) for the stylist and for labeling new pieces, including reading the size off a tag photo |
| `ai-key` | yes | api, worker | Key for that endpoint |
| `image-endpoint`, `image-model` | no | api, worker | OpenAI-compatible image endpoint for try-on previews |
| `image-key` | yes | api, worker | Key for that endpoint |
| `webiq-key` | yes | api, worker | Microsoft Web IQ Web Search, only when someone picks "Search the web for it" (see [Shop photos and orders](#shop-photos-and-orders)) |
| `email-enabled` | no | api, worker | Set to `true` to send "Forgot password?" emails, packing reminders and weekly digests through Azure Communication Services (see [Accounts and passwords](#accounts-and-passwords) and [Reminders](#reminders)) |
| `email-domain` | no | api, worker | Send email from `no-reply@<domain>` instead of the Azure-managed address. The domain needs DNS records first (see [Custom domain](#custom-domain)) |
| `public-origin` | no | api, worker, web | The address people use, like `https://cloakroom.example.com`. Links in emails, shares and OAuth metadata use it, and web sends pages opened on its Container Apps address there (see [Custom domain](#custom-domain)) |

Set them like any Aspire parameter: `aspire secret set Parameters:ai-key <value>` locally, or an environment variable in CI or before `aspire deploy`. Shells don't allow hyphens in variable names, so write the hyphen as an underscore: `Parameters__ai_key`, `Parameters__admin_invite_code`. The same goes for `image-*`, `webiq-key`, `email-*`, `public-origin` and `admin-email`.

## Accounts and passwords

Everyone in the household has their own account. The admin invites people from Settings → Household, and each invite works once.

If someone forgets their password, there are two ways back in:

- **A reset link from the admin.** Always available. In Settings → Household, the admin picks "Reset link" next to that person and sends them the link however they like. It works once and expires in 24 hours. Making a new one cancels the old one, and the admin can't make one for an account whose access is revoked.
- **"Forgot password?" on the sign-in page.** Only shown when email is set up. The person enters their address and gets a link that works once and expires in an hour. The page says the same thing whether or not there's an account for that address. Each address gets at most one email every 5 minutes and 5 a day, and each IP address can ask 5 times every 15 minutes.

Choosing a new password signs that person out everywhere, ChatGPT included, and signs them in on the device they used. Only a hash of each link is stored.

Email is off unless you deploy with `email-enabled` set to `true`. That provisions Azure Communication Services with a free Azure-managed sender domain, so emails come from `DoNotReply@<guid>.azurecomm.net`. There's no monthly charge, only about $0.00025 an email. api sends with its managed identity, not a key. It gets a custom role with just the actions it needs to send, scoped to the Communication Services resource. Making a custom role means whoever runs `aspire deploy` needs Owner or User Access Administrator on the resource group, which is also true for the other role assignments the deployment makes. Azure-managed domains have low sending limits, which is plenty for a household.

```bash
Parameters__email_enabled=true aspire deploy
```

To send from your own domain, set `email-domain` too (see [Custom domain](#custom-domain)).

Running locally with `aspire start`, nothing is sent. The AppHost tells api to write reset links to its log instead (`Cloakroom:Email:LogLinks`), so you can try "Forgot password?" and pick the link up from api's logs. Deployed apps never get that setting, so they never log links.

## Reminders

Each person can turn on email reminders in Settings → Reminders. They're off by default, and only available when email is set up.

- **Packing reminder.** A chosen number of days before a trip starts (2 unless you change it), at 08:00: what's still unpacked on the checklist, the forecast for the first few days, and a link to the trip. If the trip is added later than that, it still goes out, as long as the trip hasn't started.
- **Weekly digest.** On the day and hour you pick: pieces waiting in Review, questions to answer, a few pieces you haven't worn in 90 days, and trips in the next month. If there's nothing to say, there's no email.

Times use the time zone of the browser you saved the settings from, including clock changes. Every email has a link to Settings and a one-click link to stop that kind of email. The stop link is signed, so it works without signing in, and mail apps that offer an unsubscribe button use it too. People can also read and change their reminders from ChatGPT.

Nothing runs on a timer, so the worker can still scale to zero. When someone changes their reminders, or a trip date changes, api works out the next time anything is due and puts one message for then on the `reminders` queue, hidden until it's due (at most 7 days ahead; if nothing's due by then, that message just schedules the next one). The worker's scale rule only counts visible messages, so it wakes when the message appears, sends what's due and schedules the next one. Each email is recorded before it's sent, so a message delivered twice never sends the same reminder twice, and a failed send is retried an hour later. A week with reminders on costs at most a few minutes of worker time.

Locally the worker writes reminder emails to its log, like reset links.

## Custom domain

The live app is at https://cloakroom.adamratzman.com. A Cloudflare Worker (`deploy/cloudflare`) answers on that name. Cloudflare serves the web app's static files from its edge, so the page shows up straight away even when web is scaled to zero. Requests for `/api`, `/mcp`, `/oauth` and `/.well-known` run the Worker, which passes them straight to the api's Container Apps address (api keeps one replica running). Pages run it too, to get a fresh CSP nonce that Cloudflare copies onto the bot-check script it adds to each page, and they're never cached. It's on Cloudflare's free plan: scripts, styles, fonts and icons don't count against the Worker's 100,000 requests a day, only pages and api calls do. The free plan also caps a request body at 100 MB, so an import file over 100 MB, or six very large photos in one upload, gets turned away before it reaches the api.

To set it up for another domain on Cloudflare:

1. Make a Cloudflare API token for the zone with Zone Read, DNS Edit, Workers Routes Edit and account Workers Scripts Edit. Keep it outside the repo. Change the name in `deploy/cloudflare/wrangler.jsonc` (`routes`) and `account_id`.
2. Deploy with `public-origin` and `cloudflare-api-token` set, for example `Parameters__public_origin=https://cloakroom.example.com` and `Parameters__cloudflare_api_token=<token>`. Once api has its Container Apps address, `aspire deploy` copies `src/web/wwwroot` and publishes the Worker with `wrangler` (step `deploy-cloudflare-worker`), so every deploy also ships the latest web files. Without the token, deploys leave the Worker alone.

   The name is a Workers custom domain, so Cloudflare adds its DNS record and certificate. `deploy/cloudflare/_headers` sets the same security headers and caching as web. Pages, scripts and styles revalidate on every load, fonts and icons keep for a day.

Opening the Container Apps address of web sends you to the public origin, except for the api paths, so anything still connected there keeps working. Behind the Worker, api takes the visitor's address from `X-Forwarded-For` when the nearest hop is a Cloudflare address (`src/shared/Cloudflare.cs`), so rate limits count people, not Cloudflare data centers. ChatGPT connections made with the old address need reconnecting with the new MCP URL.

Email from the same name, one time:

1. Add the domain to the Email Communication Service:

   ```bash
   az communication email domain create -g <resource group> --email-service-name <email service> -n cloakroom.example.com --location global --domain-management CustomerManaged --user-engmnt-tracking Disabled
   az communication email domain show -g <resource group> --email-service-name <email service> -n cloakroom.example.com --query verificationRecords
   ```

2. Add the records it lists in Cloudflare, all DNS only: the `ms-domain-verification` TXT and the SPF TXT on the name, and the two DKIM CNAMEs. They sit fine beside the Worker's record.
3. Verify each one: `az communication email domain initiate-verification ... --verification-type Domain` (then `SPF`, `DKIM`, `DKIM2`), and wait for `show` to say `Verified`.
4. Deploy with `Parameters__email_domain=cloakroom.example.com`. The deployment adds the `no-reply` sender (display name "Cloakroom"), links the domain to Communication Services and switches api and the worker to `no-reply@cloakroom.example.com`.

## Connect ChatGPT

Settings → ChatGPT shows the MCP URL (`<your-url>/mcp`). Each person connects with their own account through OAuth, so ChatGPT only ever sees that person's wardrobe. Settings lists connections and lets you revoke them. The server instructions in `Mcp.cs` tell the model how to handle intake, shop photos, order imports, purchase questions, photo approval, trips and sizing.

To connect, on ChatGPT on the web:

1. Go to [chatgpt.com/plugins](https://chatgpt.com/plugins), select **+**, then **Add custom MCP server**.
2. Name it `Cloakroom`, paste the MCP URL and choose **OAuth**.
3. Select **I understand and want to continue**, then **Create as a plugin**, and install it from your personal plugins.
4. In a chat, type `@`, pick **Cloakroom** and sign in to Cloakroom when asked.

[docs/chatgpt](docs/chatgpt/README.md) has the full guide, the plugin manifest, the skill ChatGPT follows (also sent as the server instructions) and how the photo review, garment card and packing list widgets work.

## Shop photos and orders

Cloakroom looks for each garment's product listing from what it already knows: a product link, the brand or the retailer. It reads the page's product data and photos, and falls back to archive.org when the page is gone. It tries free sources first, in this order: the product link, the retailer's own site search, then archive.org. When those find nothing, it asks "Do you have the product link, an order email, or a tag photo?".

Web search is a paid last resort and only runs when someone picks "Search the web for it" in that question (or asks ChatGPT to have Cloakroom search). It uses Microsoft Web IQ Web Search through the optional `webiq-key` parameter. That costs $7 per 1,000 calls, so the option doesn't appear without a key, and it's capped at 200 calls a month by default (`Cloakroom:WebIq:MonthlyLimit`).

Candidates are never applied on their own. One likely match asks "Is this the one you have?" and several ask "Which one is yours?".

On the garment page, "Shop photos" shows what it found. Pick a photo and "Use this photo", switch back with "Use my photo", paste a product link, or "Find it again" (free sources only). The Add garment dialog has "From a link" for adding pieces straight from product pages, up to 10 at a time.

From ChatGPT you can add things from a shop or an old order, for example "add my Quince order from last spring". ChatGPT searches your connected email, lists what it found and asks before adding anything. It only sends item details (name, link, size, color, price), never addresses, payment details or whole emails. When an item has no link, ChatGPT finds the product page with its own web search, which costs Cloakroom nothing. Pieces you already have aren't added twice.

## Catalog photos

Each garment gets a catalog photo: the item alone, flat or as a pair, on the same off-white background with a soft shadow and even margins. It's a draft. You approve it, ask for another or keep your photo, one revision at a time, and an approved photo is never replaced.

- **References.** Your photos and, when the listing is confirmed, the shop's photos are ranked: product alone on a plain background first, then on a model, then lifestyle and close-ups. A shop photo only counts next to yours when it's the same colorway, and a page's photos of other colors are left out when the page names its colorways. One cheap vision call sorts them; without AI, simple rules do.
- **Shop photo or a new one.** A sharp product-only shop photo of your colorway is used as is, recentered on the catalog background. Otherwise the image model makes one from the best references, with rules for the category (shirts buttoned, ties rolled, shoes as a pair, glasses at a slight angle). Your photo outranks the label on length, kind and color, so a mislabeled piece isn't redrawn as something else.
- **Color.** The model's color isn't trusted. The garment's color is measured in Lab against the official photo of your colorway, or else against your photo with the light's cast taken out using a white print or tag in the frame. The generated photo is shifted to match, garment only, with caps so heather and texture stay. When the true color is unclear (no white in the frame), the shift is half as strong and isn't checked.
- **Checks.** A vision check compares each result with the references (official photos are the authority on color, logo placement, pockets, drawcords and shape) and looks for wrong orientation, leftover background, clipped edges, extra objects and invented or missing details. Built-in checks measure the background, margins and the color difference left after the shift. A failed attempt is retried with the reasons, up to 3 tries. When none passes, the result is the shop's clean photo if there is one, otherwise "Couldn't make a catalog photo". Background removal alone never counts as a catalog photo: without an image model, or over the AI cap, a plain cleanup is offered, labeled "Background cleanup only", and only when the piece clearly stands out from its background.
- **Kept separately.** Your uploads, shop photos and each catalog version are stored separately and never overwritten. The garment page says what each version was made from.
- **Redo.** "Redo catalog photos" in Wardrobe → Review, or "Redo catalog photo" on a garment, queues new drafts (up to 40 at a time). It needs the image model. From ChatGPT, `redo_catalog_photos` does the same. Each garment costs about $0.02 to $0.05 in AI calls and counts toward the monthly AI cap; over the cap, nothing is queued.

## Receipts

Cloakroom doesn't connect to anyone's email. To pin down exactly which item a piece is, use "Add a receipt" on the garment page: drop in an `.eml` file, a PDF or a screenshot (needs AI), or paste the order text. A pasted product link goes through the usual link check instead.

- **What's kept.** Only the order lines that might be the piece: item name, brand, style code, color, size, price, order date, a product link that's really in the receipt, and a short reason. Never the whole receipt, addresses or payment details, and the upload is deleted once it's been read. With AI configured and allowed, the model reads the receipt, after names in greetings, street addresses, email addresses, card numbers and postcodes are removed; otherwise built-in rules do.
- **Choosing.** Order lines join the "Which one is yours?" question with any product links. "This is mine" confirms one and fills the size, color and style code from the order, without overwriting anything you confirmed yourself.
- **From ChatGPT.** ChatGPT's own email search can attach a product link or a short note to a piece with `add_purchase_evidence`.

## AI and limits

- No AI provider is configured by default. Suggestions, ratings and size advice are rule-based and work offline. The AI parameters above let the stylist use a model, and let intake read a new piece's photos and the details you give (brand, color, fabric, and the size from a tag photo). AI is on for everyone by default; each person can turn it off in Settings. Without AI, intake still takes a product link from your details, reads a size like "size M" or "UK 10", and asks for the size in Review when it's missing.
- Cloakroom never connects to your email. It only reads receipts you add to a garment yourself (see [Receipts](#receipts)). Order imports from ChatGPT go through its own email connector, with your OK.
- Try-on previews need an image provider. Without one you still get look boards.
- Image processing uses SkiaSharp, which is MIT licensed, so there's no license key. The worker only decodes JPEG, PNG, WebP and the first frame of a GIF, and refuses photos over 50 megapixels.
- Forecasts come from Open-Meteo and reach about 16 days.
- The schema is created on startup with idempotent upgrades, not EF migrations.
