using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cloakroom.Api;

// View is the angle to see the person from. A try-on can be seen from any angle; a look board shows the closest photo.
// Fix is what was off about an earlier try-on of the same look, for the next draw to correct.
public sealed record VisualizeInput(Guid? PortraitId, List<Guid>? GarmentIds, string? Mode, string? RequestId, string? View = null, string? Fix = null);
public sealed record RedrawInput(string? Note, string? RequestId);
public sealed record PortraitViewInput(string? View);

// Previews of chosen pieces with a portrait the person uploaded on purpose.
// A look board needs no AI. A try-on preview needs a configured image provider and the person's permission.
public sealed class VisualizerService(
    CloakroomDb db, CurrentAccount current, GarmentService garments, MediaStore media, LinkBuilder links, IConfiguration config, IOptions<CloakroomOptions> options,
    JobQueue queue, ILogger<VisualizerService> logger, AiBudget? budget = null)
{
    public bool TryOnConfigured => !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageEndpoint"]) && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageKey"]);

    private async Task<(bool Available, string? Reason)> TryOnAsync()
    {
        if (!TryOnConfigured) return (false, "Try-on previews aren't set up. Look boards still work.");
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
        view = v.View ?? PortraitViews.Front,
        v.Status,
        v.Notes,
        v.Fix,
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

        var angle = string.IsNullOrWhiteSpace(input.View) ? null
            : PortraitViews.NormalizeAngle(input.View) ?? throw new ServiceException($"Choose an angle: {PortraitViews.AngleChoices}.");
        var portrait = await ChooseBaseAsync(input.PortraitId, angle);
        // A look board shows the photo itself, so it's from that photo's angle.
        if (mode == "board" || angle is null) angle = PortraitViews.Of(portrait.View);
        var ids = (input.GarmentIds ?? []).Distinct().ToList();
        if (ids.Count == 0 || ids.Count > TryOnLimits.MaxPieces) throw new ServiceException($"Choose between 1 and {TryOnLimits.MaxPieces} pieces.");
        var owned = await db.Garments.CountAsync(g => ids.Contains(g.Id) && g.Status != GarmentStatus.Draft);
        if (owned != ids.Count) throw new ServiceException("Pieces must be saved garments in your wardrobe.");

        await garments.EnforceLimitsAsync(default);
        var fix = mode == "tryon" && !string.IsNullOrWhiteSpace(input.Fix) ? input.Fix.Trim() : null;
        if (fix is { Length: > 300 }) throw new ServiceException("Keep what's off to 300 characters.");
        var v = new Visualization { OwnerId = current.Id, PortraitAssetId = portrait.Id, GarmentIds = ids, Mode = mode, View = angle, RequestId = requestId, Fix = fix };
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

    // A try-on is drawn once. Drawing it again makes a new preview of the same photo, pieces and angle, with what the
    // person said was off, so the earlier one stays to compare.
    public async Task<Visualization> RedrawAsync(Guid id, string? note, string? requestId)
    {
        var earlier = await FindAsync(id);
        if (earlier.Mode != "tryon") throw new ServiceException("Only try-on previews can be drawn again.");
        return await CreateAsync(new VisualizeInput(earlier.PortraitAssetId, earlier.GarmentIds, "tryon", requestId, earlier.View, note));
    }

    // The full-length photo a preview starts from: the one asked for, else the closest to the angle. A face close-up
    // can't show the pieces on the person, so it's never the base.
    private async Task<MediaAsset> ChooseBaseAsync(Guid? portraitId, string? angle)
    {
        if (portraitId is { } id)
        {
            var asked = await db.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.Kind == "portrait")
                ?? throw new ServiceException("That portrait isn't yours or was deleted.", 404);
            if (PortraitViews.Of(asked.View) == PortraitViews.Face) throw new ServiceException(NeedsFullLength);
            return asked;
        }
        var portraits = await db.Media.AsNoTracking().Where(m => m.Kind == "portrait").ToListAsync();
        if (portraits.Count == 0) throw new ServiceException("Add a photo of you first.");
        return PortraitViews.PickBase(portraits, angle ?? PortraitViews.Front) ?? throw new ServiceException(NeedsFullLength);
    }

    private const string NeedsFullLength = "Add a full-length photo of you. A face close-up helps with likeness, but it can't show the pieces on you.";

    public async Task<List<object>> PortraitsAsync() =>
        PortraitViews.Ordered(await db.Media.AsNoTracking().Where(m => m.Kind == "portrait").ToListAsync())
            .Select(m => (object)new { m.Id, url = links.Media(m.Id), view = PortraitViews.Of(m.View), m.CreatedAt }).ToList();

    public async Task<object> SetPortraitViewAsync(Guid portraitId, string? view)
    {
        var normalized = PortraitViews.Normalize(view) ?? throw new ServiceException($"Choose a view: {PortraitViews.ViewChoices}.");
        var asset = await db.Media.FirstOrDefaultAsync(m => m.Id == portraitId && m.Kind == "portrait") ?? throw new ServiceException("Portrait not found.", 404);
        asset.View = normalized;
        await db.SaveChangesAsync();
        return new { asset.Id, view = normalized };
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
        api.MapPost("/visualizations/{id:guid}/redraw", async (Guid id, RedrawInput input, VisualizerService s) =>
            Results.Ok(await s.GetAsync((await s.RedrawAsync(id, input.Note, input.RequestId)).Id)));
        api.MapDelete("/visualizations/{id:guid}", async (Guid id, VisualizerService s) => { await s.DeleteAsync(id); return Results.NoContent(); });
    }
}
