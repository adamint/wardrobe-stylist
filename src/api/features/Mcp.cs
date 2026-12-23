using System.ComponentModel;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cloakroom.Api;

public static class McpSetup
{
    public const string Instructions = """
        Cloakroom is the signed-in person's private wardrobe. Every tool acts only on that person's records.
        Workflow rules:
        - Intake: when the person shares a garment photo, call add_garment_from_photo with a fresh request_id. Reuse the same request_id when retrying so you never create a duplicate garment. Pass what the person said about the piece as details in their own words (brand, where and when they bought it, size, colour), and a product link they gave as product_url. Their words count as confirmed labels.
        - Sizes: Cloakroom keeps track of every piece's size. When adding pieces, ask the person for each piece's size if it isn't known (from what they said, a tag photo or the order) and pass it as size. Pass size with add_garments_from_order whenever the order email shows it. get_garment shows sizeQuestion while a draft still needs one; record the answer with answer_size_question, including fit when they say how it fits. Never guess a size from a shop's product page: it lists every size.
        - Processing runs in the background. Check get_garment until processing finishes, then show the proposed labels and ask about anything listed in unknownFields.
        - Shop photos: a garment's photo from its real product listing is preferred over the person's own photo. Cloakroom tries free sources first: the product link, the retailer's own site search and archived pages on archive.org, using what it already knows (brand, retailer). When those find nothing it asks "Do you have the product link, an order email, or a tag photo?". get_garment shows listingStatus, listingNote and that question. When a garment has no product link, first use your own web search to find the product page, check it matches with the person, and pass it as product_url to find_product_listing; or ask the person for the link, an order email or a tag photo. Cloakroom's own web search costs money: pass allow_web_search=true only when the person explicitly asks Cloakroom to search the web for it. use_my_photo switches back to their own photo; use_listing_photo picks a shop photo.
        - Adding from a shop: when the person shares a product link, call add_garment_from_listing with a fresh request_id. If they only describe the piece, use your own web search to find the product page first, check it with them, then pass the link.
        - Adding from email: when the person asks to add things from an order email (for example "my Quince order from last spring"), search their connected email in ChatGPT, list the items you found, and get their OK before adding anything. Then call add_garments_from_order with only the item details (name, product link, image link, size, colour, price) plus the retailer, order date and order number. Never pass addresses, payment details or whole emails. When an item has no product link, use your own web search to find its product page and pass it as product_url. Reuse the same request_id when retrying.
        - Purchase research: compare visible evidence first. When there are two plausible orders, call add_purchase_evidence for each, then ask the person "Which one is yours?" and record the answer with answer_garment_question. Never guess.
        - Photos: show_photo_review returns the original and the current catalogue draft. Only call decide_photo_revision with decision=approve after the person explicitly approves that exact revision id. A superseded revision can't be approved.
        - Deleting anything needs the person's explicit confirmation in this conversation; pass confirm=true only then.
        - Sharing: share_item gives one other household member a read-only view of one outfit or packing list. Only share when the person asks, with the person they named. list_shares shows what they've shared and what's shared with them; revoke_share stops a share.
        - Every result includes a link that opens the same record in the Cloakroom app, so the person can switch between ChatGPT and the app at any point.
        - Recommend only garments returned by Cloakroom tools. Don't invent pieces.
        - Styling help matters. When the person isn't sure what to wear, call today or suggest_outfits and explain each piece's reason in plain words.
        - Trips: ask where they're going and how many days in each place, then which activities in each place. Ask about activities that need specialty clothes (hiking, climbing, running, gym, swimming, skiing, cycling) and point out kit listed as missing. Days beyond the forecast range show typical weather (label, e.g. "Typical for late June"); say so rather than calling it a forecast. Saved packing lists (list_packing_lists) can be reused: offer apply_packing_list when one fits the trip, and save_packing_list with trip_id when the person wants to keep a trip's list.
        - Similar pieces: similar_garments shows the closest pieces the person owns to one garment, side by side with reasons. Use it when they're choosing between pieces or want an alternative.
        - Ideas: outfit_ideas gives one look per everyday category (casual, errands, work from home, work, date, dinner party, winter day, formal). related_outfits finds saved looks sharing pieces and looks one swap away.
        - Seeing it on: visualize_outfit needs a portrait the person chose to share (list_portraits, or add_portrait with their photo). A look board is always available. A try-on preview needs an image provider and the person's permission; say it's an AI preview and that fit and drape can differ.
        - Sizing: when the person is buying something, call size_advice for that brand and kind of piece. Say how confident it is and whether the evidence comes from the same brand. Only mark a piece's fit when the person tells you how it fits.
        """;

    public static IServiceCollection AddCloakroomMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation { Name = "cloakroom", Title = "Cloakroom", Version = "1.0.0" };
                o.ServerInstructions = Instructions;
            })
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<WardrobeTools>()
            .WithTools<ListingTools>()
            .WithTools<OutfitTools>()
            .WithTools<TripTools>()
            .WithTools<SizingTools>()
            .WithTools<LookTools>()
            .WithTools<ShareTools>();
        return services;
    }

    public static void MapCloakroomMcp(this WebApplication app) =>
        app.MapMcp("/mcp").RequireAuthorization(p => p.AddAuthenticationSchemes(TokenAuthHandler.Scheme).RequireAuthenticatedUser());

    public static string Json(object value) => JsonSerializer.Serialize(value, McpJson.Options);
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

public sealed record PhotoInput(
    [property: Description("Download URL for the photo the person attached.")] string? download_url,
    [property: Description("File id of the attachment, if available.")] string? file_id);

[McpServerToolType]
public sealed class WardrobeTools(GarmentService garments, CloakroomDb db, CurrentAccount current, MediaStore media, LinkBuilder links, IHttpClientFactory http, StylistService stylist,
    Microsoft.Extensions.Options.IOptions<CloakroomOptions> options)
{
    [McpServerTool(Name = "whoami", ReadOnly = true, Title = "Who am I"), Description("Returns the signed-in Cloakroom account and a summary of its wardrobe.")]
    public async Task<string> WhoAmI()
    {
        var counts = await db.Garments.GroupBy(g => g.Status).Select(g => new { status = g.Key, count = g.Count() }).ToListAsync();
        return McpSetup.Json(new { current.DisplayName, current.Email, garments = counts, app = links.BaseUrl });
    }

    [McpServerTool(Name = "list_garments", ReadOnly = true, Title = "List garments"),
     Description("Lists garments. status: active (default), review (drafts waiting for review), archived or all. Optional text query, category, colour or occasion filters.")]
    public async Task<string> ListGarments(string? status = null, string? query = null, string? category = null, string? color = null, string? occasion = null) =>
        McpSetup.Json(await garments.ListAsync(status, category, query, color, occasion));

    [McpServerTool(Name = "get_garment", ReadOnly = true, Title = "Get garment"),
     Description("Gets one garment with labels, unknown fields, label suggestions, photo revisions, shop photos (imageSource, listingStatus, listingNote, listingImages), purchase evidence, open question and processing status. Set include_image to also return its current photo, which is the shop's photo when one is in use.")]
    public async Task<IEnumerable<ContentBlock>> GetGarment(Guid id, bool include_image = false)
    {
        var blocks = new List<ContentBlock> { new TextContentBlock { Text = McpSetup.Json(await garments.DetailAsync(id)) } };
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
     Description("Creates a private garment draft from a photo the person attached, then starts labeling and catalogue cleanup in the background. Pass the attachment as photo, or a direct image_url. Always pass a request_id and reuse it on retries. Optional category and name if the person said what it is. Optional details (what the person said about it, in their words), product_url and size.")]
    public async Task<string> AddGarmentFromPhoto(
        string request_id,
        PhotoInput? photo = null,
        string? image_url = null,
        [Description("Extra views of the same garment (back, label close-up).")] List<string>? extra_image_urls = null,
        string? category = null,
        string? name = null,
        [Description("What the person said about the piece, in their own words, e.g. \"Navy Quince linen shirt, bought spring 2024, size M\". Up to 1000 characters.")] string? details = null,
        [Description("The product page link, if the person gave one. Used first to find the shop's photos.")] string? product_url = null,
        [Description("The size, if known, exactly as on the tag or order (for example M, 32x30, UK 10).")] string? size = null,
        CancellationToken ct = default)
    {
        var urls = new List<string?> { photo?.download_url ?? image_url };
        urls.AddRange(extra_image_urls ?? []);
        var files = new List<UploadFile>();
        foreach (var (url, index) in urls.Where(u => !string.IsNullOrWhiteSpace(u)).Select((u, i) => (u!, i)))
        {
            files.Add(new UploadFile(await DownloadAsync(url, ct), $"chatgpt-{index}", index == 0 ? "front" : "detail"));
        }
        if (files.Count == 0)
        {
            return McpSetup.Json(new
            {
                error = "No photo was received.",
                fallback = $"Ask the person to add it in Cloakroom instead: {links.AddGarment()}, then continue with get_garment once it appears in list_garments status=review.",
            });
        }
        var (garment, existing) = await garments.CreateDraftAsync(files, $"mcp:{request_id}", category, name, ct, details, product_url, size);
        return McpSetup.Json(new
        {
            garmentId = garment.Id,
            existing,
            status = "processing",
            next = "Call get_garment in a few seconds to see proposed labels and the catalogue draft.",
            link = links.Review(garment.Id),
        });
    }

    private async Task<Stream> DownloadAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") throw new ServiceException("Photo links must use https.");
        var client = http.CreateClient("fetch");
        var max = options.Value.MaxUploadBytes;
        var tooLarge = new ServiceException($"Photos must be under {max / 1024 / 1024} MB.", 413);
        for (var hop = 0; hop < 4; hop++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                uri = next.IsAbsoluteUri ? next : new Uri(uri, next);
                if (uri.Scheme != "https") throw new ServiceException("Photo links must use https.");
                continue;
            }
            if (!response.IsSuccessStatusCode) throw new ServiceException($"Couldn't download the photo ({(int)response.StatusCode}). The link may have expired.");
            if (response.Content.Headers.ContentLength > max) throw tooLarge;
            return await BoundedRead.ReadAsync(response.Content, max, ct) ?? throw tooLarge;
        }
        throw new ServiceException("Too many redirects downloading the photo.");
    }

    [McpServerTool(Name = "update_garment_labels", Title = "Update garment labels", Idempotent = true),
     Description("Corrects or fills garment labels. Fields you set become confirmed, so later reprocessing only suggests changes. Pass expected_version from get_garment to avoid overwriting edits made elsewhere. fit records how the piece fits the person (good, small or large; empty string clears it). Pieces marked good with a size become verified sizes for size_advice.")]
    public async Task<string> UpdateLabels(Guid id, string? name = null, string? category = null, string? color = null, string? pattern = null,
        string? formality = null, List<string>? seasons = null, List<string>? occasions = null, string? brand = null, string? fabric = null,
        string? size = null, string? style_code = null, string? notes = null, string? fit = null, string? fit_notes = null, int? expected_version = null)
    {
        await garments.UpdateAsync(id, new GarmentPatch(name, category, color, pattern, formality, seasons, occasions, brand, fabric, size, style_code, notes, null, expected_version, fit, fit_notes));
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "accept_label_suggestions", Title = "Accept label suggestions", Idempotent = true),
     Description("Accepts proposed label values for the given fields after the person agrees.")]
    public async Task<string> AcceptSuggestions(Guid id, List<string> fields)
    {
        await garments.AcceptSuggestionsAsync(id, fields);
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "add_purchase_evidence", Title = "Add purchase evidence"),
     Description("Attaches purchase evidence to a garment: kind=url with a product or order link (Cloakroom checks the page), or kind=note with details the person gave (order date, SKU, merchant). Only pass evidence the person permitted. Never pass full emails, addresses or payment details. Two or more product links create a 'Which one is yours?' question.")]
    public async Task<string> AddEvidence(Guid id, string kind, string? url = null, string? notes = null, CancellationToken ct = default)
    {
        if (kind is not ("url" or "note")) throw new ServiceException("Use kind url or note. Receipt photos can be added in the app.");
        await garments.AddEvidenceAsync(id, kind, url, notes, null, ct);
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "answer_garment_question", Title = "Answer garment question", Idempotent = true),
     Description("Records the person's answer to the garment's open question. Pass an option value from identification.options (the part before |), 'none', 'skip', or a short free-text answer.")]
    public async Task<string> AnswerQuestion(Guid id, string answer)
    {
        await garments.AnswerQuestionAsync(id, answer);
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "answer_size_question", Title = "Answer size question", Idempotent = true),
     Description("Records a piece's size after the person tells you, answering get_garment's sizeQuestion (it also works on any garment). The size becomes confirmed. Optional fit: good, small or large; a good fit makes it a verified size for size_advice. Pass not_sure=true when they don't know, so Cloakroom stops asking.")]
    public async Task<string> AnswerSizeQuestion(Guid id, string? size = null, string? fit = null, bool not_sure = false)
    {
        await garments.AnswerSizeAsync(id, size, fit, not_sure);
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "select_purchase_match", Title = "Select purchase match", Idempotent = true),
     Description("Confirms which evidence item is the actual purchase, after the person chooses it.")]
    public async Task<string> SelectMatch(Guid id, Guid evidence_id)
    {
        await garments.SelectMatchAsync(id, evidence_id);
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "show_photo_review", ReadOnly = true, Title = "Show photo review"),
     Description("Shows the original photo and the latest catalogue draft for a garment, with revision ids and statuses, plus the shop's photo when it's the one in use. Use before asking the person to approve.")]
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
                    garment = g.Name,
                    current = latest is null ? null : new { revisionId = latest.Id, latest.Number, status = latest.Status, latest.Instruction, latest.Notes },
                    revisions = revisions.Select(r => new { r.Id, r.Number, r.Status, r.Instruction }),
                    approvedRevisionId = g.ApprovedRevisionId,
                    usingOriginal = g.UseOriginal,
                    imageSource = g.ImageSource,
                    listingStatus = g.ListingStatus,
                    listingNote = g.ListingNote,
                    images = shown.Count == 0 ? "No images attached." : string.Join(" ", shown.Select((label, i) => $"Image {i + 1}: the {label}.")),
                    notShown = notShown.Count == 0 ? null : $"{string.Join(" ", notShown)} Ask the person to compare them in the app.",
                    link = links.Review(id),
                }),
            },
        };
        blocks.AddRange(images);
        return blocks;
    }

    [McpServerTool(Name = "request_photo_revision", Title = "Request photo revision", Idempotent = true),
     Description("Requests a new catalogue edit in plain language, e.g. 'looser crop', 'straighten the placket', 'gently shaped instead of flat'. presentation: flat or shaped. Pass a request_id and reuse it on retries.")]
    public async Task<string> RequestRevision(Guid id, string instruction, string request_id, string? presentation = null)
    {
        var r = await garments.RequestRevisionAsync(id, instruction, presentation, $"mcp:{request_id}");
        return McpSetup.Json(new { revisionId = r.Id, r.Number, status = r.Status, next = "Call show_photo_review when it's ready.", link = links.Review(id) });
    }

    [McpServerTool(Name = "decide_photo_revision", Title = "Approve or discard photo revision", Destructive = true),
     Description("Approves or discards one specific photo revision. Only approve after the person explicitly approved this exact revision id in the conversation. decision: approve or discard.")]
    public async Task<string> DecideRevision(Guid id, Guid revision_id, string decision) =>
        McpSetup.Json(await garments.DecideRevisionAsync(id, revision_id, decision));

    [McpServerTool(Name = "use_original_photo", Title = "Use original photo", Idempotent = true),
     Description("Keeps the original photo for this garment instead of a catalogue edit.")]
    public async Task<string> UseOriginal(Guid id)
    {
        await garments.UseOriginalAsync(id);
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "save_garment", Title = "Save garment to wardrobe", Idempotent = true),
     Description("Moves a reviewed draft into the active wardrobe.")]
    public async Task<string> Save(Guid id)
    {
        await garments.SaveToWardrobeAsync(id);
        return McpSetup.Json(await garments.DetailAsync(id));
    }

    [McpServerTool(Name = "archive_garment", Title = "Archive or restore garment", Idempotent = true),
     Description("Archives a garment (hidden from suggestions, kept in history) or restores it with archived=false.")]
    public async Task<string> Archive(Guid id, bool archived = true)
    {
        await garments.SetArchivedAsync(id, archived);
        return McpSetup.Json(new { id, archived });
    }

    [McpServerTool(Name = "delete_garment", Title = "Delete garment permanently", Destructive = true),
     Description("Permanently deletes a garment and its photos. Ask first. Pass confirm=true only after the person explicitly confirms.")]
    public async Task<string> Delete(Guid id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Json(new { deleted = false, message = "Ask the person to confirm permanent deletion, then call again with confirm=true." });
        await garments.DeleteAsync(id);
        return McpSetup.Json(new { deleted = true });
    }

    [McpServerTool(Name = "add_portrait", Title = "Add a portrait"),
     Description("Saves a photo of the person, for look boards, try-on previews and colour advice. Only call this when the person shares a photo of themselves and asks to use it. It stays private and separate from garment photos.")]
    public async Task<string> AddPortrait(PhotoInput? photo = null, string? image_url = null, CancellationToken ct = default)
    {
        var url = photo?.download_url ?? image_url;
        if (string.IsNullOrWhiteSpace(url)) return McpSetup.Json(new { error = "No photo was received.", fallback = $"Ask the person to add it in Cloakroom: {links.Visualize()}" });
        var asset = await garments.StoreAsync(await DownloadAsync(url, ct), "portrait", null, ct);
        try { await db.SaveChangesAsync(ct); }
        catch
        {
            await garments.DiscardBlobsAsync([asset]);
            throw;
        }
        return McpSetup.Json(new { portraitId = asset.Id, image = links.Media(asset.Id), link = links.Visualize() });
    }

    [McpServerTool(Name = "compare_garments", ReadOnly = true, Title = "Compare garments"),
     Description("Compares two or three garments side by side and lists the fields that differ.")]
    public async Task<string> Compare(List<Guid> ids) => McpSetup.Json(await garments.CompareAsync(ids));

    [McpServerTool(Name = "get_job_status", ReadOnly = true, Title = "Get job status"), Description("Gets the status of a background processing job.")]
    public async Task<string> JobStatus(Guid job_id) =>
        McpSetup.Json(await db.Jobs.AsNoTracking().Where(j => j.Id == job_id).Select(j => new { j.Id, j.Kind, j.Status, j.Error, j.GarmentId, j.RevisionId }).FirstOrDefaultAsync()
            ?? (object)new { error = "Job not found." });

    [McpServerTool(Name = "rate_outfit", ReadOnly = true, Title = "Rate an outfit"),
     Description("Gives specific feedback on colour, pattern, silhouette, formality and weather for a set of garments or a saved outfit, with one actionable swap.")]
    public async Task<string> Rate(List<Guid>? garment_ids = null, Guid? outfit_id = null, string? occasion = null) =>
        McpSetup.Json(await stylist.RateAsync(new RateInput(garment_ids, outfit_id, occasion)));

    [McpServerTool(Name = "get_style_profile", ReadOnly = true, Title = "Get style profile"),
     Description("Gets saved colour likes and avoids, palette and style notes.")]
    public async Task<string> Profile() => McpSetup.Json(new { profile = await stylist.GetProfileAsync(), palette = await stylist.PaletteAsync() });

    [McpServerTool(Name = "remember_preference", Title = "Remember preference"),
     Description("Saves a style preference note. Only call after the person explicitly asks you to remember it.")]
    public async Task<string> Remember(string note) => McpSetup.Json(await stylist.RememberAsync(note));

    [McpServerTool(Name = "update_colors", Title = "Update colour preferences", Idempotent = true),
     Description("Updates liked colours, avoided colours and palette. Replaces each list you pass.")]
    public async Task<string> UpdateColors(List<string>? liked = null, List<string>? avoided = null, List<string>? palette = null) =>
        McpSetup.Json(await stylist.UpdateProfileAsync(new ProfileInput(liked, avoided, palette, null, null, null, null)));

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
        if (!MediaPolicy.IsWebImage(asset.ContentType)) return (null, $"is {Describe(asset.ContentType)}, which can't be shown here");
        if (asset.Size > MaxImageBytes) return (null, "is too large to show here");
        await using var stream = await media.OpenAsync(asset.BlobName);
        using var buffer = await BoundedRead.ReadAsync(stream, MaxImageBytes);
        if (buffer is null) return (null, "is too large to show here");
        return (ImageContentBlock.FromBytes(buffer.ToArray(), asset.ContentType.Split(';')[0].Trim().ToLowerInvariant()), null);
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
    string? colour = null,
    decimal? price = null,
    [property: Description("Currency code, e.g. USD or GBP.")] string? currency = null,
    int? quantity = null);

[McpServerToolType]
public sealed class ListingTools(ListingService listings, GarmentService garments, LinkBuilder links)
{
    private const string ImportNext = "Cloakroom looks for each product's shop photos in the background. Call get_garment for each new garment to check listingStatus and any open question, then ask the person to review the drafts in the app.";

    [McpServerTool(Name = "add_garment_from_listing", Title = "Add garment from a product link", Destructive = false, Idempotent = true),
     Description("Creates a private garment draft from a product page link the person shared or agreed to, using the shop's photos as its image. No photo upload is needed. Optional size and colour the person owns. Always pass a request_id and reuse it on retries. If the piece is already in the wardrobe, duplicate is true and nothing new is created.")]
    public async Task<string> AddFromListing(string product_url, string request_id, string? size = null, string? colour = null, CancellationToken ct = default)
    {
        var made = await listings.CreateFromLinksAsync([product_url], $"mcp:{request_id}", ct);
        var created = made.FirstOrDefault() ?? throw new ServiceException("That link couldn't be added.");
        if (!created.Duplicate && (size is not null || colour is not null))
        {
            // A retry with the same request_id replays the first outcome. Only fill in what that attempt didn't save, so a
            // size or colour the person has edited since isn't put back. Patched fields are confirmed, and new drafts only confirm the name.
            var saved = (await garments.FindAsync(created.Id)).ConfirmedFields;
            var newSize = size is not null && !saved.Contains("size") ? size : null;
            var newColour = colour is not null && !saved.Contains("color") ? colour : null;
            if (newSize is not null || newColour is not null)
                await garments.UpdateAsync(created.Id, new GarmentPatch(null, null, newColour, null, null, null, null, null, null, newSize, null, null, null, null, null, null));
        }
        return McpSetup.Json(new
        {
            garment = Imported(created),
            next = created.Duplicate ? "This piece is already in the wardrobe." : "Call get_garment in a few seconds to see the shop's photos and proposed labels.",
        });
    }

    [McpServerTool(Name = "add_garments_from_order", Title = "Add garments from an order", Destructive = false, Idempotent = true),
     Description("Creates garment drafts from an order the person found in their email or on a shop's site, after they agreed to the list. Pass the retailer, optional order_date (YYYY-MM-DD) and order_number, and up to 30 items with only item details. Never pass addresses, payment details or whole emails. When an item has no product link, find its product page with your own web search and pass it as product_url; Cloakroom itself only tries free sources (the retailer's site search and archive.org) and asks the person when those find nothing. Pieces already in the wardrobe come back with duplicate=true and aren't added again. Always pass a request_id and reuse it on retries.")]
    public async Task<string> AddFromOrder(string retailer, List<OrderItemInput> items, string request_id, string? order_date = null, string? order_number = null, CancellationToken ct = default)
    {
        var input = new OrderInput(retailer, order_date, order_number,
            items.Select(i => new OrderItem(i.name, i.product_url, i.image_url, i.size, i.colour, i.price, i.currency, i.quantity)).ToList(),
            $"mcp:{request_id}");
        var made = await listings.ImportOrderAsync(input, ct);
        return McpSetup.Json(new
        {
            garments = made.Select(Imported),
            added = made.Count(m => !m.Duplicate),
            alreadyInWardrobe = made.Count(m => m.Duplicate),
            next = ImportNext,
            link = links.BaseUrl + "/#/review",
        });
    }

    [McpServerTool(Name = "find_product_listing", Title = "Find a garment's shop photos", Idempotent = true),
     Description("Looks for a garment's product listing and its photos in the background. Without a link Cloakroom tries free sources only: the retailer's own site search and archive.org, using the brand and retailer it knows. When there's no link, use your own web search to find the exact product page and pass it as product_url (it counts as confirmed), or pass the link the person gave. allow_web_search=true also lets Cloakroom run its own paid web search as a last resort; pass it only when the person explicitly asks Cloakroom to search the web. Candidates are never applied without the person: check get_garment for listingStatus and the open question. Pass a request_id and reuse it on retries.")]
    public async Task<string> Find(Guid garment_id, string? product_url = null, string? request_id = null, bool allow_web_search = false, CancellationToken ct = default)
    {
        var job = await listings.FindAsync(garment_id, product_url, request_id is null ? null : $"mcp:{request_id}", allow_web_search, ct);
        return McpSetup.Json(new
        {
            jobId = job.Id,
            garment = await garments.DetailAsync(garment_id),
            next = "Call get_garment in a few seconds. listingStatus becomes found, question (ask the person) or not-found (ask for the brand or link).",
            link = links.Garment(garment_id),
        });
    }

    [McpServerTool(Name = "use_listing_photo", Title = "Use the shop's photo", Idempotent = true),
     Description("Shows the shop's product photo as the garment's image. Pass asset_id from listingImages to pick a specific one, or leave it out for the first. The person's own photo is kept.")]
    public async Task<string> UseListingPhoto(Guid garment_id, Guid? asset_id = null)
    {
        await listings.UseListingPhotoAsync(garment_id, asset_id);
        return McpSetup.Json(await garments.DetailAsync(garment_id));
    }

    [McpServerTool(Name = "use_my_photo", Title = "Use my own photo", Idempotent = true),
     Description("Switches the garment's image back to the person's own photo. The shop's photos stay available.")]
    public async Task<string> UseMyPhoto(Guid garment_id)
    {
        await listings.UseMyPhotoAsync(garment_id);
        return McpSetup.Json(await garments.DetailAsync(garment_id));
    }

    private static object Imported(ImportedGarment g) => new { g.Id, g.Name, g.Link, g.Duplicate };
}

[McpServerToolType]
public sealed class OutfitTools(OutfitService outfits, TodayService today)
{
    [McpServerTool(Name = "today", ReadOnly = true, Title = "Today's outfit"),
     Description("Suggests one outfit for today using the person's city forecast (or a stated seasonal assumption), occasion and preferences, plus their next actions. Change seed for a different look.")]
    public async Task<string> Today(string? occasion = null, int seed = 0) => McpSetup.Json(await today.TodayAsync(occasion, seed));

    [McpServerTool(Name = "suggest_outfits", ReadOnly = true, Title = "Suggest outfits"),
     Description("Generates complete looks from the person's wardrobe for an occasion (casual, errands, work-from-home, work, business, date, dinner-party, winter-day, formal, wedding, outdoor, travel) or an activity that needs specialty clothes (hiking, climbing, running, gym, swim, ski, cycling, yoga, tennis). Activity looks list missingItems for kit the person doesn't own yet. locked: garment ids to keep. use_weather: factor in today's forecast.")]
    public async Task<string> Suggest(string occasion = "casual", List<Guid>? locked = null, bool use_weather = true, int seed = 0, int count = 3) =>
        McpSetup.Json(await outfits.GenerateAsync(new GenerateInput(occasion, locked, seed, count, use_weather)));

    [McpServerTool(Name = "style_piece", ReadOnly = true, Title = "Style a piece"),
     Description("Builds complete outfits around one garment, and points out any missing slot.")]
    public async Task<string> StylePiece(Guid garment_id, string? occasion = null) => McpSetup.Json(await outfits.StylePieceAsync(garment_id, occasion));

    [McpServerTool(Name = "list_outfits", ReadOnly = true, Title = "List outfits"), Description("Lists saved outfits, optionally by occasion or favourites.")]
    public async Task<string> List(string? occasion = null, bool favorites = false) => McpSetup.Json(await outfits.ListAsync(occasion, favorites ? true : null));

    [McpServerTool(Name = "get_outfit", ReadOnly = true, Title = "Get outfit"), Description("Gets a saved outfit with its wear history.")]
    public async Task<string> Get(Guid id) => McpSetup.Json(await outfits.GetAsync(id));

    [McpServerTool(Name = "save_outfit", Title = "Save outfit"),
     Description("Saves a new outfit from garment ids. Slots are inferred from categories when omitted.")]
    public async Task<string> Save(List<Guid> garment_ids, string? name = null, string? occasion = null, List<Guid>? locked = null)
    {
        var o = await outfits.CreateAsync(new OutfitInput(name, occasion,
            garment_ids.Select(g => new OutfitSlot { GarmentId = g, Locked = locked?.Contains(g) == true }).ToList(), null, null, "stylist", null));
        return McpSetup.Json(await outfits.GetAsync(o.Id));
    }

    [McpServerTool(Name = "swap_outfit_piece", Title = "Swap outfit piece"),
     Description("Swaps the garment in one slot of a saved outfit, keeping the rest. Pass expected_version from get_outfit. A look can hold several accessories: at most one watch, belt, tie, hat or pair of sunglasses, up to 3 necklaces, bracelets or rings, and 6 accessories in all. To swap one specific accessory, pass its garment id as replace; without replace, a new accessory is added if there's room for its kind, otherwise it replaces one of the same kind.")]
    public async Task<string> Swap(Guid outfit_id, string slot, Guid garment_id, int? expected_version = null, Guid? replace = null) =>
        McpSetup.Json(await outfits.GetAsync((await outfits.SwapAsync(outfit_id, slot, garment_id, expected_version, replace)).Id));

    [McpServerTool(Name = "update_outfit", Title = "Update outfit", Idempotent = true), Description("Renames, re-tags or favourites an outfit.")]
    public async Task<string> Update(Guid id, string? name = null, string? occasion = null, bool? favorite = null, int? expected_version = null) =>
        McpSetup.Json(await outfits.GetAsync((await outfits.UpdateAsync(id, new OutfitInput(name, occasion, null, favorite, null, null, expected_version))).Id));

    [McpServerTool(Name = "delete_outfit", Title = "Delete outfit", Destructive = true),
     Description("Deletes a saved outfit. Wear history stays. Pass confirm=true only after the person confirms.")]
    public async Task<string> Delete(Guid id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Json(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." });
        await outfits.DeleteAsync(id);
        return McpSetup.Json(new { deleted = true });
    }

    [McpServerTool(Name = "log_wear", Title = "Log that an outfit was worn"),
     Description("Marks a saved outfit as worn on a date (default today), with an optional 1-5 rating.")]
    public async Task<string> Wore(Guid outfit_id, DateOnly? date = null, int? rating = null, string? notes = null)
    {
        var w = await outfits.WoreItAsync(outfit_id, new WearInput(date, rating, notes));
        return McpSetup.Json(new { logged = true, w.Date });
    }

    [McpServerTool(Name = "wear_history", ReadOnly = true, Title = "Wear history"), Description("Lists what was worn between two dates (default last 60 days).")]
    public async Task<string> History(DateOnly? from = null, DateOnly? to = null) => McpSetup.Json(await outfits.HistoryAsync(from, to));

    [McpServerTool(Name = "discover_pairings", ReadOnly = true, Title = "Discover pairings"),
     Description("Suggests looks built on pieces the person rated well, using pairings not yet logged together.")]
    public async Task<string> Discover() => McpSetup.Json(await outfits.DiscoverAsync());

    [McpServerTool(Name = "wardrobe_gaps", ReadOnly = true, Title = "Wardrobe gaps"),
     Description("Finds gaps that stop the person dressing for occasions they care about, prioritising gaps that block saved outfits.")]
    public async Task<string> Gaps() => McpSetup.Json(await today.GapsAsync());

    [McpServerTool(Name = "decide_gap", Title = "Decide on a gap", Idempotent = true),
     Description("Records the person's decision on a gap: own-it, keep-looking or skip.")]
    public async Task<string> DecideGap(string key, string decision)
    {
        await today.DecideGapAsync(key, decision);
        return McpSetup.Json(new { key, decision });
    }
}

[McpServerToolType]
public sealed class TripTools(TripService trips, CloakroomDb db, CurrentAccount current, LinkBuilder links)
{
    private PackingListService Lists => new(db, current, trips);
    private string ListLink(Guid id) => $"{links.BaseUrl}/#/packing-lists/{id}";

    [McpServerTool(Name = "list_trips", ReadOnly = true, Title = "List trips"), Description("Lists trips with packing progress.")]
    public async Task<string> List() => McpSetup.Json(await trips.ListAsync());

    [McpServerTool(Name = "get_trip", ReadOnly = true, Title = "Get trip"),
     Description("Gets a trip with its day-by-day outfits, packing list and the next question to ask (nextQuestion). days lists each day's day, date, place, summary, isForecast, high, low, precipChance and label. When isForecast is false the day is too far out for a forecast: present it with its label (for example \"Typical for late June\") as typical weather, never as a forecast.")]
    public async Task<string> Get(Guid id) => McpSetup.Json(await trips.GetAsync(id));

    [McpServerTool(Name = "create_trip", Title = "Create trip"),
     Description("Starts a packing plan. Ask where they're going and how many days in each place, then pass stops in order, e.g. [{place: \"Chicago\", days: 2, activities: [\"business meetings\"]}, {place: \"Denver\", days: 3, activities: [\"hiking\", \"running\"]}]. Each stop gets its own weather. Ask about activities per stop, including ones that need specialty clothes (hiking, climbing, running, gym, swimming or beach, skiing, cycling, yoga, tennis). Then ask the remaining nextQuestion items one at a time, call update_trip, and generate_packing_list.")]
    public async Task<string> Create(List<StopInput>? stops = null, DateOnly? start_date = null, string? name = null, string? destination = null, DateOnly? end_date = null) =>
        McpSetup.Json(await trips.GetAsync(Guid.Empty, await trips.CreateAsync(new TripInput(name, destination, start_date, end_date, null, null, null, null, null, null, stops))));

    [McpServerTool(Name = "update_trip", Title = "Update trip", Idempotent = true),
     Description("Updates trip details. stops replaces the whole itinerary (place, days and activities per place, in order); activities per stop include business meetings, wedding, dinners out, sightseeing, nights out, hiking, climbing, running, gym, swimming or beach, skiing, cycling, yoga, tennis. Also dress_code, walking (a little / some / lots), luggage (backpack / carry-on / checked bag), laundry. Pass expected_version from get_trip.")]
    public async Task<string> Update(Guid id, List<StopInput>? stops = null, DateOnly? start_date = null, string? dress_code = null, string? walking = null,
        string? luggage = null, bool? laundry = null, int? expected_version = null) =>
        McpSetup.Json(await trips.GetAsync(id, await trips.UpdateAsync(id, new TripInput(null, null, start_date, null, null, dress_code, walking, luggage, laundry, expected_version, stops))));

    [McpServerTool(Name = "generate_packing_list", Title = "Generate packing list"),
     Description("Suggests outfits per day or event using each stop's forecast (or seasonal weather beyond 16 days), reusing pieces, plus a checklist. Activities get their own looks, and specialty kit the person doesn't own comes back as missing entries. Keeps pinned, manually added and already packed items.")]
    public async Task<string> Generate(Guid id) => McpSetup.Json(await trips.GetAsync(id, await trips.GenerateAsync(id)));

    [McpServerTool(Name = "add_trip_item", Title = "Add trip item"),
     Description("Adds a garment (pinned) or a checklist item like toiletries to the trip.")]
    public async Task<string> Add(Guid id, string? label = null, Guid? garment_id = null, int? day = null) =>
        McpSetup.Json(await trips.GetAsync(id, await trips.AddEntryAsync(id, new TripEntryInput(label, garment_id, day, null, null))));

    [McpServerTool(Name = "set_trip_item", Title = "Pack, pin or substitute a trip item", Idempotent = true),
     Description("Marks an item packed or unpacked, pins it, or substitutes another garment.")]
    public async Task<string> Set(Guid id, Guid entry_id, bool? packed = null, bool? pinned = null, Guid? substitute_garment_id = null) =>
        McpSetup.Json(await trips.GetAsync(id, await trips.UpdateEntryAsync(id, entry_id, packed, pinned, substitute_garment_id)));

    [McpServerTool(Name = "list_packing_lists", ReadOnly = true, Title = "List packing lists"),
     Description("Lists the person's reusable packing lists, like \"Beach weekend\" or \"Ski kit\", with how many items each has.")]
    public async Task<string> ListPackingLists()
    {
        var lists = await db.Set<PackingList>().AsNoTracking().OrderBy(l => l.Name).Select(l => new { l.Id, l.Name, items = l.Items.Count }).ToListAsync();
        return McpSetup.Json(lists.Select(l => new { l.Id, l.Name, l.items, link = ListLink(l.Id) }));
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
        if (!confirm) return McpSetup.Json(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." });
        await Lists.DeleteAsync(id);
        return McpSetup.Json(new { deleted = true });
    }

    [McpServerTool(Name = "apply_packing_list", Title = "Add a packing list to a trip", Idempotent = true),
     Description("Adds a saved packing list's items to a trip. Items already on the trip aren't added twice. Returns added, duplicates and skipped (pieces that were archived or deleted) plus the updated trip.")]
    public async Task<string> ApplyPackingList(Guid trip_id, Guid list_id) => McpSetup.Json(await Lists.ApplyAsync(trip_id, list_id));

    private string ListJson(Guid id, object list) =>
        McpSetup.Json(new { list, link = ListLink(id) });

}

[McpServerToolType]
public sealed class SizingTools(SizingService sizing, StylistService stylist)
{
    [McpServerTool(Name = "list_sizes", ReadOnly = true, Title = "List verified sizes"),
     Description("Lists the person's verified sizes by slot: pieces marked as fitting well, sizes they entered, sizes that didn't fit, and saved measurements.")]
    public async Task<string> List() => McpSetup.Json(await sizing.ListAsync());

    [McpServerTool(Name = "size_advice", ReadOnly = true, Title = "Size advice"),
     Description("Use when the person is buying something new. Suggests a size for a brand and kind of piece (e.g. shirt, jeans, running shoes) from what has fit them well, with confidence, evidence, sizes that didn't fit, and relevant measurements. Say plainly when the evidence is from other brands.")]
    public async Task<string> Advice(string category, string? brand = null) => McpSetup.Json(await sizing.AdviseAsync(brand, category));

    [McpServerTool(Name = "add_size", Title = "Add a verified size"),
     Description("Records a size the person knows, for a piece that isn't in the wardrobe. fit is good (default), small or large.")]
    public async Task<string> Add(string category, string size, string? brand = null, string fit = "good", string? notes = null) =>
        McpSetup.Json(await sizing.AddAsync(new SizeInput(category, brand, size, fit, notes)));

    [McpServerTool(Name = "delete_size", Title = "Delete a size", Destructive = true),
     Description("Deletes a size the person entered by hand (entryId from list_sizes). Pass confirm=true only after the person confirms.")]
    public async Task<string> Delete(Guid entry_id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Json(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." });
        await sizing.DeleteAsync(entry_id);
        return McpSetup.Json(new { deleted = true });
    }

    [McpServerTool(Name = "update_measurements", Title = "Update measurements", Idempotent = true),
     Description("Replaces the person's saved body measurements, e.g. [{name: \"neck\", value: \"15.5 in\"}]. Names: neck, chest, sleeve, shoulder, waist, hips, inseam, shoe size, foot length.")]
    public async Task<string> Measurements(List<Measurement> measurements) =>
        McpSetup.Json(await stylist.UpdateProfileAsync(new ProfileInput(null, null, null, null, null, null, null, measurements)));
}

[McpServerToolType]
public sealed class LookTools(GarmentService garments, OutfitService outfits, VisualizerService visualizer, CloakroomDb db, LinkBuilder links)
{
    [McpServerTool(Name = "similar_garments", ReadOnly = true, Title = "Similar garments"),
     Description("Finds the pieces in the person's wardrobe closest to one garment (same slot), with the reasons they're similar or different. Use it to compare similar shirts, patterns or accessories side by side.")]
    public async Task<string> Similar(Guid garment_id, int count = 3) => McpSetup.Json(await garments.SimilarAsync(garment_id, count));

    [McpServerTool(Name = "related_outfits", ReadOnly = true, Title = "Related outfits"),
     Description("For a saved outfit, lists other saved outfits that share pieces with it and new looks one swap away.")]
    public async Task<string> Related(Guid outfit_id) => McpSetup.Json(await outfits.RelatedAsync(outfit_id));

    [McpServerTool(Name = "outfit_ideas", ReadOnly = true, Title = "Outfit ideas by category"),
     Description("One look per category for today's weather: casual, errands, work-from-home, work, date, dinner-party, winter-day, formal. Pass occasions to limit the categories, and a different seed for other looks.")]
    public async Task<string> Ideas(List<string>? occasions = null, int seed = 0) => McpSetup.Json(await outfits.IdeasAsync(seed, occasions?.ToArray()));

    [McpServerTool(Name = "list_portraits", ReadOnly = true, Title = "List portraits"),
     Description("Lists the photos of the person they've saved for previews, plus earlier previews and whether try-on is available.")]
    public async Task<string> Portraits()
    {
        var portraits = (await db.Media.AsNoTracking().Where(m => m.Kind == "portrait").OrderByDescending(m => m.CreatedAt).ToListAsync())
            .Select(m => new { portraitId = m.Id, image = links.Media(m.Id), m.CreatedAt });
        return McpSetup.Json(new { portraits, previews = await visualizer.ListAsync() });
    }

    [McpServerTool(Name = "visualize_outfit", Title = "See an outfit on me", Idempotent = true),
     Description("Makes a preview of up to six saved garments with one of the person's portraits. mode=board puts the photo beside the pieces. mode=tryon makes an AI try-on image and only works when list_portraits says it's available. Always pass a request_id and reuse it on retries. The result is ready when get_visualization reports status=ready.")]
    public async Task<string> Visualize(Guid portrait_id, List<Guid> garment_ids, string request_id, string mode = "board")
    {
        var v = await visualizer.CreateAsync(new VisualizeInput(portrait_id, garment_ids, mode, $"mcp:{request_id}"));
        return McpSetup.Json(await visualizer.GetAsync(v.Id));
    }

    [McpServerTool(Name = "get_visualization", ReadOnly = true, Title = "Get preview"), Description("Gets a preview's status, image and notes.")]
    public async Task<string> GetVisualization(Guid id) => McpSetup.Json(await visualizer.GetAsync(id));

    [McpServerTool(Name = "delete_visualization", Title = "Delete preview", Destructive = true),
     Description("Deletes a preview image. The portrait stays. Pass confirm=true only after the person confirms.")]
    public async Task<string> DeleteVisualization(Guid id, bool confirm = false)
    {
        if (!confirm) return McpSetup.Json(new { deleted = false, message = "Ask the person to confirm, then call again with confirm=true." });
        await visualizer.DeleteAsync(id);
        return McpSetup.Json(new { deleted = true });
    }
}

[McpServerToolType]
public sealed class ShareTools(ShareService shares)
{
    [McpServerTool(Name = "list_shares", ReadOnly = true, Title = "List shares"),
     Description("Lists the outfits and packing lists the person has shared (with share ids for revoke_share) and the ones others have shared with them.")]
    public async Task<string> List() => McpSetup.Json(new { sharedByMe = await shares.MineAsync(), sharedWithMe = await shares.WithMeAsync() });

    [McpServerTool(Name = "share_item", Title = "Share an outfit or packing list", Idempotent = true),
     Description("Gives one other household member a read-only view of one outfit or packing list, and the photos of the pieces in it. type: outfit or trip. email: the household member's email. Only call after the person asks to share it with that person.")]
    public async Task<string> Share(string type, Guid id, string email) => McpSetup.Json(await shares.ShareAsync(type, id, email));

    [McpServerTool(Name = "revoke_share", Title = "Stop sharing", Destructive = true, Idempotent = true),
     Description("Stops a share (share id from list_shares sharedByMe). The other person loses access immediately.")]
    public async Task<string> Revoke(Guid share_id)
    {
        await shares.RevokeAsync(share_id);
        return McpSetup.Json(new { revoked = true });
    }

    [McpServerTool(Name = "get_shared_item", ReadOnly = true, Title = "Get a shared outfit or packing list"),
     Description("Gets an outfit or packing list someone shared with the person (type and resourceId from list_shares sharedWithMe). It's read-only.")]
    public async Task<string> Get(string type, Guid id) => McpSetup.Json(type switch
    {
        "outfit" => await shares.SharedOutfitAsync(id),
        "trip" => await shares.SharedTripAsync(id),
        _ => throw new ServiceException("Use type outfit or trip."),
    });
}
