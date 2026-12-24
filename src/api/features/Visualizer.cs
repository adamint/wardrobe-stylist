using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cloakroom.Api;

public sealed record VisualizeInput(Guid? PortraitId, List<Guid>? GarmentIds, string? Mode, string? RequestId);

// Previews of chosen pieces with a portrait the person uploaded on purpose.
// A look board needs no AI. A try-on preview needs a configured image provider and the person's permission.
public sealed class VisualizerService(
    CloakroomDb db, CurrentAccount current, GarmentService garments, MediaStore media, LinkBuilder links, IConfiguration config, IOptions<CloakroomOptions> options,
    JobQueue queue, ILogger<VisualizerService> logger, AiBudget? budget = null)
{
    public bool TryOnConfigured => !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageEndpoint"]) && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageKey"]);

    private async Task<(bool Available, string? Reason)> TryOnAsync()
    {
        if (!TryOnConfigured) return (false, "Try-on previews need an image provider. Look boards still work.");
        var allowed = !await db.StyleProfiles.AsNoTracking().Select(p => p.AiOptOut).FirstOrDefaultAsync();
        if (!allowed) return (false, "Try-on previews need AI on in Settings.");
        if (budget is not null && await budget.IsPausedAsync(AiKind.Image)) return (false, AiBudget.PausedMessage + " Look boards still work.");
        return (true, null);
    }

    public async Task<object> ListAsync()
    {
        var items = await Visible().AsNoTracking().OrderByDescending(v => v.CreatedAt).Take(50).ToListAsync();
        await RescueAsync(items);
        var names = await NamesAsync(items.SelectMany(v => v.GarmentIds));
        var (available, reason) = await TryOnAsync();
        return new { tryOnAvailable = available, tryOnReason = reason, items = items.Select(v => View(v, names)) };
    }

    public async Task<object> GetAsync(Guid id)
    {
        var v = await FindAsync(id);
        await RescueAsync([v]);
        return View(v, await NamesAsync(v.GarmentIds));
    }

    // The worker sleeps until the queue has messages, so a preview whose message never landed waits forever. Checking on
    // it re-sends the message, the same rescue garment jobs get.
    private async Task RescueAsync(IReadOnlyCollection<Visualization> items)
    {
        var waiting = items.Where(v => v.Status is not ("ready" or "failed")).Select(v => (Guid?)v.Id).ToList();
        if (waiting.Count == 0) return;
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.Kind == "visualize" && waiting.Contains(j.VisualizationId) && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
            .ToListAsync();
        await queue.ResendStrandedAsync(jobs, logger);
    }

    // Previews made from a portrait in Recently deleted hide with it, and come back if it's restored.
    private IQueryable<Visualization> Visible() => db.Visualizations.Where(v => db.Media.Any(p => p.Id == v.PortraitAssetId));

    private async Task<Visualization> FindAsync(Guid id) =>
        await Visible().FirstOrDefaultAsync(v => v.Id == id) ?? throw new ServiceException("Preview not found.", 404);

    private async Task<Dictionary<Guid, string>> NamesAsync(IEnumerable<Guid> ids)
    {
        var list = ids.Distinct().ToList();
        return await db.Garments.AsNoTracking().Where(g => list.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Name);
    }

    public object View(Visualization v, Dictionary<Guid, string> names) => new
    {
        v.Id,
        v.Mode,
        v.Status,
        v.Notes,
        v.CreatedAt,
        portrait = links.Media(v.PortraitAssetId),
        result = v.ResultAssetId is { } r ? links.Media(r) : null,
        pieces = v.GarmentIds.Select(id => new { garmentId = id, name = names.GetValueOrDefault(id, "Removed piece") }),
        link = links.Visualization(v.Id),
    };

    public async Task<Visualization> CreateAsync(VisualizeInput input)
    {
        var requestId = string.IsNullOrWhiteSpace(input.RequestId) ? throw new ServiceException("Missing request id.") : input.RequestId.Trim();
        if (await db.Visualizations.FirstOrDefaultAsync(v => v.OwnerId == current.Id && v.RequestId == requestId) is { } prior) return prior;

        var mode = input.Mode is "tryon" ? "tryon" : "board";
        if (mode == "tryon" && await TryOnAsync() is (false, var reason)) throw new ServiceException(reason!, 409);
        if (!options.Value.OptionalProcessingEnabled) throw new ServiceException("Photo processing is paused right now.", 503);

        var portraitId = input.PortraitId ?? throw new ServiceException("Choose a photo of you.");
        if (!await db.Media.AnyAsync(m => m.Id == portraitId && m.Kind == "portrait")) throw new ServiceException("That portrait isn't yours or was deleted.", 404);
        var ids = (input.GarmentIds ?? []).Distinct().ToList();
        if (ids.Count is 0 or > 6) throw new ServiceException("Choose between one and six pieces.");
        var owned = await db.Garments.CountAsync(g => ids.Contains(g.Id) && g.Status != GarmentStatus.Draft);
        if (owned != ids.Count) throw new ServiceException("Pieces must be saved garments in your wardrobe.");

        await garments.EnforceLimitsAsync(default);
        var v = new Visualization { OwnerId = current.Id, PortraitAssetId = portraitId, GarmentIds = ids, Mode = mode, RequestId = requestId };
        var job = new Job { OwnerId = current.Id, Kind = "visualize", VisualizationId = v.Id, RequestId = $"visualize:{requestId}" };
        db.Visualizations.Add(v);
        db.Jobs.Add(job);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Two identical requests raced. The unique request id kept the first one, which queued its own job.
            db.ChangeTracker.Clear();
            return await db.Visualizations.AsNoTracking().FirstOrDefaultAsync(x => x.OwnerId == current.Id && x.RequestId == requestId) ?? throw new ServiceException("Couldn't start the preview. Try again.", 409);
        }
        await garments.EnqueueAsync(job);
        return v;
    }

    public async Task DeleteAsync(Guid id)
    {
        var v = await FindAsync(id);
        await RemoveAsync(db, media, [v.Id]);
    }

    // Moves a portrait to Recently deleted. Its previews stay, hidden, until it's restored or purged
    // (RecentlyDeletedService removes them with it).
    public async Task DeletePortraitAsync(Guid portraitId)
    {
        var asset = await db.Media.FirstOrDefaultAsync(m => m.Id == portraitId && m.Kind == "portrait") ?? throw new ServiceException("Portrait not found.", 404);
        asset.DeletedAt = DateTimeOffset.UtcNow;
        asset.DeletedById = current.Id;
        await db.SaveChangesAsync();
    }

    // The worker publishes a result by updating the preview row. Locking the rows first means a result is either
    // committed before the ids are read here, so it's deleted with the preview, or the worker's update finds no row
    // and its transaction rolls back and drops the blob it wrote.
    internal static async Task RemoveAsync(CloakroomDb db, MediaStore media, List<Guid> ids)
    {
        if (ids.Count == 0) return;
        var results = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Visualizations.Where(v => ids.Contains(v.Id)).ExecuteUpdateAsync(s => s.SetProperty(v => v.Status, v => v.Status));
            var resultIds = await db.Visualizations.Where(v => ids.Contains(v.Id) && v.ResultAssetId != null).Select(v => v.ResultAssetId!.Value).ToListAsync();
            var found = await db.Media.Where(m => resultIds.Contains(m.Id)).ToListAsync();
            db.Media.RemoveRange(found);
            await db.Visualizations.Where(v => ids.Contains(v.Id)).ExecuteDeleteAsync();
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return found;
        });
        foreach (var r in results) await media.DeleteAsync(r.BlobName);
    }
}

public static class VisualizerEndpoints
{
    public static void MapVisualizerEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        api.MapGet("/visualizations", (VisualizerService s) => s.ListAsync());
        api.MapGet("/visualizations/{id:guid}", (Guid id, VisualizerService s) => s.GetAsync(id));
        api.MapPost("/visualizations", async (VisualizeInput input, VisualizerService s) => Results.Ok(await s.GetAsync((await s.CreateAsync(input)).Id)));
        api.MapDelete("/visualizations/{id:guid}", async (Guid id, VisualizerService s) => { await s.DeleteAsync(id); return Results.NoContent(); });
    }
}
