using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Cloakroom.Api;

public sealed record CatalogRedoRequest(List<Guid>? Ids, string? RequestId);

// Makes new catalog photos for pieces already in the wardrobe, one at a time or in bulk. Each redo is an ordinary
// revision request, so it lands as a draft to approve: approved photos stay until the person approves the new one.
public sealed class CatalogRedoService(CloakroomDb db, GarmentService garments, AiBudget budget, IConfiguration config, IOptions<CloakroomOptions> options)
{
    public const string Instruction = CatalogPlan.RedoInstruction;
    // Each redo can take up to this many image calls (the first try and its retries).
    public const int ImagesPerPhoto = CatalogRun.MaxAttempts;
    private static readonly string[] Finished = [CatalogMethod.Generated, CatalogMethod.Shop];

    private bool ImageModelReady => !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageEndpoint"]) && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageKey"]);

    // Pieces with a photo to work from, that aren't archived and have no version being made right now.
    private IQueryable<Garment> Redoable() => db.Garments.Where(g => g.Status != GarmentStatus.Archived
        && (g.OriginalAssetId != null || db.Media.Any(m => m.GarmentId == g.Id && m.Kind == "listing"))
        && !db.Revisions.Any(r => r.GarmentId == g.Id && r.Status == RevisionStatus.Pending));

    // Pieces the bulk redo would pick up: those without an AI or shop catalog photo yet.
    private IQueryable<Garment> Outstanding() => Redoable()
        .Where(g => !db.Revisions.Any(r => r.GarmentId == g.Id && r.Method != null && Finished.Contains(r.Method)
            && (r.Status == RevisionStatus.Ready || r.Status == RevisionStatus.Approved)));

    public async Task<object> StatusAsync()
    {
        var month = await budget.ThisMonthAsync();
        return new
        {
            available = ImageModelReady && !await AiOptedOutAsync(),
            outstanding = await Outstanding().CountAsync(),
            imagesLeft = Math.Max(0, month.ImageLimit - month.Images),
        };
    }

    // ids: the pieces to redo. Without ids, every piece that doesn't have a new catalog photo yet, as many as this month's allowance covers.
    public async Task<object> RedoAsync(IReadOnlyCollection<Guid>? ids, string requestId)
    {
        if (!ImageModelReady) throw new ServiceException("AI photo editing isn't set up, so there's nothing better to make yet.", 409);
        if (await AiOptedOutAsync()) throw new ServiceException("AI is turned off in Settings. Turn it on to redo catalog photos.", 409);
        var month = await budget.ThisMonthAsync();
        var imagesLeft = Math.Max(0, month.ImageLimit - month.Images);
        if (imagesLeft < ImagesPerPhoto) throw new ServiceException(AiBudget.PausedMessage, 429);

        // Each piece's request id is built from this one, and request ids are capped at 100 characters.
        if (requestId.Length > 60) requestId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(requestId)))[..32];
        var explicitIds = ids is { Count: > 0 };
        if (explicitIds && ids!.Count > 100) throw new ServiceException("Choose up to 100 pieces at a time.");
        var query = explicitIds ? Redoable().Where(g => ids!.Contains(g.Id)) : Outstanding();
        var picked = await query.OrderBy(g => g.CreatedAt).Select(g => g.Id).ToListAsync();
        var requested = explicitIds ? ids!.Distinct().Count() : picked.Count;

        var running = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running);
        var room = Math.Min(imagesLeft / ImagesPerPhoto, Math.Max(0, options.Value.MaxQueuedJobsPerAccount - running));
        var queued = new List<object>();
        foreach (var id in picked.Take(room))
        {
            var r = await garments.RequestRevisionAsync(id, Instruction, null, $"{requestId}:{id}");
            queued.Add(new { id, revisionId = r.Id, r.Number });
        }
        return new
        {
            queued = queued.Count,
            items = queued,
            skipped = requested - picked.Count,
            remaining = picked.Count - queued.Count,
            note = picked.Count > queued.Count
                ? "Some pieces are waiting: this month's AI allowance or the processing queue is full. Run it again later for the rest."
                : queued.Count == 0 ? "Nothing to redo: every piece already has a new catalog photo or one is being made." : null,
        };
    }

    private Task<bool> AiOptedOutAsync() => db.StyleProfiles.AsNoTracking().Select(p => p.AiOptOut).FirstOrDefaultAsync();
}

public static class CatalogRedoEndpoints
{
    public static void MapCatalogRedoEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/garments").RequireAuthorization(Auth.Policy);
        api.MapGet("/catalog/redo", (CatalogRedoService s) => s.StatusAsync());
        api.MapPost("/catalog/redo", (CatalogRedoRequest? req, CatalogRedoService s) =>
            s.RedoAsync(req?.Ids, req?.RequestId ?? Guid.NewGuid().ToString()));
        api.MapPost("/{id:guid}/catalog/redo", (Guid id, CatalogRedoRequest? req, CatalogRedoService s) =>
            s.RedoAsync([id], req?.RequestId ?? Guid.NewGuid().ToString()));
    }
}

[McpServerToolType]
public sealed class CatalogTools(CatalogRedoService redo, LinkBuilder links)
{
    [McpServerTool(Name = "redo_catalog_photos", Title = "Redo catalog photos", Idempotent = true),
     Description("Makes new catalog photos for pieces already in the wardrobe, with the AI photo pipeline. Each becomes a draft to approve or discard, in the app's Review tab or here with show_photo_review and decide_photo_revision; the current photo stays until then. Each item's id is the garment id and its url opens that piece in the app. Pass ids for specific pieces, or none for every piece without a new catalog photo yet (as many as this month's AI allowance covers). Pass a request_id and reuse it on retries.")]
    public async Task<string> Redo(string request_id, Guid[]? ids = null) =>
        McpSetup.Items(await redo.RedoAsync(ids, $"mcp:{request_id}"), $"{links.BaseUrl}/#/review", links.Garment);
}
