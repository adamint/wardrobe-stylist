using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cloakroom.Api;

// Packages the MCP server as a ChatGPT app: tool hints and status text, the widgets and the skill.
public static class McpApp
{
    public const string WidgetMimeType = "text/html;profile=mcp-app";
    public const string PhotoReviewUri = "ui://widget/photo-review.html";
    public const string CardsUri = "ui://widget/cards.html";
    public const string PackingListUri = "ui://widget/packing-list.html";

    // The skill, also docs/chatgpt/skills/cloakroom/SKILL.md (a test keeps them equal). ChatGPT may only read the
    // first 512 characters of the server instructions, so the first paragraph stands on its own.
    public const string Skill = """
        Cloakroom is the person's private wardrobe. Recommend only pieces Cloakroom tools return. Read before you write: fetch the record, show it, then act. Ask one short question when something is missing. Changes need the person's explicit OK in this chat on the exact version you showed; found labels and passed photos apply on their own. Results carry an id and a url; share the url so they can open the same record in the Cloakroom app. If a write says the record changed, show the current version and ask again.

        ## Read the request
        - Work out what they want: add a piece, find or compare pieces, choose what to wear, plan a trip, review a photo, check a size, or share something.
        - Match the pieces they name to records with list_garments or get_garment. If two records fit, show both and ask which one they mean.
        - Each color they own is its own record. When they add another color of a piece they have, add it as a new garment with the color in its name and as color. Never merge colorways.

        ## Gather evidence
        - Use Cloakroom first: get_garment, today, suggest_outfits, similar_garments, get_trip, size_advice, wear_history.
        - Use your own web search only to find a product page, and check the match with the person before passing it on.
        - Don't guess sizes, brands, colors or purchase details. Say what's missing instead.

        ## Ask the smallest question
        - Ask one question at a time: the one that unblocks the next step. Offer the choices when there are only a few ("Which one is yours?").
        - Don't ask for anything a tool can tell you.

        ## Show alternatives
        - For styling, give two or three options, a plain reason for each piece, and one swap worth trying. Show them with render_garments (pass looks); each look leads with its pieces laid out as worn.
        - For comparisons, call compare_garments, then show the pieces with render_garments.
        - For trips, show the list with render_packing_list so they can tick things off.
        - To show a look on the person themselves, call visualize_outfit with the view they ask for (front, three-quarter, side, back or walking). A try-on is drawn from all their portraits, so pass the view each photo shows to add_portrait (face for a close-up). It uses their height and weight when saved (update_measurements). It's drawn once; if they say it's off, call redraw_visualization with what's off.

        ## Get approval before writes
        - Tools that change data ask for confirmation in ChatGPT. Still say what will change before calling one.
        - Photos and found labels apply themselves: a catalog photo that passes its checks becomes the piece's photo, and labels from the photo, a tag, the listing or an order fill in, never over ones the person set. Don't ask to approve them. Say what was filled in and offer undo_autofill or use_original_photo.
        - A cleanup draft still waits for a look: show it with render_photo_review (or show_photo_review). Only call decide_photo_revision after the person approves that revision, with the revision_number and expected_version you showed.
        - Deleting needs explicit confirmation in this chat. Pass confirm=true only then.
        - Save preferences, outfits, packing lists and shares only when the person asks.
        - Labels are the exception: fill every empty label the product page or the piece itself supports in one update_garment_labels call, then say what you filled so they can correct it. Don't ask about each field, and don't change labels they set. File accessories by kind (tie, belt, glasses, sunglasses, hat, scarf, watch and so on), never just "accessory". A spare strap or bracelet for a watch is a "watch band"; say which watch it fits (brand or mm size) in its name or notes. When you find a piece's product page or order, also look for its size chart and save the owned size's own measurements (get_garment's measureGuide lists which) as measurements in update_garment_labels, only values the chart states. They help try-ons put hems and sleeve ends in the right place.

        ## Adding a piece you already processed
        - If you already read the piece from its photos, pass name, category, color and pattern (plus brand, fabric and size when a tag shows them) to add_garment_from_photo. Cloakroom then skips its own labeling.
        - If you already drew its catalog photo, pass it as catalog_photo in the same call. Cloakroom checks it like a submit_catalog_photo and makes its own only if yours is turned down.

        ## Making catalog photos
        - When a piece needs a catalog photo, or the person wants a better one, call catalog_photo_brief. It returns the prompt Cloakroom's own pipeline uses, the reference images in order, the color target and what went wrong before. Only one catalog photo is made per piece: if it says drawNeeded=false (the piece already has one, or Cloakroom is making it), don't draw.
        - The person's own photo always goes in as photo, never an image you drew; a drawn one goes in as catalog_photo. If a piece's main photo is a generated image and their real photo is a detail, fix it with use_detail_as_main_photo (up to 50 ids at a time).
        - Draw the photo with your own image tool from that prompt and those references. Take the color from the image the color target names, never from the matching piece. Keep logos, stripes, pockets, drawcords and heathered texture; no people, hands or props.
        - Pass it to submit_catalog_photo with a new request_id. Cloakroom keeps it as drawn: it only removes the background and centers it, and turns it down only for a different item or extra objects.
        - If it's turned down, fix exactly the reasons given and submit again, up to 3 times. Then call redo_catalog_photos to have Cloakroom make one.
        - To fix or replace photos, draw them yourself and submit them; Cloakroom keeps those as drawn. Don't use request_photo_revision for that, and never in a batch: it makes Cloakroom redraw with its own model, slowly and on the household's allowance.
        - Don't ask the person to approve a photo that passed. Say it's applied and offer undo (an earlier version from its history) or use_original_photo.

        ## Stay in step with the app
        - The person may change things in the app between turns. Re-read a record before changing it and pass expected_version where a tool takes one.
        - When a tool says a newer revision exists or the record changed, show the current version and ask again. Never retry with a newer version on your own.
        - Name records in plain words and give their url. Ids are for tools, not for the person.
        """;

    public static string ServerInstructions => $"{Skill}\n\n{McpSetup.Instructions}";

    public static IMcpServerBuilder WithCloakroomApp(this IMcpServerBuilder builder)
    {
        // Runs after the SDK has collected every tool, including ones added after this call.
        builder.Services.PostConfigure<McpServerOptions>(o =>
        {
            if (o.ToolCollection is { } tools)
                foreach (var tool in tools) Describe(tool.ProtocolTool);
        });
        return builder.WithTools<WidgetTools>().WithResources<CloakroomWidgets>();
    }

    private sealed record Copy(string Invoking, string Invoked, bool? Destructive = null);

    // Status text shown while a tool runs, and whether a write overwrites or removes something. A write that's
    // missing here counts as destructive, so a new tool is never presented as safer than it is.
    private static readonly Dictionary<string, Copy> Tools = new()
    {
        ["whoami"] = new("Checking your account…", "Checked your account"),
        ["list_garments"] = new("Looking through your wardrobe…", "Looked through your wardrobe"),
        ["get_garment"] = new("Opening the garment…", "Opened the garment"),
        ["add_garment_from_photo"] = new("Adding the piece…", "Added the piece", false),
        ["update_garment_labels"] = new("Updating labels…", "Updated labels", true),
        ["accept_label_suggestions"] = new("Accepting suggestions…", "Accepted suggestions", true),
        ["undo_autofill"] = new("Putting labels back…", "Put labels back", true),
        ["add_purchase_evidence"] = new("Adding purchase evidence…", "Added purchase evidence", false),
        ["answer_garment_question"] = new("Saving your answer…", "Saved your answer", false),
        ["answer_size_question"] = new("Saving the size…", "Saved the size", false),
        ["select_purchase_match"] = new("Saving the purchase match…", "Saved the purchase match", false),
        ["show_photo_review"] = new("Fetching the photos…", "Fetched the photos"),
        ["request_photo_revision"] = new("Requesting a new edit…", "Requested a new edit", false),
        ["redo_catalog_photos"] = new("Making new catalog photos…", "Started new catalog photos", false),
        ["catalog_photo_brief"] = new("Gathering the photo brief…", "Got the photo brief"),
        ["submit_catalog_photo"] = new("Checking the photo…", "Checked the photo", false),
        ["use_detail_as_main_photo"] = new("Switching to the real photos…", "Switched to the real photos", false),
        ["decide_photo_revision"] = new("Saving your photo decision…", "Saved your photo decision", true),
        ["use_original_photo"] = new("Switching to the original photo…", "Using the original photo", true),
        ["save_garment"] = new("Saving to your wardrobe…", "Saved to your wardrobe", false),
        ["archive_garment"] = new("Updating the garment…", "Updated the garment", true),
        ["delete_garment"] = new("Deleting the garment…", "Deleted the garment", true),
        ["add_portrait"] = new("Saving your portrait…", "Saved your portrait", false),
        ["compare_garments"] = new("Comparing pieces…", "Compared pieces"),
        ["get_job_status"] = new("Checking progress…", "Checked progress"),
        ["rate_outfit"] = new("Looking at the outfit…", "Looked at the outfit"),
        ["get_style_profile"] = new("Fetching your style profile…", "Fetched your style profile"),
        ["remember_preference"] = new("Remembering that…", "Remembered that", false),
        ["update_colors"] = new("Updating color preferences…", "Updated color preferences", true),
        ["add_garment_from_listing"] = new("Adding from the shop…", "Added from the shop", false),
        ["add_garments_from_order"] = new("Adding the order…", "Added the order", false),
        ["find_product_listing"] = new("Looking for shop photos…", "Looked for shop photos", false),
        ["use_listing_photo"] = new("Switching to the shop's photo…", "Using the shop's photo", true),
        ["use_my_photo"] = new("Switching to your photo…", "Using your photo", true),
        ["today"] = new("Picking today's outfit…", "Picked today's outfit"),
        ["suggest_outfits"] = new("Putting outfits together…", "Put outfits together"),
        ["style_piece"] = new("Styling the piece…", "Styled the piece"),
        ["list_outfits"] = new("Fetching your outfits…", "Fetched your outfits"),
        ["get_outfit"] = new("Opening the outfit…", "Opened the outfit"),
        ["save_outfit"] = new("Saving the outfit…", "Saved the outfit", false),
        ["swap_outfit_piece"] = new("Swapping the piece…", "Swapped the piece", true),
        ["update_outfit"] = new("Updating the outfit…", "Updated the outfit", true),
        ["delete_outfit"] = new("Deleting the outfit…", "Deleted the outfit", true),
        ["log_wear"] = new("Logging the wear…", "Logged the wear", false),
        ["wear_history"] = new("Fetching wear history…", "Fetched wear history"),
        ["discover_pairings"] = new("Finding pairings…", "Found pairings"),
        ["wardrobe_gaps"] = new("Looking for gaps…", "Looked for gaps"),
        ["decide_gap"] = new("Saving your decision…", "Saved your decision", true),
        ["list_trips"] = new("Fetching your trips…", "Fetched your trips"),
        ["get_trip"] = new("Opening the trip…", "Opened the trip"),
        ["create_trip"] = new("Creating the trip…", "Created the trip", false),
        ["update_trip"] = new("Updating the trip…", "Updated the trip", true),
        ["generate_packing_list"] = new("Planning what to pack…", "Planned what to pack", true),
        ["add_trip_item"] = new("Adding to the trip…", "Added to the trip", false),
        ["set_trip_item"] = new("Updating the packing list…", "Updated the packing list", true),
        ["list_packing_lists"] = new("Fetching packing lists…", "Fetched packing lists"),
        ["get_packing_list"] = new("Opening the packing list…", "Opened the packing list"),
        ["save_packing_list"] = new("Saving the packing list…", "Saved the packing list", false),
        ["update_packing_list"] = new("Updating the packing list…", "Updated the packing list", true),
        ["delete_packing_list"] = new("Deleting the packing list…", "Deleted the packing list", true),
        ["apply_packing_list"] = new("Adding the list to the trip…", "Added the list to the trip", false),
        ["list_sizes"] = new("Fetching your sizes…", "Fetched your sizes"),
        ["size_advice"] = new("Working out your size…", "Worked out your size"),
        ["add_size"] = new("Saving the size…", "Saved the size", false),
        ["delete_size"] = new("Deleting the size…", "Deleted the size", true),
        ["update_measurements"] = new("Updating measurements…", "Updated measurements", true),
        ["similar_garments"] = new("Finding similar pieces…", "Found similar pieces"),
        ["related_outfits"] = new("Finding related outfits…", "Found related outfits"),
        ["outfit_ideas"] = new("Gathering outfit ideas…", "Gathered outfit ideas"),
        ["list_portraits"] = new("Fetching your portraits…", "Fetched your portraits"),
        ["visualize_outfit"] = new("Making a preview…", "Made a preview", false),
        ["redraw_visualization"] = new("Drawing the try-on again…", "Drew the try-on again", false),
        ["get_visualization"] = new("Fetching the preview…", "Fetched the preview"),
        ["delete_visualization"] = new("Deleting the preview…", "Deleted the preview", true),
        ["list_shares"] = new("Fetching shares…", "Fetched shares"),
        ["share_item"] = new("Sharing…", "Shared", false),
        ["revoke_share"] = new("Stopping the share…", "Stopped the share", true),
        ["get_shared_item"] = new("Opening the shared item…", "Opened the shared item"),
        ["list_recently_deleted"] = new("Fetching recently deleted…", "Fetched recently deleted"),
        ["restore_deleted"] = new("Restoring…", "Restored", false),
        ["get_reminders"] = new("Fetching reminder settings…", "Fetched reminder settings"),
        ["update_reminders"] = new("Updating reminders…", "Updated reminders", true),
        ["render_photo_review"] = new("Preparing the photo review…", "Showed the photo review"),
        ["render_garments"] = new("Preparing the pieces…", "Showed the pieces"),
        ["render_packing_list"] = new("Preparing the packing list…", "Showed the packing list"),
    };

    // Tools that fetch pages or images from links the person or ChatGPT passes in.
    private static readonly HashSet<string> OpenWorld =
        ["add_garment_from_photo", "add_portrait", "add_garment_from_listing", "add_garments_from_order", "find_product_listing", "add_purchase_evidence", "submit_catalog_photo"];

    // Tools the widgets call directly.
    private static readonly HashSet<string> WidgetCalls =
        ["decide_photo_revision", "use_original_photo", "request_photo_revision", "set_trip_item", "render_photo_review"];

    // Fills in what ChatGPT reads from each tool. Anything a tool's attribute already says wins.
    public static void Describe(Tool tool)
    {
        Tools.TryGetValue(tool.Name, out var copy);
        var hints = tool.Annotations ??= new ToolAnnotations();
        hints.Title ??= tool.Title;
        hints.ReadOnlyHint ??= false;
        hints.DestructiveHint ??= hints.ReadOnlyHint == true ? false : copy?.Destructive ?? true;
        hints.OpenWorldHint ??= OpenWorld.Contains(tool.Name);

        var meta = tool.Meta ??= new JsonObject();
        meta["securitySchemes"] ??= new JsonArray(new JsonObject { ["type"] = "oauth2", ["scopes"] = new JsonArray(OAuth.Scope) });
        var (invoking, invoked) = copy is not null ? (copy.Invoking, copy.Invoked)
            : hints.ReadOnlyHint == true ? ("Checking Cloakroom…", "Checked Cloakroom") : ("Updating Cloakroom…", "Updated Cloakroom");
        meta["openai/toolInvocation/invoking"] ??= invoking;
        meta["openai/toolInvocation/invoked"] ??= invoked;
        if (WidgetCalls.Contains(tool.Name)) meta["openai/widgetAccessible"] ??= true;
    }

    internal static JsonObject ResourceMeta(string description, string origin)
    {
        var meta = new JsonObject
        {
            ["ui"] = new JsonObject
            {
                ["prefersBorder"] = true,
                ["csp"] = new JsonObject { ["connectDomains"] = new JsonArray(), ["resourceDomains"] = new JsonArray() },
            },
            ["openai/widgetPrefersBorder"] = true,
            ["openai/widgetDescription"] = description,
            // Lets the widgets open the record in Cloakroom.
            ["openai/widgetCSP"] = new JsonObject
            {
                ["connect_domains"] = new JsonArray(),
                ["resource_domains"] = new JsonArray(),
                ["redirect_domains"] = string.IsNullOrEmpty(origin) ? new JsonArray() : new JsonArray(origin),
            },
        };
        if (!string.IsNullOrEmpty(origin))
        {
            meta["ui"]!["domain"] = origin;
            meta["openai/widgetDomain"] = origin;
        }
        return meta;
    }
}

[McpServerResourceType]
public sealed class CloakroomWidgets(LinkBuilder links)
{
    [McpServerResource(UriTemplate = McpApp.PhotoReviewUri, Name = "photo-review", Title = "Photo review", MimeType = McpApp.WidgetMimeType),
     Description("Shows a garment's original photo beside the current catalog draft, with Approve, Keep original and Request a change.")]
    public ResourceContents PhotoReview() =>
        Html(McpApp.PhotoReviewUri, McpWidgetHtml.PhotoReview, "Shows the original photo beside the current draft with its revision number, and buttons to approve that revision, keep the original or request a change.");

    [McpServerResource(UriTemplate = McpApp.CardsUri, Name = "cards", Title = "Garment and look cards", MimeType = McpApp.WidgetMimeType),
     Description("Shows garments, outfits and suggested looks as cards with links to Cloakroom.")]
    public ResourceContents Cards() =>
        Html(McpApp.CardsUri, McpWidgetHtml.Cards, "Shows the pieces and looks as cards with photos and Open in Cloakroom links. Each look leads with its pieces laid out as worn.");

    [McpServerResource(UriTemplate = McpApp.PackingListUri, Name = "packing-list", Title = "Packing list", MimeType = McpApp.WidgetMimeType),
     Description("Shows a trip's packing list with check-off boxes.")]
    public ResourceContents PackingList() =>
        Html(McpApp.PackingListUri, McpWidgetHtml.PackingList, "Shows the trip's packing list. The person can tick items off; changes save to Cloakroom.");

    private TextResourceContents Html(string uri, string html, string description) => new()
    {
        Uri = uri,
        MimeType = McpApp.WidgetMimeType,
        Text = html,
        Meta = McpApp.ResourceMeta(description, links.BaseUrl),
    };
}

[McpServerToolType]
public sealed class WidgetTools(GarmentService garments, TripService trips, CloakroomDb db, MediaStore media, LinkBuilder links, MockupService mockups)
{
    // Photos travel to the widget inside the result's _meta (the model doesn't see it), since the widget's sandbox
    // can't send the Cloakroom sign-in cookie. Limits keep a result small enough for ChatGPT.
    private const long MaxReviewImage = 2 * 1024 * 1024;
    private const long MaxCardImage = 600 * 1024;
    private const long MaxCardImages = 4 * 1024 * 1024;
    private const int MaxGarments = 12;
    private const int MaxLooks = 6;
    private const int MaxPieces = 40;

    [McpServerTool(Name = "render_photo_review", ReadOnly = true, Title = "Show photo review card", Idempotent = true),
     McpMeta("ui", JsonValue = $$"""{"resourceUri":"{{McpApp.PhotoReviewUri}}"}"""),
     McpMeta("openai/outputTemplate", McpApp.PhotoReviewUri),
     Description("Shows the person a card with a garment's original photo beside the current catalog draft, its revision number and buttons to approve it, keep the original or request a change. The buttons call decide_photo_revision, use_original_photo and request_photo_revision with the revision and version shown, and ChatGPT still asks the person to confirm. Use it instead of show_photo_review when the person is in ChatGPT. Get the garment id from list_garments or get_garment first.")]
    public async Task<CallToolResult> PhotoReview(Guid id)
    {
        var g = await garments.FindAsync(id);
        var latest = await db.Revisions.AsNoTracking().Where(r => r.GarmentId == id)
            .Where(r => r.Status == RevisionStatus.Ready || r.Status == RevisionStatus.Approved || r.Status == RevisionStatus.Pending)
            .OrderByDescending(r => r.Number).FirstOrDefaultAsync();
        var original = await DataUriAsync(g.OriginalAssetId, MaxReviewImage);
        var draft = await DataUriAsync(latest?.AssetId, MaxReviewImage);
        var data = new
        {
            id,
            garment = g.Name,
            version = g.Version,
            revision = latest is null ? null : new { id = latest.Id, number = latest.Number, status = latest.Status, instruction = latest.Instruction, notes = latest.Notes },
            approvedRevisionId = g.ApprovedRevisionId,
            usingOriginal = g.UseOriginal,
            url = links.Review(id),
        };
        return Card(data, new JsonObject { ["original"] = original, ["draft"] = draft },
            latest is null ? "There's no catalog draft yet." : $"Showing revision {latest.Number} ({latest.Status}) beside the original. Wait for the person to choose.");
    }

    [McpServerTool(Name = "render_garments", ReadOnly = true, Title = "Show garment and look cards", Idempotent = true),
     McpMeta("ui", JsonValue = $$"""{"resourceUri":"{{McpApp.CardsUri}}"}"""),
     McpMeta("openai/outputTemplate", McpApp.CardsUri),
     Description("Shows garments, saved outfits and suggested looks as cards with photos and Open in Cloakroom links. Each look leads with a mockup of its pieces laid out as worn, without a person. Get the ids from list_garments, similar_garments, compare_garments, suggest_outfits, today or list_outfits first; this tool only displays them. looks: up to 6 unsaved looks, each {name, garment_ids, reason?, outfit_id?}. Shows at most 12 garments and 6 outfits or looks.")]
    public async Task<CallToolResult> Cards(string? title = null, List<Guid>? garment_ids = null, List<Guid>? outfit_ids = null, List<LookInput>? looks = null)
    {
        var lookList = (looks ?? []).Take(MaxLooks).ToList();
        var outfitIds = (outfit_ids ?? []).Concat(lookList.Where(l => l.outfit_id is not null).Select(l => l.outfit_id!.Value)).Distinct().Take(MaxLooks).ToList();
        var outfits = await db.Outfits.AsNoTracking().Where(o => outfitIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id);
        var pieceIds = (garment_ids ?? []).Distinct().Take(MaxGarments).ToList();
        var allIds = pieceIds
            .Concat(lookList.SelectMany(l => l.garment_ids ?? []))
            .Concat(outfitIds.Where(outfits.ContainsKey).SelectMany(o => outfits[o].Items.OrderBy(i => i.Order).Select(i => i.GarmentId)))
            .Distinct().Take(MaxPieces).ToList();
        var found = await db.Garments.AsNoTracking().Where(g => allIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id);

        var images = new JsonObject();
        long budget = MaxCardImages;
        // Each look leads with its pieces laid out as worn. They come before the piece photos in the budget, since
        // they're what the person looks at first, and they're small.
        async Task<string?> MockupAsync(List<Guid> ids)
        {
            if (ids.Count < 2 || budget <= 0) return null;
            MockupService.Mockup? m;
            try { m = await mockups.RenderAsync([.. ids.Take(MockupService.MaxPieces)]); }
            catch (Exception e) when (e is not OperationCanceledException) { m = null; }
            if (m is null || m.Image.Length > Math.Min(MaxCardImage, budget)) return null;
            var key = $"mockup:{m.ETag}";
            if (images[key] is null)
            {
                var uri = $"data:image/webp;base64,{Convert.ToBase64String(m.Image)}";
                images[key] = uri;
                budget -= uri.Length;
            }
            return key;
        }

        object Piece(Guid gid) => found.TryGetValue(gid, out var g)
            ? new { id = gid, name = g.Name, category = g.Category, color = g.Color, brand = g.Brand, url = links.Garment(gid) }
            : new { id = gid, name = "Not found", category = "", color = (string?)null, brand = (string?)null, url = links.Garment(gid) };
        var lookCards = new List<object>();
        foreach (var o in (outfit_ids ?? []).Where(outfits.ContainsKey).Select(o => outfits[o]))
        {
            var ids = o.Items.OrderBy(i => i.Order).Select(i => i.GarmentId).Where(found.ContainsKey).ToList();
            lookCards.Add(new { id = o.Id, name = o.Name, reason = o.Occasion, saved = true, url = links.Outfit(o.Id), mockup = await MockupAsync(ids), pieces = ids.Select(Piece).ToList() });
        }
        foreach (var l in lookList)
        {
            var ids = (l.garment_ids is { Count: > 0 } given ? given
                : l.outfit_id is { } saved && outfits.TryGetValue(saved, out var o) ? o.Items.OrderBy(i => i.Order).Select(i => i.GarmentId).Where(found.ContainsKey).ToList() : []).Distinct().ToList();
            var url = l.outfit_id is { } oid && outfits.ContainsKey(oid) ? links.Outfit(oid)
                : ids.Count > 0 ? $"{links.BaseUrl}/#/compare?ids={string.Join(",", ids.Take(3))}" : $"{links.BaseUrl}/#/outfits";
            lookCards.Add(new { id = l.outfit_id, name = l.name ?? "Look", reason = l.reason, saved = l.outfit_id is not null, url, mockup = await MockupAsync([.. ids.Where(found.ContainsKey)]), pieces = ids.Select(Piece).ToList() });
        }

        foreach (var gid in allIds.Where(found.ContainsKey))
        {
            if (budget <= 0) break;
            var uri = await DataUriAsync(found[gid].ThumbnailAssetId ?? found[gid].DisplayAssetId, Math.Min(MaxCardImage, budget));
            if (uri is null) continue;
            images[gid.ToString()] = uri;
            budget -= uri.Length;
        }

        var data = new
        {
            title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            garments = pieceIds.Where(found.ContainsKey).Select(Piece).ToList(),
            looks = lookCards,
            missing = allIds.Where(i => !found.ContainsKey(i)).ToList(),
            url = $"{links.BaseUrl}/#/wardrobe",
        };
        return Card(data, images, "Showing the cards. Talk about the pieces by name; the person can open each one in Cloakroom.");
    }

    [McpServerTool(Name = "render_packing_list", ReadOnly = true, Title = "Show packing list", Idempotent = true),
     McpMeta("ui", JsonValue = $$"""{"resourceUri":"{{McpApp.PackingListUri}}"}"""),
     McpMeta("openai/outputTemplate", McpApp.PackingListUri),
     Description("Shows a trip's packing list as a checklist the person can tick off. Ticking calls set_trip_item. Get the trip id from list_trips or create_trip first, and generate_packing_list if the trip has no list yet.")]
    public async Task<CallToolResult> PackingList(Guid trip_id)
    {
        var trip = JsonSerializer.SerializeToNode(await trips.GetAsync(trip_id), McpJson.Options)!.AsObject();
        var entries = (trip["entries"]?.AsArray() ?? []).OfType<JsonObject>()
            .Where(e => (string?)e["kind"] != "outfit")
            .Select(e => new JsonObject
            {
                ["id"] = e["id"]?.DeepClone(), ["kind"] = e["kind"]?.DeepClone(), ["label"] = e["label"]?.DeepClone(),
                ["day"] = e["day"]?.DeepClone(), ["packed"] = e["packed"]?.DeepClone(), ["pinned"] = e["pinned"]?.DeepClone(),
                ["garmentId"] = e["garmentId"]?.DeepClone(),
            });
        var data = new JsonObject
        {
            ["id"] = trip_id,
            ["name"] = trip["name"]?.DeepClone(),
            ["destination"] = trip["destination"]?.DeepClone(),
            ["startDate"] = trip["startDate"]?.DeepClone(),
            ["endDate"] = trip["endDate"]?.DeepClone(),
            ["packed"] = trip["packed"]?.DeepClone(),
            ["total"] = trip["total"]?.DeepClone(),
            ["version"] = trip["version"]?.DeepClone(),
            ["entries"] = new JsonArray([.. entries]),
            ["url"] = links.Trip(trip_id),
        };
        return Card(data, null, "Showing the packing list. The person can tick items off here.");
    }

    private static CallToolResult Card(object data, JsonObject? images, string note)
    {
        var structured = JsonSerializer.SerializeToNode(data, McpJson.Options)!;
        var text = structured.DeepClone().AsObject();
        text["shown"] = note;
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text.ToJsonString(McpJson.Options) }],
            StructuredContent = JsonSerializer.SerializeToElement(structured, McpJson.Options),
            Meta = images is null ? null : new JsonObject { ["cloakroom/images"] = images },
        };
    }

    private async Task<string?> DataUriAsync(Guid? assetId, long max)
    {
        if (assetId is null) return null;
        var asset = await db.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == assetId);
        if (asset is null || !MediaPolicy.IsWebImage(asset.ContentType) || asset.Size > max) return null;
        await using var stream = await media.OpenAsync(asset.BlobName);
        using var buffer = await BoundedRead.ReadAsync(stream, max);
        if (buffer is null) return null;
        var type = asset.ContentType.Split(';')[0].Trim().ToLowerInvariant();
        return $"data:{type};base64,{Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length)}";
    }
}

public sealed record LookInput(
    [property: Description("A short name for the look, e.g. \"Office, cool morning\".")] string? name,
    [property: Description("The garment ids in the look, from a Cloakroom tool.")] List<Guid>? garment_ids,
    [property: Description("One plain sentence on why it works.")] string? reason = null,
    [property: Description("The saved outfit's id, when the look is saved.")] Guid? outfit_id = null);
