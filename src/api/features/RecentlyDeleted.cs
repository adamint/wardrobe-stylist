using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Cloakroom.Api;

public static class RecentlyDeletedSchema
{
    public static readonly string[] Steps =
    [
        "IF COL_LENGTH('Garments', 'DeletedAt') IS NULL ALTER TABLE [Garments] ADD [DeletedAt] datetimeoffset NULL",
        "IF COL_LENGTH('Garments', 'DeletedById') IS NULL ALTER TABLE [Garments] ADD [DeletedById] uniqueidentifier NULL",
        "IF COL_LENGTH('Media', 'DeletedAt') IS NULL ALTER TABLE [Media] ADD [DeletedAt] datetimeoffset NULL",
        "IF COL_LENGTH('Media', 'DeletedById') IS NULL ALTER TABLE [Media] ADD [DeletedById] uniqueidentifier NULL",
    ];
}

// Garments and portraits the person deleted. They stay hidden but restorable for RetentionDays, then the purge removes
// the rows and blobs. Azure blob soft delete still keeps the blobs a few more days after that, as a last resort.
public sealed class RecentlyDeletedService(CloakroomDb db, GarmentService garments, MediaStore media, LinkBuilder links,
    ILogger<RecentlyDeletedService> logger)
{
    public const int RetentionDays = 30;

    private IQueryable<Garment> DeletedGarments => db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).Where(g => g.DeletedAt != null);
    private IQueryable<MediaAsset> DeletedPortraits => db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).Where(m => m.DeletedAt != null && m.Kind == "portrait");

    public async Task<object> ListAsync()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        var pieces = await DeletedGarments.AsNoTracking().Where(g => g.DeletedAt > cutoff).ToListAsync();
        var portraits = await DeletedPortraits.AsNoTracking().Where(m => m.DeletedAt > cutoff).ToListAsync();
        var items = pieces.Select(g => Item("garment", g.Id, string.IsNullOrWhiteSpace(g.Name) ? "Untitled garment" : g.Name, g.Category, g.ThumbnailAssetId ?? g.DisplayAssetId, g.DeletedAt!.Value, g.Status == GarmentStatus.Draft))
            .Concat(portraits.Select(m => Item("portrait", m.Id, $"Portrait, {PortraitViews.Label(PortraitViews.Of(m.View))}", null, m.Id, m.DeletedAt!.Value, false)))
            .OrderByDescending(i => i.DeletedAt)
            .ToList();
        return new { retentionDays = RetentionDays, items };
    }

    private DeletedItem Item(string type, Guid id, string name, string? category, Guid? image, DateTimeOffset deletedAt, bool draft)
    {
        var purgeAt = deletedAt.AddDays(RetentionDays);
        var daysLeft = Math.Max(0, (int)Math.Ceiling((purgeAt - DateTimeOffset.UtcNow).TotalDays));
        return new DeletedItem(type, id, name, category, image is { } a ? $"{links.BaseUrl}/api/recently-deleted/media/{a}" : null, deletedAt, purgeAt, daysLeft, draft);
    }

    public sealed record DeletedItem(string Type, Guid Id, string Name, string? Category, string? Image, DateTimeOffset DeletedAt, DateTimeOffset PurgeAt, int DaysLeft, bool Draft);

    // Brings it back exactly as it was: the photos, labels, revisions and evidence never left. Outfits and packing
    // lists dropped the piece when it was deleted, so it isn't put back into those.
    public async Task<object> RestoreAsync(string type, Guid id)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        if (Kind(type) == "portrait")
        {
            // Restoring twice is fine. Past the retention window it's as good as purged.
            if (await db.Media.AnyAsync(m => m.Id == id && m.Kind == "portrait")) return new { type = "portrait", id, url = links.Visualize() };
            var asset = await DeletedPortraits.FirstOrDefaultAsync(m => m.Id == id && m.DeletedAt > cutoff) ?? throw NotFound(type);
            asset.DeletedAt = null;
            asset.DeletedById = null;
            await db.SaveChangesAsync();
            return new { type = "portrait", id, url = links.Visualize() };
        }

        if (await db.Garments.AnyAsync(x => x.Id == id)) return new { type = "garment", id, url = links.Garment(id) };
        var g = await DeletedGarments.FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt > cutoff) ?? throw NotFound(type);
        g.DeletedAt = null;
        g.DeletedById = null;
        g.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ServiceException("This garment changed somewhere else. Reload to see the current version.", 409);
        }

        // Deleting stopped the photo's processing. Start it again so the restored piece doesn't sit there failed.
        var stopped = await db.Jobs.AsNoTracking().Where(j => j.GarmentId == id && GarmentService.PhotoJobKinds.Contains(j.Kind))
            .OrderByDescending(j => j.CreatedAt).FirstOrDefaultAsync();
        if (stopped is { Status: JobStatus.Failed, Error: GarmentService.DeletedJobError }) await garments.RetryAsync(id);
        return new { type = "garment", id, url = links.Garment(id) };
    }

    // "Delete now" from Recently deleted. Only something already in Recently deleted can be removed this way.
    public async Task DeleteNowAsync(string type, Guid id)
    {
        List<string> blobs;
        if (Kind(type) == "portrait")
        {
            var asset = await DeletedPortraits.FirstOrDefaultAsync(m => m.Id == id) ?? throw NotFound(type);
            blobs = await PurgePortraitAsync(db, media, asset);
        }
        else
        {
            var g = await DeletedGarments.FirstOrDefaultAsync(x => x.Id == id) ?? throw NotFound(type);
            blobs = await PurgeGarmentAsync(db, g);
        }
        await DeleteBlobsAsync(media, blobs, logger);
    }

    public async Task<(string ContentType, string BlobName)?> ThumbnailAsync(Guid assetId)
    {
        // Only the image Recently deleted shows: a deleted portrait, or the thumbnail of a deleted garment.
        var asset = await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).AsNoTracking().FirstOrDefaultAsync(m => m.Id == assetId);
        if (asset is null) return null;
        var shown = asset.Kind == "portrait"
            ? asset.DeletedAt != null
            : await DeletedGarments.AnyAsync(g => g.Id == asset.GarmentId && (g.ThumbnailAssetId ?? g.DisplayAssetId) == asset.Id);
        return shown ? (asset.ContentType, asset.BlobName) : null;
    }

    private static string Kind(string type) => type switch
    {
        "garment" => "garment",
        "portrait" => "portrait",
        _ => throw new ServiceException("Choose garment or portrait."),
    };

    private static ServiceException NotFound(string type) =>
        new(type == "portrait" ? "That portrait isn't in Recently deleted." : "That garment isn't in Recently deleted.", 404);

    // Removes the rows and returns the blobs to delete once they're committed. This is the only place a piece leaves
    // the looks, trips and wear history that use it, the same way a delete always used to.
    internal static async Task<List<string>> PurgeGarmentAsync(CloakroomDb db, Garment g)
    {
        GarmentService.Unlink(new Dictionary<Guid, string> { [g.Id] = g.Name },
            await db.Outfits.Where(o => o.Items.Any(i => i.GarmentId == g.Id)).ToListAsync(),
            await db.Trips.Where(t => t.Entries.Any(e => e.GarmentId == g.Id)).ToListAsync(),
            await db.WearEvents.Where(w => w.Items.Any(i => i.GarmentId == g.Id)).ToListAsync());
        var assets = await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).Where(m => m.GarmentId == g.Id).ToListAsync();
        db.Media.RemoveRange(assets);
        db.Evidence.RemoveRange(await db.Evidence.Where(e => e.GarmentId == g.Id).ToListAsync());
        db.Revisions.RemoveRange(await db.Revisions.Where(r => r.GarmentId == g.Id).ToListAsync());
        db.Garments.Remove(g);
        await db.SaveChangesAsync();
        return assets.Select(a => a.BlobName).ToList();
    }

    internal static async Task<List<string>> PurgePortraitAsync(CloakroomDb db, MediaStore media, MediaAsset asset)
    {
        // Previews made from the portrait go with it. That clears the change tracker, so the portrait is found again.
        var previews = await db.Visualizations.Where(v => v.PortraitAssetId == asset.Id).Select(v => v.Id).ToListAsync();
        await VisualizerService.RemoveAsync(db, media, previews);
        var row = await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).FirstOrDefaultAsync(m => m.Id == asset.Id);
        if (row is null) return [];
        db.Media.Remove(row);
        await db.SaveChangesAsync();
        return [row.BlobName];
    }

    internal static async Task DeleteBlobsAsync(MediaStore media, List<string> blobs, ILogger logger)
    {
        foreach (var blob in blobs)
        {
            try
            {
                await media.DeleteAsync(blob);
            }
            catch (Exception e)
            {
                // The row is gone, so nothing points at the blob any more. Leave it rather than fail the purge.
                logger.LogWarning(e, "Couldn't delete a purged blob.");
            }
        }
    }

    // Everything deleted before the cutoff, for every account. Each account is purged under its own owner scope so the
    // query filters and ownership checks still hold. Returns the blobs to delete.
    internal static async Task<List<string>> PurgeExpiredAsync(CloakroomDb db, MediaStore media, DateTimeOffset cutoff)
    {
        var owners = await db.Garments.IgnoreQueryFilters().Where(g => g.DeletedAt != null && g.DeletedAt < cutoff).Select(g => g.OwnerId)
            .Union(db.Media.IgnoreQueryFilters().Where(m => m.DeletedAt != null && m.DeletedAt < cutoff && m.Kind == "portrait").Select(m => m.OwnerId))
            .Distinct().ToListAsync();
        var blobs = new List<string>();
        foreach (var owner in owners)
        {
            db.ChangeTracker.Clear();
            db.CurrentOwnerId = owner;
            foreach (var g in await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).Where(g => g.DeletedAt != null && g.DeletedAt < cutoff).ToListAsync())
                blobs.AddRange(await PurgeGarmentAsync(db, g));
            foreach (var id in await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).Where(m => m.DeletedAt != null && m.DeletedAt < cutoff && m.Kind == "portrait").Select(m => m.Id).ToListAsync())
                if (await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).FirstOrDefaultAsync(m => m.Id == id) is { } asset)
                    blobs.AddRange(await PurgePortraitAsync(db, media, asset));
        }
        db.ChangeTracker.Clear();
        db.CurrentOwnerId = Guid.Empty;
        return blobs;
    }
}

// Runs the purge at most once a day, and only when the api is already awake and serving someone. It never runs on a
// timer, so it never wakes the serverless database on its own.
public sealed class RecentlyDeletedPurge(IServiceScopeFactory scopes, ILogger<RecentlyDeletedPurge> logger)
{
    internal const string UsageKey = "purge:recently-deleted";
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    private static readonly TimeSpan Recheck = TimeSpan.FromHours(1);
    private long nextCheckTicks;
    private int running;

    public void Nudge()
    {
        var now = DateTimeOffset.UtcNow;
        if (now.UtcTicks < Interlocked.Read(ref nextCheckTicks)) return;
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        Interlocked.Exchange(ref nextCheckTicks, now.Add(Recheck).UtcTicks);
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<CloakroomDb>();
                var media = scope.ServiceProvider.GetRequiredService<MediaStore>();
                if (await RunIfDueAsync(db, media, now, logger) is { } next) Interlocked.Exchange(ref nextCheckTicks, next.UtcTicks);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "The Recently deleted purge failed. It'll try again later.");
            }
            finally
            {
                Interlocked.Exchange(ref running, 0);
            }
        });
    }

    // Claims today's run through the usage row (its Count is a concurrency token, so two instances can't both claim
    // it), then purges. Returns when the next run is due, or null when it couldn't tell.
    internal static async Task<DateTimeOffset?> RunIfDueAsync(CloakroomDb db, MediaStore media, DateTimeOffset now, ILogger logger)
    {
        var row = await db.ApiUsage.FirstOrDefaultAsync(u => u.Key == UsageKey);
        if (row is not null && row.UpdatedAt > now - Interval) return row.UpdatedAt + Interval;
        if (row is null) db.ApiUsage.Add(row = new ApiUsage { Key = UsageKey });
        row.Count++;
        row.UpdatedAt = now;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return null;
        }
        var blobs = await RecentlyDeletedService.PurgeExpiredAsync(db, media, now.AddDays(-RecentlyDeletedService.RetentionDays));
        await RecentlyDeletedService.DeleteBlobsAsync(media, blobs, logger);
        if (blobs.Count > 0) logger.LogInformation("Purged {Count} blobs from Recently deleted.", blobs.Count);
        return now + Interval;
    }
}

public static class RecentlyDeletedEndpoints
{
    public static IServiceCollection AddRecentlyDeleted(this IServiceCollection services)
    {
        services.AddScoped<RecentlyDeletedService>();
        services.AddSingleton<RecentlyDeletedPurge>();
        return services;
    }

    // After a signed-in request has been served, the database is awake anyway, so check whether a purge is due.
    public static IApplicationBuilder UseRecentlyDeletedPurge(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        await next(context);
        if (context.User.Identity?.IsAuthenticated == true && context.Response.StatusCode < 500)
            context.RequestServices.GetRequiredService<RecentlyDeletedPurge>().Nudge();
    });

    public static void MapRecentlyDeletedEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/recently-deleted").RequireAuthorization(Auth.Policy);
        api.MapGet("", (RecentlyDeletedService s) => s.ListAsync());
        api.MapPost("/{type}/{id:guid}/restore", (string type, Guid id, RecentlyDeletedService s) => s.RestoreAsync(type, id));
        api.MapDelete("/{type}/{id:guid}", async (string type, Guid id, bool? confirm, RecentlyDeletedService s) =>
        {
            if (confirm != true) return Errors.Bad("Deleting from Recently deleted is permanent. Confirm to continue.");
            await s.DeleteNowAsync(type, id);
            return Results.NoContent();
        });
        api.MapGet("/media/{id:guid}", async (Guid id, RecentlyDeletedService s, MediaStore media, HttpContext http, CancellationToken ct) =>
        {
            if (await s.ThumbnailAsync(id) is not { } found) return Results.NotFound();
            // A restore or purge changes what this may show, so it's never cached.
            http.Response.Headers.CacheControl = "no-store";
            MediaPolicy.Apply(http.Response, found.ContentType);
            return Results.Stream(await media.OpenAsync(found.BlobName, ct), MediaPolicy.SafeContentType(found.ContentType));
        });
    }
}

[McpServerToolType]
public sealed class RecentlyDeletedTools(RecentlyDeletedService deleted, LinkBuilder links)
{
    private string Url => $"{links.BaseUrl}/#/recently-deleted";

    [McpServerTool(Name = "list_recently_deleted", ReadOnly = true, Title = "List recently deleted"),
     Description("Lists the garments and portraits the person deleted in the last 30 days, with when each will be removed for good. Use restore_deleted to bring one back.")]
    public async Task<string> List() => McpSetup.Result(await deleted.ListAsync(), Url);

    [McpServerTool(Name = "restore_deleted", Title = "Restore from Recently deleted", Idempotent = true),
     Description("Restores a garment or portrait from Recently deleted, with its photos, labels and evidence, and its place in saved outfits, trips and wear history. type: garment or portrait. id: from list_recently_deleted. Only call after the person asks for it back.")]
    public async Task<string> Restore(string type, Guid id)
    {
        await deleted.RestoreAsync(type, id);
        return McpSetup.Result(new { restored = true, type }, type == "portrait" ? links.Visualize() : links.Garment(id), id);
    }
}
