using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cloakroom.Api;

public static class McpSetup
{
    public const string Instructions = """
        Cloakroom is the signed-in person's private wardrobe. Every tool acts only on that person's records.
        Workflow rules:
        - Intake: when the person shares a garment photo, call add_garment_from_photo with a fresh request_id. Reuse the same request_id when retrying so you never create a duplicate garment. Pass what the person said about the piece as details in their own words (brand, where and when they bought it, size, color), and a product link they gave as product_url. Their words count as confirmed labels.
        - Several colors: each color the person owns is its own garment, even when it's the same product, link or photo. Add one per color, put the color in its name (for example "Vuori Ponto Performance Short — Light taupe heather") and pass it as color. Never merge colorways or label one with another's color. When they name a piece they own in several colors, match the color too, or ask which one.
        - Sizes: Cloakroom keeps track of every piece's size. When adding pieces, ask the person for each piece's size if it isn't known (from what they said, a tag photo or the order) and pass it as size. Pass size with add_garments_from_order whenever the order email shows it. get_garment shows sizeQuestion while a draft still needs one; record the answer with answer_size_question, including fit when they say how it fits. Never guess a size from a shop's product page: it lists every size.
        - Processing runs in the background. Check get_garment until processing finishes, then say what was filled in and ask about anything listed in unknownFields.
        - Filled in automatically: labels Cloakroom finds (from the photo, a tag, the product listing, an order or a match) apply on their own, except over fields the person set; autoFilled in get_garment lists them with what they replaced. A catalog photo that passes its checks becomes the piece's photo on its own. Don't ask the person to approve either. Mention what changed and offer undo_autofill or use_original_photo. suggestions only appear when a finding differs from a label the person set; offer accept_label_suggestions for those.
        - Fill every label you can: once a piece's product page is known (from its product link, the listing Cloakroom found, or your own web search the person agreed to), read it and call update_garment_labels once with every empty label it supports: the exact color name, pattern, fabric with its composition (for example "DreamKnit, 89% recycled polyester, 11% elastane"), style code, the product name if Cloakroom's is vague, and a specific category if Cloakroom's is generic (accessories by kind, like tie, watch or sunglasses, never just accessory). Also fill formality (athletic, casual, smart casual, business or formal), seasons (spring, summer, fall, winter) and occasions (for example casual, lounging, errands, travel, gym, work, date) from what the piece is and what the page says it's for. Don't ask about each field; tell the person what you filled in so they can correct it. Only use facts the page states for color, fabric and style code, never guesses, and never take a size from a product page. If the page has a size chart and the piece has a size, also pass measurements: the chart's row for that size, using the names in measureGuide. Leave labels the person already set alone.
        - Shop photos: a garment's photo from its real product listing is preferred over the person's own photo. Cloakroom tries free sources first: the product link, the retailer's own site search and archived pages on archive.org, using what it already knows (brand, retailer). When those find nothing it asks "Do you have the product link, an order email, or a tag photo?". get_garment shows listingStatus, listingNote and that question. When a garment has no product link, first use your own web search to find the product page, check it matches with the person, and pass it as product_url to find_product_listing; or ask the person for the link, an order email or a tag photo. Cloakroom's own web search costs money: pass allow_web_search=true only when the person explicitly asks Cloakroom to search the web for it. use_my_photo switches back to their own photo; use_listing_photo picks a shop photo.
        - Adding from a shop: when the person shares a product link, call add_garment_from_listing with a fresh request_id. If they only describe the piece, use your own web search to find the product page first, check it with them, then pass the link.
        - Adding from email: when the person asks to add things from an order email (for example "my Quince order from last spring"), search their connected email in ChatGPT, list the items you found, and get their OK before adding anything. Then call add_garments_from_order with only the item details (name, product link, image link, size, color, price) plus the retailer, order date and order number. Never pass addresses, payment details or whole emails. When an item has no product link, use your own web search to find its product page and pass it as product_url. Reuse the same request_id when retrying.
        - Purchase research: compare visible evidence first. When there are two plausible orders, call add_purchase_evidence for each, then ask the person "Which one is yours?" and record the answer with answer_garment_question. Never guess.
        - Photos: catalog photos are transparent cutouts. One that passes its checks (madeBy generated, an AI catalog photo, or shop, the shop's own photo cut out) is applied automatically, with the previous photo and the original kept in its history. A cleanup draft (background removed only) still waits: show_photo_review shows it, and only call decide_photo_revision with decision=approve after the person explicitly approves that exact revision, passing the revision_number and expected_version you showed them. decide_photo_revision with approve also brings back an earlier version. If it says a newer revision exists or the garment changed, show the current version with show_photo_review before asking again. redo_catalog_photos makes new catalog photos for pieces already in the wardrobe; only call it when the person asks, since each one uses the household's monthly AI image allowance. Each one applies itself when it passes; tell the person and offer use_original_photo if they prefer their own photo.
        - Making catalog photos in ChatGPT: only when the piece has none and Cloakroom isn't making one (catalog_photo_brief says drawNeeded=false otherwise), or the person asks for a better one. You can draw a catalog photo with your own image tool, which uses the person's ChatGPT plan instead of the household's AI allowance. Call catalog_photo_brief, draw from its prompt and references (color from the image its colorTarget names, never from the matching piece), and pass the result to submit_catalog_photo with a new request_id. Cloakroom keeps it as drawn (background removed and centered only) and applies it unless it shows a different item or extra objects. When it's turned down nothing changes: fix exactly the listed reasons and submit again, up to 3 times, then fall back to redo_catalog_photos.
        - Attached photos: when the person attaches a photo in ChatGPT, pass it as the photo parameter. Cloakroom downloads it from ChatGPT's temporary link.
        - Deleting anything needs the person's explicit confirmation in this conversation; pass confirm=true only then.
        - Sharing: share_item gives one other household member a read-only view of one outfit or packing list. Only share when the person asks, with the person they named. list_shares shows what they've shared and what's shared with them; revoke_share stops a share.
        - Every result includes url, a signed-in link that opens the same record (or the matching page) in the Cloakroom app, and id when it's about one record. Items in lists carry their own id and url. Share the url so the person can switch between ChatGPT and the app at any point.
        - Recommend only garments returned by Cloakroom tools. Don't invent pieces.
        - Styling help matters. When the person isn't sure what to wear, call today or suggest_outfits and explain each piece's reason in plain words.
        - Trips: ask where they're going and how many days in each place, then which activities in each place. Ask about activities that need specialty clothes (hiking, climbing, running, gym, swimming, skiing, cycling) and point out kit listed as missing. Days beyond the forecast range show typical weather (label, e.g. "Typical for late June"); say so rather than calling it a forecast. Saved packing lists (list_packing_lists) can be reused: offer apply_packing_list when one fits the trip, and save_packing_list with trip_id when the person wants to keep a trip's list.
        - Similar pieces: similar_garments shows the closest pieces the person owns to one garment, side by side with reasons. Use it when they're choosing between pieces or want an alternative.
        - Ideas: outfit_ideas gives one look per everyday category (casual, errands, work from home, work, date, social event, dinner party, winter day, formal). related_outfits finds saved looks sharing pieces and looks one swap away.
        - Seeing it on: visualize_outfit needs portraits the person chose to share (list_portraits, or add_portrait with their photo and its view: front, three-quarter, side, back or face). A look board shows their full-length photo closest to the view. A try-on draws them from any view (front, three-quarter, side, back or walking) using all their portraits for likeness, and their height and weight when saved; it needs an image provider and the person's permission. It's drawn once: if the person says it's off, call redraw_visualization with what's off. Say it's an AI preview and that fit and drape can differ.
        - Reminders: email reminders are off unless the person turns them on. get_reminders shows them; update_reminders changes only what the person asked for.
        - Sizing: when the person is buying something, call size_advice for that brand and kind of piece. Say how confident it is and whether the evidence comes from the same brand. Only mark a piece's fit when the person tells you how it fits.
        """;

    public static IServiceCollection AddCloakroomMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        // One try per photo, through the same private-address guard as shop pages. The fetcher sets the overall timeout.
#pragma warning disable EXTEXP0001
        services.AddHttpClient(McpPhotoFetcher.ClientName, c =>
        {
            c.Timeout = Timeout.InfiniteTimeSpan;
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Cloakroom/1.0 (+private family wardrobe)");
        }).ConfigurePrimaryHttpMessageHandler(SafeFetch.CreateHandler).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        services.AddScoped<McpPhotoFetcher>();
        services.AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation { Name = "cloakroom", Title = "Cloakroom", Version = "1.0.0" };
                o.ServerInstructions = McpApp.ServerInstructions;
            })
            .WithHttpTransport(o => o.Stateless = true)
            // The SDK hides an exception's message from the client. A ServiceException's message is written for the
            // person (a version conflict, a refused link, a missing garment), so pass it on as the tool's error.
            .WithRequestFilters(f => f.AddCallToolFilter(next => async (context, ct) =>
            {
                try { return await next(context, ct); }
                catch (ServiceException e)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = e.Message }] };
                }
            }))
            .WithTools<WardrobeTools>()
            .WithTools<ListingTools>()
            .WithTools<OutfitTools>()
            .WithTools<TripTools>()
            .WithTools<SizingTools>()
            .WithTools<LookTools>()
            .WithTools<ShareTools>()
            .WithTools<RecentlyDeletedTools>()
            .WithTools<ReminderTools>()
            .WithTools<CatalogTools>()
            .WithCloakroomApp();
        return services;
    }

    public static void MapCloakroomMcp(this WebApplication app) =>
        app.MapMcp("/mcp").RequireAuthorization(p => p.AddAuthenticationSchemes(TokenAuthHandler.Scheme).RequireAuthenticatedUser());

    public static string Json(object value) => JsonSerializer.Serialize(value, McpJson.Options);

    // Every tool result carries url (a signed-in link into the app) and, when it's about one record, id.
    // A result that isn't an object, such as a list, is wrapped as items.
    public static string Result(object? value, string url, Guid? id = null)
    {
        var node = JsonSerializer.SerializeToNode(value, McpJson.Options);
        var result = node as JsonObject ?? new JsonObject { ["items"] = node };
        if (id is { } recordId && !result.ContainsKey("id")) result["id"] = recordId;
        result["url"] = url;
        return result.ToJsonString(McpJson.Options);
    }

    // A list result: each item with an id gets its own url (its link when it already has one), and the list gets the page's url.
    public static string Items(object? value, string url, Func<Guid, string> itemUrl, Guid? id = null)
    {
        var node = JsonSerializer.SerializeToNode(value, McpJson.Options);
        if (node is JsonArray items) AddUrls(items, itemUrl);
        else if (node is JsonObject obj && obj["items"] is JsonArray nested) AddUrls(nested, itemUrl);
        return Result(node, url, id);
    }

    private static void AddUrls(JsonArray items, Func<Guid, string> itemUrl)
    {
        foreach (var item in items.OfType<JsonObject>())
        {
            if (item.ContainsKey("url")) continue;
            if (item["link"] is JsonValue link && link.GetValueKind() == JsonValueKind.String) item["url"] = link.ToString();
            else if (Guid.TryParse(item["id"]?.ToString(), out var itemId)) item["url"] = itemUrl(itemId);
        }
    }
}

internal static class McpJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

public static class BoundedRead
{
    // Reads at most max bytes, so a huge or endless body is refused without buffering it. Null means it was larger.
    public static async Task<MemoryStream?> ReadAsync(Stream source, long max, CancellationToken ct = default)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max)
            {
                await buffer.DisposeAsync();
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return buffer;
    }

    public static async Task<MemoryStream?> ReadAsync(HttpContent content, long max, CancellationToken ct = default)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        return await ReadAsync(stream, max, ct);
    }
}

// The file object ChatGPT sends for a parameter listed in the tool's openai/fileParams metadata
// (https://developers.openai.com/apps-sdk/reference, "Define file inputs"). download_url is a short-lived https link to
// the file. file_id can only be turned into a link by a widget, so the server always downloads from download_url.
public sealed record PhotoInput(
    [property: Description("Temporary download link ChatGPT provides for the attached file.")] string download_url,
    [property: Description("ChatGPT's id for the attached file.")] string file_id,
    [property: Description("The file's type, e.g. image/jpeg.")] string? mime_type = null,
    [property: Description("The file's name.")] string? file_name = null);

// Downloads a photo for an MCP tool: an attachment's download_url or a link the person gave. Only https on port 443, never
// a private or local address (checked before every request and again at connect), at most MaxUploadBytes, only image
// types, a few redirects and one overall timeout.
public sealed class McpPhotoFetcher(IHttpClientFactory http, Microsoft.Extensions.Options.IOptions<CloakroomOptions> options)
{
    public const string ClientName = "mcp-file";
    public const int MaxRedirects = 4;
    private static readonly string[] ImageTypes = [.. ImageSniffer.Allowed, "image/heic", "image/heif"];
    private static readonly string[] GenericTypes = ["application/octet-stream", "binary/octet-stream"];

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } = (host, ct) => Dns.GetHostAddressesAsync(host, ct);

    public async Task<MemoryStream> FetchAsync(string url, string? declaredType = null, CancellationToken ct = default)
    {
        if (declaredType is not null && !IsImageType(declaredType) && !IsGeneric(declaredType))
            throw new ServiceException("That file isn't a photo. Attach a JPEG, PNG, WebP or GIF.", 415);
        var max = options.Value.MaxUploadBytes;
        var tooLarge = new ServiceException($"Photos must be under {max / 1024 / 1024} MB.", 413);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var client = http.CreateClient(ClientName);
        try
        {
            var uri = await CheckAsync(url, timeout.Token);
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Accept.ParseAdd("image/*");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
                {
                    uri = await CheckAsync(new Uri(uri, next).ToString(), timeout.Token);
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw new ServiceException($"Couldn't download the photo ({(int)response.StatusCode}). The link may have expired.");
                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (mediaType is not null && !IsImageType(mediaType) && !IsGeneric(mediaType))
                    throw new ServiceException("That link isn't a photo. Attach a JPEG, PNG, WebP or GIF.", 415);
                if (response.Content.Headers.ContentLength > max) throw tooLarge;
                var body = await BoundedRead.ReadAsync(response.Content, max, timeout.Token) ?? throw tooLarge;
                // Trust the bytes, not the headers. HEIC passes here so intake can explain how to send a JPEG instead.
                var head = new byte[Math.Min(32, body.Length)];
                body.ReadExactly(head);
                body.Position = 0;
                if (ImageSniffer.Detect(head) is null)
                {
                    await body.DisposeAsync();
                    throw new ServiceException("That file isn't a photo Cloakroom can read. Attach a JPEG, PNG, WebP or GIF.", 415);
                }
                return body;
            }
            throw new ServiceException("Too many redirects downloading the photo.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("The photo took too long to download. Try again, or add it in the app.", 504);
        }
        catch (HttpRequestException)
        {
            throw new ServiceException("Couldn't download the photo. The link may have expired, or it isn't a public https link.");
        }
    }

    // Turns away anything that isn't a public https host before a request is sent. SafeFetch's connect check guards the
    // actual connection too, so a name that changes its answer between here and the connect still can't reach a private address.
    public async Task<Uri> CheckAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ServiceException("Photo links must use https.");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) throw new ServiceException("That photo link isn't allowed.");
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var blocked = new ServiceException("That photo link points to a private address, so Cloakroom won't download it.");
        if (host is "localhost" || host.EndsWith(".localhost") || host.EndsWith(".local") || host.EndsWith(".internal") || host.EndsWith(".home.arpa"))
            throw blocked;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal)) addresses = [literal];
        else
        {
            try { addresses = await Resolve(host, ct); }
            catch (SocketException) { throw new ServiceException("Couldn't find the server for that photo link."); }
        }
        if (addresses.Length == 0) throw new ServiceException("Couldn't find the server for that photo link.");
        if (addresses.Any(IsBlocked)) throw blocked;
        return uri;
    }

    public static bool IsBlocked(IPAddress ip) =>
        SafeFetch.IsPrivate(ip) || (ip.AddressFamily == AddressFamily.InterNetworkV6 && !ip.IsIPv4MappedToIPv6 && ip.IsIPv6Multicast);

    private static string Normalise(string type) => type.Split(';')[0].Trim().ToLowerInvariant();
    private static bool IsImageType(string type) => ImageTypes.Contains(Normalise(type));
    private static bool IsGeneric(string type) => GenericTypes.Contains(Normalise(type));
}

[McpServerToolType]
public sealed class WardrobeTools(GarmentService garments, CloakroomDb db, CurrentAccount current, MediaStore media, LinkBuilder links, McpPhotoFetcher fetcher, StylistService stylist)
{
    private const string CategoryHint = "Lower case, like shirt, jeans or running shoes. Name accessories by kind: tie, bow tie, belt, glasses, sunglasses, hat, cap, beanie, scarf, gloves, watch, watch band (a spare strap for a watch), necklace, bracelet, earrings, ring, cufflinks, pocket square, socks or bag. Never just accessory.";

    [McpServerTool(Name = "whoami", ReadOnly = true, Title = "Who am I"), Description("Returns the signed-in Cloakroom account and a summary of its wardrobe.")]
    public async Task<string> WhoAmI()
    {
        var counts = await db.Garments.GroupBy(g => g.Status).Select(g => new { status = g.Key, count = g.Count() }).ToListAsync();
        return McpSetup.Result(new { current.DisplayName, current.Email, garments = counts, app = links.BaseUrl }, $"{links.BaseUrl}/#/settings", current.Id);
    }

    [McpServerTool(Name = "list_garments", ReadOnly = true, Title = "List garments"),
     Description("Lists garments. status: active (default), review (new pieces that need the person: a purchase question, a failed photo or a likely duplicate), photos (wardrobe pieces with a catalog photo waiting for a look or being made), archived or all. Optional text query, category, color or occasion filters.")]
    public async Task<string> ListGarments(string? status = null, string? query = null, string? category = null, string? color = null, string? occasion = null) =>
        McpSetup.Items(await garments.ListAsync(status, category, query, color, occasion), ListUrl(status), links.Garment);

    private string ListUrl(string? status) => status switch
    {
        "draft" or "review" or "photos" => $"{links.BaseUrl}/#/review",
        "archived" => $"{links.BaseUrl}/#/archived",
        _ => $"{links.BaseUrl}/#/wardrobe",
    };

    private async Task<string> DetailAsync(Guid id) => McpSetup.Result(await garments.DetailAsync(id), links.Garment(id), id);

    [McpServerTool(Name = "get_garment", ReadOnly = true, Title = "Get garment"),
     Description("Gets one garment with labels, unknown fields, autoFilled (labels filled in automatically, with what they replaced; undo_autofill puts them back), label suggestions (only where a finding differs from a label the person set), photo revisions, shop photos (imageSource, listingStatus, listingNote, listingImages), purchase evidence, open question and processing status. Set include_image to also return its current photo, which is the shop's photo when one is in use.")]
    public async Task<IEnumerable<ContentBlock>> GetGarment(Guid id, bool include_image = false)
    {
        var blocks = new List<ContentBlock> { new TextContentBlock { Text = await DetailAsync(id) } };
        if (include_image)
        {
            var g = await garments.FindAsync(id);
            var (image, skipped) = await ImageAsync(PreferredAssetId(g));
            if (image is not null) blocks.Add(image);
            else if (skipped is not null) blocks.Add(new TextContentBlock { Text = $"The photo {skipped}. It's visible in the app: {links.Garment(id)}" });
        }
        return blocks;
    }

    [McpServerTool(Name = "add_garment_from_photo", Title = "Add garment from photo", Destructive = false, Idempotent = true),
     McpMeta("openai/fileParams", (string?)null, JsonValue = """["photo", "detail_photo", "catalog_photo"]"""),
     Description("Adds a garment from a photo the person attached. In the background Cloakroom fills in its labels and makes a transparent catalog photo, and applies both once they pass their checks, with undo_autofill and use_original_photo to go back. The piece moves into the wardrobe on its own unless a question or a likely duplicate needs the person. Pass the attached photo as photo (and a second view, such as the back or the label, as detail_photo), or a direct https image_url. Always pass a request_id and reuse it on retries. Optional category and name if the person said what it is. Optional details (what the person said about it, in their words), product_url, size and color. Each color the person owns is its own garment: add one per color, with the color in its name and as color, even from one photo showing several. Already processed it? If you read its labels from the photos, pass name, category, color and pattern (plus brand, fabric and size when a tag shows them) and Cloakroom skips its own labeling. If you already drew its catalog photo, pass it as catalog_photo: Cloakroom uses it as drawn, like submit_catalog_photo, and makes its own only if it's turned down.")]
    public async Task<string> AddGarmentFromPhoto(
        string request_id,
        [Description("The garment photo the person attached.")] PhotoInput? photo = null,
        [Description("A second attached view of the same garment, such as the back or the label.")] PhotoInput? detail_photo = null,
        [Description("A direct https link to a photo, when the person gave a link instead of attaching one.")] string? image_url = null,
        [Description("Extra https photo links of the same garment (back, label close-up).")] List<string>? extra_image_urls = null,
        [Description(CategoryHint)] string? category = null,
        string? name = null,
        [Description("What the person said about the piece, in their own words, e.g. \"Navy Quince linen shirt, bought spring 2024, size M\". Up to 1000 characters.")] string? details = null,
        [Description("The product page link, if the person gave one. Used first to find the shop's photos.")] string? product_url = null,
        [Description("The size, if known, exactly as on the tag or order (for example M, 32x30, UK 10).")] string? size = null,
        [Description("The color the person owns, as the shop or tag names it, e.g. \"Light taupe heather\". Picks that colorway on the product page.")] string? color = null,
        [Description("The pattern you read from the photo: solid, striped, checked, floral, printed or similar.")] string? pattern = null,
        [Description("The brand, when the person said it or a tag shows it.")] string? brand = null,
        [Description("The fabric, when the person said it or a tag shows it.")] string? fabric = null,
        [Description("A catalog photo you already drew of this piece from its photo, so Cloakroom checks it instead of making its own.")] PhotoInput? catalog_photo = null,
        [Description("A direct https link to the catalog photo you drew, when it can't be attached.")] string? catalog_image_url = null,
        CancellationToken ct = default)
    {
        var drawn = Attached(catalog_photo) ?? (string.IsNullOrWhiteSpace(catalog_image_url) ? null : (catalog_image_url, (string?)null));
        var sources = new List<(string Url, string? Type)>();
        if (Attached(photo) is { } main) sources.Add(main);
        if (!string.IsNullOrWhiteSpace(image_url)) sources.Add((image_url, null));
        // Only the drawn photo: it's the piece's photo too, so there's something to show and check against.
        if (sources.Count == 0 && drawn is { } only) sources.Add(only);
        if (Attached(detail_photo) is { } detail) sources.Add(detail);
        sources.AddRange((extra_image_urls ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => (u, (string?)null)));
        if (sources.Count == 0) return NoPhoto(photo ?? detail_photo, links.AddGarment(),
            "then continue with get_garment once it appears in list_garments status=review");

        var files = new List<UploadFile>();
        try
        {
            foreach (var ((url, type), index) in sources.Select((source, i) => (source, i)))
                files.Add(new UploadFile(await fetcher.FetchAsync(url, type, ct), $"chatgpt-{index}", index == 0 ? "front" : "detail"));
            var extras = new GarmentService.IntakeExtras(pattern, brand, fabric,
                drawn is { } d ? async token => (Stream)await fetcher.FetchAsync(d.Url, d.Type, token) : null);
            var (garment, existing) = await garments.CreateDraftAsync(files, $"mcp:{request_id}", category, name, ct, details, product_url, size, color, extras);
            return McpSetup.Result(new
            {
                garmentId = garment.Id,
                existing,
                status = "processing",
                next = "Call get_garment in a few seconds to see the labels it filled in and the catalog photo. Both apply on their own; mention them and offer undo_autofill or use_original_photo.",
            }, links.Review(garment.Id), garment.Id);
        }
        finally
        {
            foreach (var file in files) await file.Content.DisposeAsync();
        }
    }

    private static (string Url, string? Type)? Attached(PhotoInput? photo) =>
        string.IsNullOrWhiteSpace(photo?.download_url) ? null : (photo.download_url, photo.mime_type);

    // ChatGPT sent no download link (only a file id the server can't fetch), or nothing at all: point the person to the app.
    private string NoPhoto(PhotoInput? photo, string appUrl, string then) => McpSetup.Result(new
    {
        error = photo is not null ? "The attachment arrived without a download link, so Cloakroom couldn't fetch it." : "No photo was received.",
        fallback = $"Ask the person to attach the photo again, or add it in Cloakroom instead: {appUrl}, {then}.",
    }, appUrl);

    [McpServerTool(Name = "update_garment_labels", Title = "Update garment labels", Idempotent = true),
     Description("Corrects or fills garment labels. Set every empty field you can support from the product page or the piece itself in one call. Fields you set become confirmed, so later findings never overwrite them and only suggest changes. Pass expected_version from get_garment to avoid overwriting edits made elsewhere. fit records how the piece fits the person (good, small or large; empty string clears it). Pieces marked good with a size become verified sizes for size_advice. measurements are the garment's own flat measurements for the size owned, from the shop's size chart or measured flat, e.g. [{name: \"length\", value: \"29 in\"}]; use the names in get_garment's measureGuide (they depend on the category: sleeve and chest for shirts, inseam and rise for pants, lens width for glasses). Only values the chart states, never estimates. Send every measurement to keep, since this replaces the list; leave it out to keep them as they are.")]
    public async Task<string> UpdateLabels(Guid id, string? name = null, [Description(CategoryHint)] string? category = null, string? color = null, string? pattern = null,
        string? formality = null, List<string>? seasons = null, List<string>? occasions = null, string? brand = null, string? fabric = null,
        string? size = null, string? style_code = null, string? notes = null, string? fit = null, string? fit_notes = null, List<Measurement>? measurements = null, int? expected_version = null)
    {
        await garments.UpdateAsync(id, new GarmentPatch(name, category, color, pattern, formality, seasons, occasions, brand, fabric, size, style_code, notes, null, expected_version, fit, fit_notes, measurements));
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "accept_label_suggestions", Title = "Accept label suggestions", Idempotent = true),
     Description("Accepts proposed label values for the given fields after the person agrees. Suggestions only exist where a finding differs from a label the person set.")]
    public async Task<string> AcceptSuggestions(Guid id, List<string> fields)
    {
        await garments.AcceptSuggestionsAsync(id, fields);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "undo_autofill", Title = "Undo labels filled in automatically", Idempotent = true),
     Description("Puts back what labels held before Cloakroom filled them in automatically (see autoFilled in get_garment). Pass fields to undo only those, or none for all. Undone fields count as the person's choice, so the same finding doesn't fill them in again. Fields changed by hand since are left alone.")]
    public async Task<string> UndoAutoFill(Guid id, List<string>? fields = null)
    {
        await garments.UndoAutoFillAsync(id, fields);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "add_purchase_evidence", Title = "Add a receipt or product link"),
     Description("Attaches purchase evidence to a garment: kind=url with a product or order link (Cloakroom checks the page), or kind=note with details the person gave (order date, SKU, merchant). Only pass evidence the person permitted. Never pass full emails, addresses or payment details. A new product link replaces a listing that was only a guess and fills in the labels it finds automatically, never over fields the person set. Two or more product links create a 'Which one is yours?' question.")]
    public async Task<string> AddEvidence(Guid id, string kind, string? url = null, string? notes = null, CancellationToken ct = default)
    {
        if (kind is not ("url" or "note")) throw new ServiceException("Use kind url or note. Receipts (email files, PDFs, screenshots or pasted order text) can be added on the garment page in the app.");
        await garments.AddEvidenceAsync(id, kind, url, notes, null, ct);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "answer_garment_question", Title = "Answer garment question", Idempotent = true),
     Description("Records the person's answer to the garment's open question. Pass an option value from identification.options (the part before |), 'none', 'skip', or a short free-text answer.")]
    public async Task<string> AnswerQuestion(Guid id, string answer)
    {
        await garments.AnswerQuestionAsync(id, answer);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "answer_size_question", Title = "Answer size question", Idempotent = true),
     Description("Records a piece's size after the person tells you, answering get_garment's sizeQuestion (it also works on any garment). The size becomes confirmed. Optional fit: good, small or large; a good fit makes it a verified size for size_advice. Pass not_sure=true when they don't know, so Cloakroom stops asking.")]
    public async Task<string> AnswerSizeQuestion(Guid id, string? size = null, string? fit = null, bool not_sure = false)
    {
        await garments.AnswerSizeAsync(id, size, fit, not_sure);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "select_purchase_match", Title = "Select purchase match", Idempotent = true),
     Description("Confirms which evidence item is the actual purchase, after the person chooses it.")]
    public async Task<string> SelectMatch(Guid id, Guid evidence_id)
    {
        await garments.SelectMatchAsync(id, evidence_id);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "show_photo_review", ReadOnly = true, Title = "Show photo review"),
     Description("Shows the original photo and the latest catalog draft for a garment, with revision ids, numbers and statuses and the garment's version, plus the shop's photo when it's the one in use. Use before asking the person to approve, and pass the revision number and version shown to decide_photo_revision.")]
    public async Task<IEnumerable<ContentBlock>> ShowPhotoReview(Guid id)
    {
        var g = await garments.FindAsync(id);
        var revisions = await db.Revisions.AsNoTracking().Where(r => r.GarmentId == id).OrderByDescending(r => r.Number).ToListAsync();
        var latest = revisions.FirstOrDefault(r => r.Status is RevisionStatus.Ready or RevisionStatus.Approved or RevisionStatus.Pending);
        var images = new List<ContentBlock>();
        var shown = new List<string>();
        var notShown = new List<string>();
        var sources = new List<(string Label, Guid? AssetId)> { ("original", g.OriginalAssetId), ("draft", latest?.AssetId) };
        if (UsesListing(g)) sources.Add(("shop photo", g.ListingAssetId));
        foreach (var (label, assetId) in sources)
        {
            var (image, skipped) = await ImageAsync(assetId);
            if (image is not null) { images.Add(image); shown.Add(label); }
            else if (skipped is not null) notShown.Add($"The {label} {skipped}.");
        }
        var blocks = new List<ContentBlock>
        {
            new TextContentBlock
            {
                Text = McpSetup.Json(new
                {
                    id,
                    garment = g.Name,
                    version = g.Version,
                    current = latest is null ? null : new { revisionId = latest.Id, latest.Number, status = latest.Status, latest.Instruction, latest.Notes, madeBy = latest.Method },
                    revisions = revisions.Select(r => new { r.Id, r.Number, r.Status, r.Instruction }),
                    approvedRevisionId = g.ApprovedRevisionId,
                    usingOriginal = g.UseOriginal,
                    imageSource = g.ImageSource,
                    listingStatus = g.ListingStatus,
                    listingNote = g.ListingNote,
                    images = shown.Count == 0 ? "No images attached." : string.Join(" ", shown.Select((label, i) => $"Image {i + 1}: the {label}.")),
                    notShown = notShown.Count == 0 ? null : $"{string.Join(" ", notShown)} Ask the person to compare them in the app.",
                    url = links.Review(id),
                }),
            },
        };
        blocks.AddRange(images);
        return blocks;
    }

    [McpServerTool(Name = "request_photo_revision", Title = "Request photo revision", Idempotent = true),
     Description("Asks Cloakroom to redraw a catalog photo with its own image model, following the person's instruction in plain language, e.g. 'looser crop', 'straighten the placket', 'gently shaped instead of flat'. Only use it when the person asks Cloakroom to redraw one piece. It's slow (a few minutes each, more than two at a time wait in a background queue) and spends the household's AI allowance. To fix or replace photos yourself, especially several, draw them with your own image tool from catalog_photo_brief and pass them to submit_catalog_photo instead: Cloakroom uses those as drawn. presentation: flat or shaped. A version that passes its checks becomes the piece's photo on its own; the earlier ones and the original stay in its history. Pass a request_id and reuse it on retries.")]
    public async Task<string> RequestRevision(Guid id, string instruction, string request_id, string? presentation = null)
    {
        var r = await garments.RequestRevisionAsync(id, instruction, presentation, $"mcp:{request_id}");
        return McpSetup.Result(new { revisionId = r.Id, r.Number, status = r.Status, next = "Call get_garment in a minute or two. When the new version passes its checks it's applied on its own; if it couldn't be made, the piece keeps its current photo." }, links.Review(id), id);
    }

    [McpServerTool(Name = "catalog_photo_brief", ReadOnly = true, Title = "Get catalog photo brief"),
     Description("Gets everything needed to draw a garment's catalog photo with ChatGPT's own image tool: the prompt Cloakroom's own pipeline uses for this category, the reference images (the person's photos, the shop's photos of their colorway, and a matching piece's catalog photo for layout), the color target and what went wrong in earlier attempts. Use when a piece needs a catalog photo or the person wants a better one, then draw it and pass it to submit_catalog_photo. Without an instruction it returns drawNeeded=false (and no brief) when the piece already has a catalog photo or Cloakroom is making one: then don't draw. Optional instruction adds the person's request, e.g. 'looser crop', and always returns the brief.")]
    public async Task<IEnumerable<ContentBlock>> CatalogPhotoBrief(Guid id, string? instruction = null, CancellationToken ct = default)
    {
        var (brief, g, state) = await garments.CatalogBriefAsync(id, instruction, ct);
        // A catalog photo is only drawn when the piece has none and none is being made, unless the person asked for a better one.
        if (string.IsNullOrWhiteSpace(instruction) && state != CatalogPhotoState.Needed)
            return [new TextContentBlock { Text = McpSetup.Result(new
            {
                id,
                garment = g.Name,
                drawNeeded = false,
                reason = state == CatalogPhotoState.Making
                    ? "Cloakroom is making this piece's catalog photo right now."
                    : g.UseOriginal ? "The person chose to keep their own photo for this piece." : "This piece already has a catalog photo.",
                next = state == CatalogPhotoState.Making
                    ? "Don't draw one. Call get_garment in a minute to see it. Only if it couldn't be made, call catalog_photo_brief again."
                    : "Don't draw another. If the person wants a better one, call catalog_photo_brief again with their request as instruction.",
            }, links.Garment(id), id) }];
        var images = new List<ContentBlock>();
        var shown = new List<object>();
        var notShown = new List<string>();
        var picks = brief.References.Select(r => (r, Sibling: false)).ToList();
        if (brief.Sibling is { } sibling) picks.Add((sibling, true));
        foreach (var (reference, isSibling) in picks)
        {
            var (image, skipped) = await ImageAsync(reference.AssetId);
            // A phone photo is often over the size limit or HEIC; its stored thumbnail still shows the piece.
            if (image is null && await ThumbnailOfAsync(reference.AssetId, g) is { } thumbnail) (image, skipped) = await ImageAsync(thumbnail);
            if (image is not null)
            {
                images.Add(image);
                shown.Add(new { image = images.Count, role = reference.Role, sibling = isSibling });
            }
            else if (skipped is not null) notShown.Add($"The reference ({reference.Role}) {skipped}.");
        }
        var listingIds = brief.ListingImages.Select(l => l.AssetId).ToList();
        var sourceUrls = await db.Media.AsNoTracking().Where(m => listingIds.Contains(m.Id) && m.SourceUrl != null)
            .ToDictionaryAsync(m => m.Id, m => m.SourceUrl!, ct);
        var result = new
        {
            id,
            garment = g.Name,
            prompt = brief.Prompt,
            references = shown,
            notShown = notShown.Count == 0 ? null : string.Join(" ", notShown),
            colorTarget = brief.ColorTarget,
            pitfalls = brief.Pitfalls,
            shopPhotos = brief.ListingImages.Select(l => new { role = l.Role, link = sourceUrls.GetValueOrDefault(l.AssetId) }),
            output = "One garment alone on a transparent background (or plain white if transparency isn't available; Cloakroom cuts it out), at least 1024 px, PNG or WebP.",
            next = "Draw it with your image tool from this prompt and the attached references, in their order, then call submit_catalog_photo with the image and a new request_id. If it's turned down, fix exactly the reasons given and submit again, up to 3 times; after that use redo_catalog_photos.",
        };
        var blocks = new List<ContentBlock> { new TextContentBlock { Text = McpSetup.Result(result, links.Garment(id), id) } };
        blocks.AddRange(images);
        return blocks;
    }

    [McpServerTool(Name = "use_detail_as_main_photo", Title = "Use detail photo as main photo", Destructive = false, Idempotent = true),
     Description("Fixes pieces whose main photo is a generated image while the person's real photo was saved as a detail (or another view): the real photo becomes the main photo, in place. Pass up to 50 garment ids. Optional photo_id picks the view to use (only with one id); otherwise the piece's earliest extra photo is used. previous_is_generated (default true) says the old main photo was a generated catalog-style image: it's then checked as a catalog photo, like submit_catalog_photo, and applied only if it passes; nothing new is generated, and only a piece left with no catalog photo is queued for one. With false, the old main photo stays as an extra view. Repeating it for a piece already fixed changes nothing.")]
    public async Task<string> UseDetailAsMainPhoto(Guid[] ids, Guid? photo_id = null, bool previous_is_generated = true, CancellationToken ct = default)
    {
        if (ids is not { Length: > 0 and <= 50 }) throw new ServiceException("Pass between 1 and 50 garment ids.");
        if (photo_id is not null && ids.Length != 1) throw new ServiceException("photo_id works with one garment id at a time.");
        var results = new List<object>();
        foreach (var id in ids.Distinct())
        {
            try
            {
                var (g, changed) = await garments.PromoteViewAsync(id, photo_id, previous_is_generated, ct);
                results.Add(new { id, garment = g.Name, status = changed ? "fixed" : "already fixed", link = links.Garment(id) });
            }
            catch (ServiceException ex)
            {
                results.Add(new { id, status = "skipped", reason = ex.Message });
            }
        }
        return McpSetup.Result(new
        {
            results,
            next = "The real photos show now. Each old main photo is being checked as a catalog photo in the background; call get_garment in a minute or two to see which were applied.",
        }, $"{links.BaseUrl}/#/wardrobe");
    }

    [McpServerTool(Name = "submit_catalog_photo", Title = "Submit catalog photo", Destructive = false, Idempotent = true),
     McpMeta("openai/fileParams", (string?)null, JsonValue = """["photo"]"""),
     Description("Hands Cloakroom a catalog photo you drew with your image tool from catalog_photo_brief. Cloakroom keeps it as you drew it: it only removes the background and centers it, with no color or texture changes. It's turned down only if it shows a different item or something besides the piece (hands, hangers, tags, props). If it passes it becomes the piece's photo right away: say it's applied and offer undo (the earlier version stays in its history) or use_original_photo; don't ask for approval. If it's turned down, nothing changes and reasons lists what to fix. Pass the image as photo (or a direct https image_url) and a new request_id for each new image; reuse it only to check on the same one.")]
    public async Task<string> SubmitCatalogPhoto(Guid id, string request_id,
        [Description("The catalog photo you drew.")] PhotoInput? photo = null,
        [Description("A direct https link to the image, when it can't be attached.")] string? image_url = null,
        CancellationToken ct = default)
    {
        var source = Attached(photo) ?? (string.IsNullOrWhiteSpace(image_url) ? null : (image_url, (string?)null));
        if (source is not { } found) return NoPhoto(photo, links.Garment(id), "or call redo_catalog_photos to have Cloakroom make one");
        var revision = await garments.SubmitCatalogPhotoAsync(id, async token => (Stream)await fetcher.FetchAsync(found.Url, found.Type, token), $"mcp:{request_id}", ct);
        // The check takes a few seconds to a minute; wait for it so the answer comes back in this call when it can.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (revision.Status == RevisionStatus.Pending && DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            revision = await db.Revisions.AsNoTracking().FirstAsync(r => r.Id == revision.Id, ct);
        }
        var g = await garments.FindAsync(id);
        object result = revision.Status switch
        {
            RevisionStatus.Approved or RevisionStatus.Ready when g.ApprovedRevisionId == revision.Id => new
            {
                applied = true,
                revisionId = revision.Id,
                revision.Number,
                notes = revision.Notes,
                next = "It's the piece's photo now. Tell the person and offer to go back: decide_photo_revision can bring back an earlier version, or use_original_photo shows their own photo.",
            },
            RevisionStatus.Pending => new
            {
                applied = false,
                status = "checking",
                next = "Still being checked. Call submit_catalog_photo again with the same request_id in a few seconds.",
            },
            _ => new
            {
                applied = false,
                status = "turned down",
                reasons = revision.Error ?? "It didn't pass the checks.",
                unchanged = "The piece keeps its current photo.",
                next = "Draw it again fixing exactly these reasons and submit with a new request_id, up to 3 times in all; then call redo_catalog_photos.",
            },
        };
        return McpSetup.Result(result, links.Garment(id), id);
    }

    [McpServerTool(Name = "decide_photo_revision", Title = "Approve or discard photo revision", Destructive = true),
     Description("Approves or discards one specific photo revision. Catalog photos that pass their checks are applied automatically, so this is for cleanup drafts and for bringing back an earlier version. Only approve after the person explicitly approved this exact revision in the conversation. decision: approve or discard. Pass the revision_number and expected_version (the garment's version) from the show_photo_review you showed them. If a newer revision is ready or the garment changed since, nothing is saved and the result says so: show the current version and ask again.")]
    public async Task<string> DecideRevision(Guid id, Guid revision_id, string decision,
        [Description("The revision number the person saw, from show_photo_review.")] int revision_number,
        [Description("The garment's version from show_photo_review.")] int expected_version) =>
        McpSetup.Result(await garments.DecideRevisionAsync(id, revision_id, decision, expected_version, revision_number), links.Review(id), id);

    [McpServerTool(Name = "use_original_photo", Title = "Use original photo", Idempotent = true),
     Description("Shows the person's original photo for this garment instead of the catalog photo. The catalog photo stays in its history.")]
    public async Task<string> UseOriginal(Guid id)
    {
        await garments.UseOriginalAsync(id);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "save_garment", Title = "Save garment to wardrobe", Idempotent = true),
     Description("Moves a draft into the active wardrobe. Drafts with nothing left to answer move on their own, so this is only needed for one still waiting on a question.")]
    public async Task<string> Save(Guid id)
    {
        await garments.SaveToWardrobeAsync(id);
        return await DetailAsync(id);
    }

    [McpServerTool(Name = "archive_garment", Title = "Archive or restore garment", Idempotent = true),
     Description("Archives a garment (hidden from suggestions, kept in history) or restores it with archived=false.")]
    public async Task<string> Archive(Guid id, bool archived = true)
    {
        await garments.SetArchivedAsync(id, archived);
        return McpSetup.Result(new { archived }, links.Garment(id), id);
    }

    [McpServerTool(Name = "delete_garment", Title = "Delete garment", Destructive = true),
     Description("Moves a garment and its photos to Recently deleted, where restore_deleted can bring it back for 30 days. After that it's gone for good. Ask first. Pass confirm=true only after the person explicitly confirms.")]
    public async Task<string> Delete(Guid id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Result(new { deleted = false, message = "Ask the person to confirm deleting it, then call again with confirm=true. It stays in Recently deleted for 30 days." }, links.Garment(id), id);
        await garments.DeleteAsync(id);
        return McpSetup.Result(new { deleted = true, restorableDays = RecentlyDeletedService.RetentionDays }, $"{links.BaseUrl}/#/recently-deleted", id);
    }

    [McpServerTool(Name = "add_portrait", Title = "Add a portrait"),
     McpMeta("openai/fileParams", (string?)null, JsonValue = """["photo"]"""),
     Description("Saves a photo of the person, for look boards, try-on previews and color advice. Only call this when the person shares a photo of themselves and asks to use it. Pass the attached photo as photo, or a direct https image_url, and the view it shows. It stays private and separate from garment photos.")]
    public async Task<string> AddPortrait(
        [Description("The photo of themselves the person attached.")] PhotoInput? photo = null,
        [Description("A direct https link to the photo, when the person gave a link instead of attaching one.")] string? image_url = null,
        [Description("What the photo shows: front, three-quarter (about 45 degrees), side or back for a full-length photo, or face for a close-up of their face. Defaults to front.")] string? view = null,
        CancellationToken ct = default)
    {
        var tagged = string.IsNullOrWhiteSpace(view) ? PortraitViews.Front
            : PortraitViews.Normalize(view) ?? throw new ServiceException($"Choose a view: {PortraitViews.ViewChoices}.");
        var source = Attached(photo) ?? (string.IsNullOrWhiteSpace(image_url) ? null : (image_url, null));
        if (source is not { } found) return NoPhoto(photo, links.Visualize(), "then continue with list_portraits");
        await using var content = await fetcher.FetchAsync(found.Url, found.Type, ct);
        var asset = await garments.StoreAsync(content, "portrait", null, ct, tagged);
        try { await db.SaveChangesAsync(ct); }
        catch
        {
            await garments.DiscardBlobsAsync([asset]);
            throw;
        }
        return McpSetup.Result(new { portraitId = asset.Id, view = tagged, image = links.Media(asset.Id) }, links.Visualize(), asset.Id);
    }

    [McpServerTool(Name = "compare_garments", ReadOnly = true, Title = "Compare garments"),
     Description("Compares two or three garments side by side and lists the fields that differ.")]
    public async Task<string> Compare(List<Guid> ids) =>
        McpSetup.Items(await garments.CompareAsync(ids), $"{links.BaseUrl}/#/compare?ids={string.Join(",", ids)}", links.Garment);

    [McpServerTool(Name = "get_job_status", ReadOnly = true, Title = "Get job status"), Description("Gets the status of a background processing job.")]
    public async Task<string> JobStatus(Guid job_id)
    {
        var job = await db.Jobs.AsNoTracking().Where(j => j.Id == job_id).Select(j => new { j.Id, j.Kind, j.Status, j.Error, j.GarmentId, j.RevisionId }).FirstOrDefaultAsync();
        var url = job?.GarmentId is { } garmentId ? links.Garment(garmentId) : $"{links.BaseUrl}/#/wardrobe";
        return McpSetup.Result(job ?? (object)new { error = "Job not found." }, url, job_id);
    }

    [McpServerTool(Name = "rate_outfit", ReadOnly = true, Title = "Rate an outfit"),
     Description("Gives specific feedback on color, pattern, silhouette, formality and weather for a set of garments or a saved outfit, with one actionable swap.")]
    public async Task<string> Rate(List<Guid>? garment_ids = null, Guid? outfit_id = null, string? occasion = null) =>
        McpSetup.Result(await stylist.RateAsync(new RateInput(garment_ids, outfit_id, occasion)),
            outfit_id is { } o ? links.Outfit(o) : garment_ids is { Count: > 1 } ids ? $"{links.BaseUrl}/#/compare?ids={string.Join(",", ids.Take(3))}" : garment_ids is [var only] ? links.Garment(only) : $"{links.BaseUrl}/#/outfits", outfit_id);

    [McpServerTool(Name = "get_style_profile", ReadOnly = true, Title = "Get style profile"),
     Description("Gets saved color likes and avoids, palette and style notes.")]
    public async Task<string> Profile() => McpSetup.Result(new { profile = await stylist.GetProfileAsync(), palette = await stylist.PaletteAsync() }, ColorsUrl, current.Id);

    private string ColorsUrl => $"{links.BaseUrl}/#/colors";

    [McpServerTool(Name = "remember_preference", Title = "Remember preference"),
     Description("Saves a style preference note. Only call after the person explicitly asks you to remember it.")]
    public async Task<string> Remember(string note) => McpSetup.Result(await stylist.RememberAsync(note), ColorsUrl, current.Id);

    [McpServerTool(Name = "update_colors", Title = "Update color preferences", Idempotent = true),
     Description("Updates liked colors, avoided colors and palette. Replaces each list you pass.")]
    public async Task<string> UpdateColors(List<string>? liked = null, List<string>? avoided = null, List<string>? palette = null) =>
        McpSetup.Result(await stylist.UpdateProfileAsync(new ProfileInput(liked, avoided, palette, null, null, null, null)), ColorsUrl, current.Id);

    private const long MaxImageBytes = 4 * 1024 * 1024;

    private static bool UsesListing(Garment g) => g.ImageSource == "listing" && g.ListingAssetId is not null;

    // The shop's photo wins once the person (or a confirmed listing) chose it; otherwise their own photo.
    private static Guid? PreferredAssetId(Garment g) => UsesListing(g) ? g.ListingAssetId : g.ThumbnailAssetId ?? g.DisplayAssetId;

    // Returns the image, or why it can't be shown. ChatGPT only renders the common web formats, so HEIC and
    // anything else is described instead of sent.
    private async Task<(ImageContentBlock? Image, string? Skipped)> ImageAsync(Guid? assetId)
    {
        if (assetId is null) return (null, null);
        var asset = await db.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == assetId);
        if (asset is null) return (null, null);
        // Catalog photos are transparent, which ChatGPT shows on a checkerboard or black. Their flat copy on white is sent instead.
        if (await FlatCopyAsync(asset) is { } flat) asset = flat;
        if (!MediaPolicy.IsWebImage(asset.ContentType)) return (null, $"is {Describe(asset.ContentType)}, which can't be shown here");
        if (asset.Size > MaxImageBytes) return (null, "is too large to show here");
        await using var stream = await media.OpenAsync(asset.BlobName);
        using var buffer = await BoundedRead.ReadAsync(stream, MaxImageBytes);
        if (buffer is null) return (null, "is too large to show here");
        return (ImageContentBlock.FromBytes(buffer.ToArray(), asset.ContentType.Split(';')[0].Trim().ToLowerInvariant()), null);
    }

    private async Task<Guid?> ThumbnailOfAsync(Guid assetId, Garment g)
    {
        var views = assetId == g.OriginalAssetId ? new[] { assetId.ToString(), "original" } : [assetId.ToString()];
        return await db.Media.AsNoTracking().Where(m => m.GarmentId == g.Id && m.Kind == "thumbnail" && m.View != null && views.Contains(m.View))
            .OrderByDescending(m => m.CreatedAt).Select(m => (Guid?)m.Id).FirstOrDefaultAsync();
    }

    private async Task<MediaAsset?> FlatCopyAsync(MediaAsset asset)
    {
        if (!asset.ContentType.StartsWith("image/webp", StringComparison.OrdinalIgnoreCase)) return null;
        var revisionId = asset.Kind == "thumbnail" && Guid.TryParse(asset.View, out var viewed) ? viewed
            : await db.Revisions.AsNoTracking().Where(r => r.AssetId == asset.Id).Select(r => (Guid?)r.Id).FirstOrDefaultAsync();
        if (revisionId is not { } id) return null;
        var view = CatalogMethod.FlatView(id);
        return await db.Media.AsNoTracking().Where(m => m.GarmentId == asset.GarmentId && m.Kind == "thumbnail" && m.View == view)
            .OrderByDescending(m => m.CreatedAt).FirstOrDefaultAsync();
    }

    private static string Describe(string contentType) => contentType.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "image/heic" or "image/heif" => "a HEIC photo",
        _ => "in a format ChatGPT can't display",
    };
}

public sealed record OrderItemInput(
    [property: Description("Item name as the shop lists it, e.g. \"Mongolian Cashmere Crewneck Sweater\".")] string name,
    [property: Description("Product page link, from the email or found with your own web search when the email has none.")] string? product_url = null,
    [property: Description("Direct link to the product image from the email, if there is one.")] string? image_url = null,
    string? size = null,
    [property: Description("The color as the order names it, e.g. \"Light taupe heather\". Two colors of one product are two items.")] string? color = null,
    decimal? price = null,
    [property: Description("Currency code, e.g. USD or GBP.")] string? currency = null,
    int? quantity = null);

[McpServerToolType]
public sealed class ListingTools(ListingService listings, GarmentService garments, LinkBuilder links)
{
    private const string ImportNext = "Cloakroom finds each product's shop photos in the background, cuts them out and fills in the labels on its own. Call get_garment for each new garment to check listingStatus and any open question. Pieces with nothing to answer move into the wardrobe on their own; only ask the person about open questions.";

    [McpServerTool(Name = "add_garment_from_listing", Title = "Add garment from a product link", Destructive = false, Idempotent = true),
     Description("Creates a private garment draft from a product page link the person shared or agreed to, using the shop's photo, cut out like other catalog photos, as its image and filling in its labels automatically. No photo upload is needed. Pass the size and color the person owns: the color picks that colorway's photos, and another color of a piece already in the wardrobe is added as its own garment. Always pass a request_id and reuse it on retries. If the piece is already in the wardrobe in the same color, duplicate is true and nothing new is created.")]
    public async Task<string> AddFromListing(string product_url, string request_id, string? size = null, string? color = null, CancellationToken ct = default)
    {
        var made = await listings.CreateFromLinksAsync([product_url], $"mcp:{request_id}", ct, size, color);
        var created = made.FirstOrDefault() ?? throw new ServiceException("That link couldn't be added.");
        return McpSetup.Result(new
        {
            garment = Imported(created),
            next = created.Duplicate ? "This piece is already in the wardrobe." : "Call get_garment in a few seconds to see the shop's photos and proposed labels.",
        }, links.Garment(created.Id), created.Id);
    }

    [McpServerTool(Name = "add_garments_from_order", Title = "Add garments from an order", Destructive = false, Idempotent = true),
     Description("Creates garment drafts from an order the person found in their email or on a shop's site, after they agreed to the list. Pass the retailer, optional order_date (YYYY-MM-DD) and order_number, and up to 30 items with only item details. Never pass addresses, payment details or whole emails. When an item has no product link, find its product page with your own web search and pass it as product_url; Cloakroom itself only tries free sources (the retailer's site search and archive.org) and asks the person when those find nothing. List each color bought as its own item with its color. Pieces already in the wardrobe in the same color come back with duplicate=true and aren't added again. Always pass a request_id and reuse it on retries.")]
    public async Task<string> AddFromOrder(string retailer, List<OrderItemInput> items, string request_id, string? order_date = null, string? order_number = null, CancellationToken ct = default)
    {
        var input = new OrderInput(retailer, order_date, order_number,
            items.Select(i => new OrderItem(i.name, i.product_url, i.image_url, i.size, i.color, i.price, i.currency, i.quantity)).ToList(),
            $"mcp:{request_id}");
        var made = await listings.ImportOrderAsync(input, ct);
        return McpSetup.Result(new
        {
            garments = made.Select(Imported),
            added = made.Count(m => !m.Duplicate),
            alreadyInWardrobe = made.Count(m => m.Duplicate),
            next = ImportNext,
        }, links.BaseUrl + "/#/review");
    }

    [McpServerTool(Name = "find_product_listing", Title = "Find a garment's shop photos", Idempotent = true),
     Description("Looks for a garment's product listing and its photos in the background. Without a link Cloakroom tries free sources only: the retailer's own site search and archive.org, using the brand and retailer it knows. When there's no link, use your own web search to find the exact product page and pass it as product_url (it counts as confirmed), or pass the link the person gave. allow_web_search=true also lets Cloakroom run its own paid web search as a last resort; pass it only when the person explicitly asks Cloakroom to search the web. A listing it's sure of applies its photo and labels automatically (never over fields the person set). When several candidates fit, nothing is applied: check get_garment for listingStatus and ask the open question. Pass a request_id and reuse it on retries.")]
    public async Task<string> Find(Guid garment_id, string? product_url = null, string? request_id = null, bool allow_web_search = false, CancellationToken ct = default)
    {
        var job = await listings.FindAsync(garment_id, product_url, request_id is null ? null : $"mcp:{request_id}", allow_web_search, ct);
        return McpSetup.Result(new
        {
            jobId = job.Id,
            garment = await garments.DetailAsync(garment_id),
            next = "Call get_garment in a few seconds. listingStatus becomes found, question (ask the person) or not-found (ask for the brand or link).",
        }, links.Garment(garment_id), garment_id);
    }

    [McpServerTool(Name = "use_listing_photo", Title = "Use the shop's photo", Idempotent = true),
     Description("Shows the shop's product photo as the garment's image. Cloakroom then cuts it out like other catalog photos and swaps the cutout in on its own. Pass asset_id from listingImages to pick a specific one, or leave it out for the first. The person's own photo is kept.")]
    public async Task<string> UseListingPhoto(Guid garment_id, Guid? asset_id = null)
    {
        await listings.UseListingPhotoAsync(garment_id, asset_id);
        return McpSetup.Result(await garments.DetailAsync(garment_id), links.Garment(garment_id), garment_id);
    }

    [McpServerTool(Name = "use_my_photo", Title = "Use my own photo", Idempotent = true),
     Description("Switches the garment's image back to the person's own photo. The shop's photos stay available.")]
    public async Task<string> UseMyPhoto(Guid garment_id)
    {
        await listings.UseMyPhotoAsync(garment_id);
        return McpSetup.Result(await garments.DetailAsync(garment_id), links.Garment(garment_id), garment_id);
    }

    private static object Imported(ImportedGarment g) => new { g.Id, g.Name, url = g.Link, g.Duplicate };
}

[McpServerToolType]
public sealed class OutfitTools(OutfitService outfits, TodayService today, LinkBuilder links, GarmentLooksService pieceLooks)
{
    private string Page(string route) => $"{links.BaseUrl}/#/{route}";
    private async Task<string> OutfitAsync(Guid id) => McpSetup.Result(await outfits.GetAsync(id), links.Outfit(id), id);

    [McpServerTool(Name = "today", ReadOnly = true, Title = "Today's outfit"),
     Description("Suggests one outfit for today using the person's city forecast (or a stated seasonal assumption), occasion and preferences, plus their next actions. Change seed for a different look.")]
    public async Task<string> Today(string? occasion = null, int seed = 0) => McpSetup.Result(await today.TodayAsync(occasion, seed), Page(""));

    [McpServerTool(Name = "suggest_outfits", ReadOnly = true, Title = "Suggest outfits"),
     Description("Generates complete looks from the person's wardrobe for an occasion (casual, errands, work-from-home, work, business, date, social, dinner-party, winter-day, formal, wedding, outdoor, travel) or an activity that needs specialty clothes (hiking, climbing, running, gym, swim, ski, cycling, yoga, tennis). Activity looks list missingItems for kit the person doesn't own yet. locked: garment ids to keep. use_weather: factor in today's forecast.")]
    public async Task<string> Suggest(string occasion = "casual", List<Guid>? locked = null, bool use_weather = true, int seed = 0, int count = 3) =>
        McpSetup.Result(await outfits.GenerateAsync(new GenerateInput(occasion, locked, seed, count, use_weather), rerank: false), Page("ideas"));

    [McpServerTool(Name = "style_piece", ReadOnly = true, Title = "Style a piece"),
     Description("Builds up to three complete outfits around one garment, the same \"Ways to wear it\" looks as its page in the app, dressed for today's weather. Companions don't repeat across looks where the wardrobe allows. occasion: defaults to the person's usual one for today. avoid: companion garment ids already suggested, for a fresh set. Also lists the saved outfits that include the piece.")]
    public async Task<string> StylePiece(Guid garment_id, string? occasion = null, List<Guid>? avoid = null) =>
        McpSetup.Result(await pieceLooks.LooksAsync(garment_id, occasion, avoid, 0), links.Garment(garment_id), garment_id);

    [McpServerTool(Name = "list_outfits", ReadOnly = true, Title = "List outfits"), Description("Lists saved outfits, optionally by occasion or favorites.")]
    public async Task<string> List(string? occasion = null, bool favorites = false) =>
        McpSetup.Items(await outfits.ListAsync(occasion, favorites ? true : null), Page("outfits"), links.Outfit);

    [McpServerTool(Name = "get_outfit", ReadOnly = true, Title = "Get outfit"), Description("Gets a saved outfit with its wear history.")]
    public async Task<string> Get(Guid id) => await OutfitAsync(id);

    [McpServerTool(Name = "save_outfit", Title = "Save outfit"),
     Description("Saves a new outfit from garment ids. Slots are inferred from categories when omitted.")]
    public async Task<string> Save(List<Guid> garment_ids, string? name = null, string? occasion = null, List<Guid>? locked = null)
    {
        var o = await outfits.CreateAsync(new OutfitInput(name, occasion,
            garment_ids.Select(g => new OutfitSlot { GarmentId = g, Locked = locked?.Contains(g) == true }).ToList(), null, null, "stylist", null));
        return await OutfitAsync(o.Id);
    }

    [McpServerTool(Name = "swap_outfit_piece", Title = "Swap outfit piece"),
     Description("Swaps the garment in one slot of a saved outfit, keeping the rest. Pass expected_version from get_outfit. A look can hold several accessories: at most one watch, watch band, belt, tie, hat or pair of sunglasses (a watch band only goes on a watch it fits), up to 3 necklaces, bracelets or rings, and 6 accessories in all. To swap one specific accessory, pass its garment id as replace; without replace, a new accessory is added if there's room for its kind, otherwise it replaces one of the same kind.")]
    public async Task<string> Swap(Guid outfit_id, string slot, Guid garment_id, int? expected_version = null, Guid? replace = null) =>
        await OutfitAsync((await outfits.SwapAsync(outfit_id, slot, garment_id, expected_version, replace)).Id);

    [McpServerTool(Name = "update_outfit", Title = "Update outfit", Idempotent = true), Description("Renames, re-tags or favorites an outfit.")]
    public async Task<string> Update(Guid id, string? name = null, string? occasion = null, bool? favorite = null, int? expected_version = null) =>
        await OutfitAsync((await outfits.UpdateAsync(id, new OutfitInput(name, occasion, null, favorite, null, null, expected_version))).Id);

    [McpServerTool(Name = "delete_outfit", Title = "Delete outfit", Destructive = true),
     Description("Deletes a saved outfit. Wear history stays. Pass confirm=true only after the person confirms.")]
    public async Task<string> Delete(Guid id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Result(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." }, links.Outfit(id), id);
        await outfits.DeleteAsync(id);
        return McpSetup.Result(new { deleted = true }, Page("outfits"), id);
    }

    [McpServerTool(Name = "log_wear", Title = "Log that an outfit was worn"),
     Description("Marks a saved outfit as worn on a date (default today), with an optional 1-5 rating.")]
    public async Task<string> Wore(Guid outfit_id, DateOnly? date = null, int? rating = null, string? notes = null)
    {
        var w = await outfits.WoreItAsync(outfit_id, new WearInput(date, rating, notes));
        return McpSetup.Result(new { logged = true, wearId = w.Id, outfitId = outfit_id, w.Date }, links.Outfit(outfit_id), w.Id);
    }

    [McpServerTool(Name = "wear_history", ReadOnly = true, Title = "Wear history"), Description("Lists what was worn between two dates (default last 60 days).")]
    public async Task<string> History(DateOnly? from = null, DateOnly? to = null) =>
        McpSetup.Items(await outfits.HistoryAsync(from, to), Page("worn"), _ => Page("worn"));

    [McpServerTool(Name = "discover_pairings", ReadOnly = true, Title = "Discover pairings"),
     Description("Suggests looks built on pieces the person rated well, using pairings not yet logged together.")]
    public async Task<string> Discover() => McpSetup.Result(await outfits.DiscoverAsync(), Page("discover"));

    [McpServerTool(Name = "wardrobe_gaps", ReadOnly = true, Title = "Wardrobe gaps"),
     Description("Finds gaps that stop the person dressing for occasions they care about, prioritizing gaps that block saved outfits.")]
    public async Task<string> Gaps() => McpSetup.Result(await today.GapsAsync(), Page("gaps"));

    [McpServerTool(Name = "decide_gap", Title = "Decide on a gap", Idempotent = true),
     Description("Records the person's decision on a gap: own-it, keep-looking or skip.")]
    public async Task<string> DecideGap(string key, string decision)
    {
        await today.DecideGapAsync(key, decision);
        return McpSetup.Result(new { key, decision }, Page("gaps"));
    }
}

[McpServerToolType]
public sealed class TripTools(TripService trips, CloakroomDb db, CurrentAccount current, LinkBuilder links)
{
    private PackingListService Lists => new(db, current, trips);
    private string ListLink(Guid id) => $"{links.BaseUrl}/#/packing-lists/{id}";
    private async Task<string> TripAsync(Guid id, Trip? trip = null) => McpSetup.Result(await trips.GetAsync(id, trip), links.Trip(trip?.Id ?? id), trip?.Id ?? id);

    [McpServerTool(Name = "list_trips", ReadOnly = true, Title = "List trips"), Description("Lists trips with packing progress.")]
    public async Task<string> List() => McpSetup.Items(await trips.ListAsync(), $"{links.BaseUrl}/#/trips", links.Trip);

    [McpServerTool(Name = "get_trip", ReadOnly = true, Title = "Get trip"),
     Description("Gets a trip with its day-by-day outfits, packing list and the next question to ask (nextQuestion). days lists each day's day, date, place, summary, isForecast, high, low, precipChance and label. When isForecast is false the day is too far out for a forecast: present it with its label (for example \"Typical for late June\") as typical weather, never as a forecast.")]
    public async Task<string> Get(Guid id) => await TripAsync(id);

    [McpServerTool(Name = "create_trip", Title = "Create trip"),
     Description("Starts a packing plan. Ask where they're going and how many days in each place, then pass stops in order, e.g. [{place: \"Chicago\", days: 2, activities: [\"business meetings\"]}, {place: \"Denver\", days: 3, activities: [\"hiking\", \"running\"]}]. Each stop gets its own weather. Ask about activities per stop, including ones that need specialty clothes (hiking, climbing, running, gym, swimming or beach, skiing, cycling, yoga, tennis). Then ask the remaining nextQuestion items one at a time, call update_trip, and generate_packing_list.")]
    public async Task<string> Create(List<StopInput>? stops = null, DateOnly? start_date = null, string? name = null, string? destination = null, DateOnly? end_date = null) =>
        await TripAsync(Guid.Empty, await trips.CreateAsync(new TripInput(name, destination, start_date, end_date, null, null, null, null, null, null, stops)));

    [McpServerTool(Name = "update_trip", Title = "Update trip", Idempotent = true),
     Description("Updates trip details. stops replaces the whole itinerary (place, days and activities per place, in order); activities per stop include business meetings, wedding, dinners out, sightseeing, nights out, hiking, climbing, running, gym, swimming or beach, skiing, cycling, yoga, tennis. Also dress_code, walking (a little / some / lots), luggage (backpack / carry-on / checked bag), laundry. Pass expected_version from get_trip.")]
    public async Task<string> Update(Guid id, List<StopInput>? stops = null, DateOnly? start_date = null, string? dress_code = null, string? walking = null,
        string? luggage = null, bool? laundry = null, int? expected_version = null) =>
        await TripAsync(id, await trips.UpdateAsync(id, new TripInput(null, null, start_date, null, null, dress_code, walking, luggage, laundry, expected_version, stops)));

    [McpServerTool(Name = "generate_packing_list", Title = "Generate packing list"),
     Description("Suggests outfits per day or event using each stop's forecast (or seasonal weather beyond 16 days), reusing pieces, plus a checklist. Activities get their own looks, and specialty kit the person doesn't own comes back as missing entries. Keeps pinned, manually added and already packed items.")]
    public async Task<string> Generate(Guid id) => await TripAsync(id, await trips.GenerateAsync(id));

    [McpServerTool(Name = "add_trip_item", Title = "Add trip item"),
     Description("Adds a garment (pinned) or a checklist item like toiletries to the trip.")]
    public async Task<string> Add(Guid id, string? label = null, Guid? garment_id = null, int? day = null) =>
        await TripAsync(id, await trips.AddEntryAsync(id, new TripEntryInput(label, garment_id, day, null, null)));

    [McpServerTool(Name = "set_trip_item", Title = "Pack, pin or substitute a trip item", Idempotent = true),
     Description("Marks an item packed or unpacked, pins it, or substitutes another garment.")]
    public async Task<string> Set(Guid id, Guid entry_id, bool? packed = null, bool? pinned = null, Guid? substitute_garment_id = null) =>
        await TripAsync(id, await trips.UpdateEntryAsync(id, entry_id, packed, pinned, substitute_garment_id));

    [McpServerTool(Name = "list_packing_lists", ReadOnly = true, Title = "List packing lists"),
     Description("Lists the person's reusable packing lists, like \"Beach weekend\" or \"Ski kit\", with how many items each has.")]
    public async Task<string> ListPackingLists()
    {
        var lists = await db.Set<PackingList>().AsNoTracking().OrderBy(l => l.Name).Select(l => new { l.Id, l.Name, items = l.Items.Count }).ToListAsync();
        return McpSetup.Items(lists.Select(l => new { l.Id, l.Name, l.items }), $"{links.BaseUrl}/#/packing-lists", ListLink);
    }

    [McpServerTool(Name = "get_packing_list", ReadOnly = true, Title = "Get packing list"),
     Description("Gets a reusable packing list with its items (label, quantity, activity, garmentId) and version.")]
    public async Task<string> GetPackingList(Guid id) => ListJson(id, await Lists.GetAsync(id));

    [McpServerTool(Name = "save_packing_list", Title = "Save packing list"),
     Description("Saves a reusable packing list. Either pass name and items [{label, quantity?, activity?, garmentId?}] to write a new list, or pass trip_id and name to save that trip's current packing list for next time. Only save when the person asks.")]
    public async Task<string> SavePackingList(string name, List<PackingListItemInput>? items = null, Guid? trip_id = null)
    {
        var list = trip_id is { } t
            ? await Lists.SaveFromTripAsync(t, new SaveAsListInput(name))
            : await Lists.CreateAsync(new PackingListInput(name, items ?? [], null));
        return ListJson(list.Id, list);
    }

    [McpServerTool(Name = "update_packing_list", Title = "Update packing list", Idempotent = true),
     Description("Renames a packing list or replaces its items. items replaces the whole list: pass every item to keep, with id for existing ones. Pass expected_version from get_packing_list.")]
    public async Task<string> UpdatePackingList(Guid id, string? name = null, List<PackingListItemInput>? items = null, int? expected_version = null) =>
        ListJson(id, await Lists.UpdateAsync(id, new PackingListInput(name, items, expected_version)));

    [McpServerTool(Name = "delete_packing_list", Title = "Delete packing list", Destructive = true),
     Description("Deletes a reusable packing list. Trips it was applied to keep their items. Pass confirm=true only after the person confirms.")]
    public async Task<string> DeletePackingList(Guid id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Result(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." }, ListLink(id), id);
        await Lists.DeleteAsync(id);
        return McpSetup.Result(new { deleted = true }, $"{links.BaseUrl}/#/packing-lists", id);
    }

    [McpServerTool(Name = "apply_packing_list", Title = "Add a packing list to a trip", Idempotent = true),
     Description("Adds a saved packing list's items to a trip. Items already on the trip aren't added twice. Returns added, duplicates and skipped (pieces that were archived or deleted) plus the updated trip.")]
    public async Task<string> ApplyPackingList(Guid trip_id, Guid list_id) => McpSetup.Result(await Lists.ApplyAsync(trip_id, list_id), links.Trip(trip_id), trip_id);

    private string ListJson(Guid id, object list) =>
        McpSetup.Result(new { list }, ListLink(id), id);

}

[McpServerToolType]
public sealed class SizingTools(SizingService sizing, StylistService stylist, LinkBuilder links, CurrentAccount current)
{
    private string SizesUrl => $"{links.BaseUrl}/#/sizes";

    [McpServerTool(Name = "list_sizes", ReadOnly = true, Title = "List verified sizes"),
     Description("Lists the person's verified sizes by slot: pieces marked as fitting well, sizes they entered, sizes that didn't fit, and saved measurements.")]
    public async Task<string> List() => McpSetup.Result(await sizing.ListAsync(), SizesUrl);

    [McpServerTool(Name = "size_advice", ReadOnly = true, Title = "Size advice"),
     Description("Use when the person is buying something new. Suggests a size for a brand and kind of piece (e.g. shirt, jeans, running shoes) from what has fit them well, with confidence, evidence, sizes that didn't fit, and relevant measurements. Say plainly when the evidence is from other brands.")]
    public async Task<string> Advice(string category, string? brand = null) => McpSetup.Result(await sizing.AdviseAsync(brand, category), SizesUrl);

    [McpServerTool(Name = "add_size", Title = "Add a verified size"),
     Description("Records a size the person knows, for a piece that isn't in the wardrobe. fit is good (default), small or large.")]
    public async Task<string> Add(string category, string size, string? brand = null, string fit = "good", string? notes = null) =>
        McpSetup.Result(await sizing.AddAsync(new SizeInput(category, brand, size, fit, notes)), SizesUrl);

    [McpServerTool(Name = "delete_size", Title = "Delete a size", Destructive = true),
     Description("Deletes a size the person entered by hand (entryId from list_sizes). Pass confirm=true only after the person confirms.")]
    public async Task<string> Delete(Guid entry_id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Result(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." }, SizesUrl, entry_id);
        await sizing.DeleteAsync(entry_id);
        return McpSetup.Result(new { deleted = true }, SizesUrl, entry_id);
    }

    [McpServerTool(Name = "update_measurements", Title = "Update measurements", Idempotent = true),
     Description("Replaces the person's saved body measurements, e.g. [{name: \"neck\", value: \"15.5 in\"}]. Names: height, weight, neck, chest, sleeve, shoulder, waist, hips, inseam, shoe size, foot length, head, wrist. Height and weight matter most for try-on previews, which draw the person at their size; send every measurement to keep, since this replaces the list.")]
    public async Task<string> Measurements(List<Measurement> measurements) =>
        McpSetup.Result(await stylist.UpdateProfileAsync(new ProfileInput(null, null, null, null, null, null, null, measurements)), SizesUrl, current.Id);
}

[McpServerToolType]
public sealed class LookTools(GarmentService garments, OutfitService outfits, VisualizerService visualizer, CloakroomDb db, LinkBuilder links)
{
    [McpServerTool(Name = "similar_garments", ReadOnly = true, Title = "Similar garments"),
     Description("Finds the pieces in the person's wardrobe closest to one garment (same slot), with the reasons they're similar or different. Use it to compare similar shirts, patterns or accessories side by side.")]
    public async Task<string> Similar(Guid garment_id, int count = 3) => McpSetup.Result(await garments.SimilarAsync(garment_id, count), links.Garment(garment_id), garment_id);

    [McpServerTool(Name = "related_outfits", ReadOnly = true, Title = "Related outfits"),
     Description("For a saved outfit, lists other saved outfits that share pieces with it and new looks one swap away.")]
    public async Task<string> Related(Guid outfit_id) => McpSetup.Result(await outfits.RelatedAsync(outfit_id), links.Outfit(outfit_id), outfit_id);

    [McpServerTool(Name = "outfit_ideas", ReadOnly = true, Title = "Outfit ideas by category"),
     Description("One look per category for today's weather: casual, errands, work-from-home, work, date, social, dinner-party, winter-day, formal. Pass occasions to limit the categories, and a different seed for other looks.")]
    public async Task<string> Ideas(List<string>? occasions = null, int seed = 0) => McpSetup.Result(await outfits.IdeasAsync(seed, occasions?.ToArray()), $"{links.BaseUrl}/#/ideas");

    [McpServerTool(Name = "list_portraits", ReadOnly = true, Title = "List portraits"),
     Description("Lists the photos of the person they've saved for previews, each with its view (front, three-quarter, side, back or face), plus earlier previews and whether try-on is available.")]
    public async Task<string> Portraits()
    {
        var portraits = PortraitViews.Ordered(await db.Media.AsNoTracking().Where(m => m.Kind == "portrait").ToListAsync())
            .Select(m => new { portraitId = m.Id, view = PortraitViews.Of(m.View), image = links.Media(m.Id), m.CreatedAt });
        var previews = JsonSerializer.SerializeToNode(await visualizer.ListAsync(), McpJson.Options);
        if (previews?["items"] is JsonArray items)
            foreach (var item in items.OfType<JsonObject>())
                if (item["id"] is JsonValue raw && raw.TryGetValue<string>(out var text) && Guid.TryParse(text, out var previewId)) item["url"] = links.Visualization(previewId);
        return McpSetup.Result(new { portraits, previews }, links.Visualize());
    }

    [McpServerTool(Name = "visualize_outfit", Title = "See an outfit on me", Idempotent = true),
     Description("Makes a preview of up to 12 saved garments on the person: pass the whole look, accessories included. mode=board puts their full-length photo closest to view beside the pieces. mode=tryon makes an AI image of them wearing the pieces from view, faithful to all their portraits, and only works when list_portraits says it's available. A try-on is drawn once; redraw_visualization draws it again with what's off. Always pass a request_id and reuse it on retries. The result is ready when get_visualization reports status=ready.")]
    public async Task<string> Visualize(List<Guid> garment_ids, string request_id, string mode = "board",
        [Description("The angle to see them from: front, three-quarter, side, back, or walking (try-on only). Defaults to front.")] string? view = null,
        [Description("A full-length portrait to use for a look board instead of the one closest to view. Optional.")] Guid? portrait_id = null)
    {
        var v = await visualizer.CreateAsync(new VisualizeInput(portrait_id, garment_ids, mode, $"mcp:{request_id}", view));
        return McpSetup.Result(await visualizer.GetAsync(v.Id), links.Visualization(v.Id), v.Id);
    }

    [McpServerTool(Name = "redraw_visualization", Title = "Draw a try-on again", Idempotent = true),
     Description("Draws a try-on preview again as a new preview with the same photo, pieces and view. A try-on is drawn once, so use this when the person says it's off; pass note with what's off in their words (e.g. \"too tall\", \"gloves missing\"). Always pass a request_id and reuse it on retries. Look boards can't be drawn again.")]
    public async Task<string> Redraw(Guid id, string request_id,
        [Description("What's off about the earlier try-on, up to 300 characters. Optional.")] string? note = null)
    {
        var v = await visualizer.RedrawAsync(id, note, $"mcp:{request_id}");
        return McpSetup.Result(await visualizer.GetAsync(v.Id), links.Visualization(v.Id), v.Id);
    }

    [McpServerTool(Name = "get_visualization", ReadOnly = true, Title = "Get preview"), Description("Gets a preview's status, image and notes.")]
    public async Task<string> GetVisualization(Guid id) => McpSetup.Result(await visualizer.GetAsync(id), links.Visualization(id), id);

    [McpServerTool(Name = "delete_visualization", Title = "Delete preview", Destructive = true),
     Description("Deletes a preview image. The portrait stays. Pass confirm=true only after the person confirms.")]
    public async Task<string> DeleteVisualization(Guid id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Result(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." }, links.Visualization(id), id);
        await visualizer.DeleteAsync(id);
        return McpSetup.Result(new { deleted = true }, links.Visualize(), id);
    }
}

[McpServerToolType]
public sealed class ShareTools(ShareService shares, CloakroomDb db, LinkBuilder links)
{
    private string ResourceUrl(string type, Guid id) => type == "outfit" ? links.Outfit(id) : links.Trip(id);

    [McpServerTool(Name = "list_shares", ReadOnly = true, Title = "List shares"),
     Description("Lists the outfits and packing lists the person has shared (with share ids for revoke_share) and the ones others have shared with them.")]
    public async Task<string> List()
    {
        var result = JsonSerializer.SerializeToNode(new { sharedByMe = await shares.MineAsync(), sharedWithMe = await shares.WithMeAsync() }, McpJson.Options)!;
        foreach (var item in new[] { result["sharedByMe"], result["sharedWithMe"] }.OfType<JsonArray>().SelectMany(a => a.OfType<JsonObject>()))
            if (item["link"] is JsonValue link) item["url"] = link.GetValue<string>();
        return McpSetup.Result(result, $"{links.BaseUrl}/#/settings");
    }

    [McpServerTool(Name = "share_item", Title = "Share an outfit or packing list", Idempotent = true),
     Description("Gives one other household member a read-only view of one outfit or packing list, and the photos of the pieces in it. type: outfit or trip. email: the household member's email. Only call after the person asks to share it with that person.")]
    public async Task<string> Share(string type, Guid id, string email)
    {
        var result = JsonSerializer.SerializeToNode(await shares.ShareAsync(type, id, email), McpJson.Options)!.AsObject();
        var normalized = email.Trim().ToLowerInvariant();
        var shareId = await db.Shares.AsNoTracking()
            .Where(s => s.ResourceId == id && s.RevokedAt == null && db.Accounts.Any(a => a.Id == s.GranteeId && a.Email == normalized))
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync();
        result["shareId"] = shareId;
        result["resourceId"] = id;
        return McpSetup.Result(result, ResourceUrl(type, id), shareId ?? id);
    }

    [McpServerTool(Name = "revoke_share", Title = "Stop sharing", Destructive = true, Idempotent = true),
     Description("Stops a share (share id from list_shares sharedByMe). The other person loses access immediately.")]
    public async Task<string> Revoke(Guid share_id)
    {
        await shares.RevokeAsync(share_id);
        return McpSetup.Result(new { revoked = true }, $"{links.BaseUrl}/#/settings", share_id);
    }

    [McpServerTool(Name = "get_shared_item", ReadOnly = true, Title = "Get a shared outfit or packing list"),
     Description("Gets an outfit or packing list someone shared with the person (type and resourceId from list_shares sharedWithMe). It's read-only.")]
    public async Task<string> Get(string type, Guid id) => McpSetup.Result(type switch
    {
        "outfit" => await shares.SharedOutfitAsync(id),
        "trip" => await shares.SharedTripAsync(id),
        _ => throw new ServiceException("Use type outfit or trip."),
    }, links.Shared(type, id), id);
}
