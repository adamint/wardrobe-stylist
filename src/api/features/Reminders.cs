using System.ComponentModel;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ModelContextProtocol.Server;

namespace Cloakroom.Api;

public sealed record ReminderView(bool Available, string Email, string? TimeZone, bool PackingEnabled, int PackingDaysBefore,
    bool DigestEnabled, int DigestDay, int DigestHour);

public sealed record ReminderInput(bool? PackingEnabled = null, int? PackingDaysBefore = null, bool? DigestEnabled = null,
    int? DigestDay = null, int? DigestHour = null, string? TimeZone = null);

public sealed class ReminderService(CloakroomDb db, CurrentAccount current, ReminderScheduler scheduler, LinkBuilder links,
    IServiceProvider services, ILogger<ReminderService> logger)
{
    public bool Available => services.GetService<IEmailSender>() is not null;

    // Opening Settings records the browser's time zone, but only for people who already have reminder settings.
    public async Task<ReminderView> GetAsync(string? browserZone = null, CancellationToken ct = default)
    {
        var settings = await db.ReminderSettings.SingleOrDefaultAsync(s => s.AccountId == current.Id, ct);
        if (settings is not null && ValidZone(browserZone) is { } zone && zone != settings.TimeZone)
        {
            settings.TimeZone = zone;
            settings.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            if (settings.PackingEnabled || settings.DigestEnabled) await ScheduleAsync(ct);
        }
        return await ViewAsync(settings, ct);
    }

    public async Task<ReminderView> UpdateAsync(ReminderInput input, CancellationToken ct = default)
    {
        if (input.PackingDaysBefore is { } days && days is < 1 or > ReminderPlanner.MaxPackingDays)
            throw new ServiceException($"Choose between 1 and {ReminderPlanner.MaxPackingDays} days before the trip.");
        if (input.DigestDay is { } day && day is < 0 or > 6) throw new ServiceException("Choose a day of the week.");
        if (input.DigestHour is { } hour && hour is < 0 or > 23) throw new ServiceException("Choose a time of day.");
        if ((input.PackingEnabled == true || input.DigestEnabled == true) && !Available)
            throw new ServiceException("Email isn't set up for this Cloakroom, so reminders can't be sent.");

        var now = DateTimeOffset.UtcNow;
        var settings = await db.ReminderSettings.SingleOrDefaultAsync(s => s.AccountId == current.Id, ct);
        if (settings is null)
        {
            settings = new ReminderSettings { AccountId = current.Id };
            db.ReminderSettings.Add(settings);
        }

        var digestWas = (settings.DigestEnabled, settings.DigestDay, settings.DigestHour);
        if (input.PackingEnabled is { } packing) settings.PackingEnabled = packing;
        if (input.PackingDaysBefore is { } before) settings.PackingDaysBefore = before;
        if (input.DigestEnabled is { } digest) settings.DigestEnabled = digest;
        if (input.DigestDay is { } d) settings.DigestDay = d;
        if (input.DigestHour is { } h) settings.DigestHour = h;
        // Turning the digest on or moving it starts from the next slot, rather than sending one for a slot just passed.
        if (settings.DigestEnabled && (settings.DigestEnabled, settings.DigestDay, settings.DigestHour) != digestWas) settings.DigestFrom = now;
        if (ValidZone(input.TimeZone) is { } zone) settings.TimeZone = zone;
        if (!string.IsNullOrEmpty(links.BaseUrl)) settings.BaseUrl = links.BaseUrl;
        settings.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await ScheduleAsync(ct);
        return await ViewAsync(settings, ct);
    }

    private async Task<ReminderView> ViewAsync(ReminderSettings? s, CancellationToken ct)
    {
        var email = await db.Accounts.Where(a => a.Id == current.Id).Select(a => a.Email).SingleAsync(ct);
        s ??= new ReminderSettings();
        return new(Available, email, s.TimeZone, s.PackingEnabled, s.PackingDaysBefore, s.DigestEnabled, s.DigestDay, s.DigestHour);
    }

    // The settings are saved either way. A queue hiccup is retried by the next change or tick.
    private async Task ScheduleAsync(CancellationToken ct)
    {
        try { await scheduler.ScheduleAsync(DateTimeOffset.UtcNow, ct: ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Couldn't schedule the next reminder tick.");
        }
    }

    public static string? ValidZone(string? zone) =>
        !string.IsNullOrWhiteSpace(zone) && zone.Length <= 64 && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var found) && found.HasIanaId ? zone : null;

    // From an email's unsubscribe link: no sign-in, just the signed token.
    public static async Task<bool> UnsubscribeAsync(CloakroomDb db, ReminderScheduler scheduler, string? token, CancellationToken ct = default)
    {
        var state = await scheduler.StateAsync(ct);
        if (ReminderTokens.Read(state.SigningKey, token) is not { } read) return false;
        var (accountId, kind) = read;
        var settings = await db.ReminderSettings.SingleOrDefaultAsync(s => s.AccountId == accountId, ct);
        if (settings is null) return true;
        if (kind == ReminderKinds.Packing) settings.PackingEnabled = false;
        else settings.DigestEnabled = false;
        settings.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }
}

public static class ReminderEndpoints
{
    public static IServiceCollection AddReminders(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddCloakroomEmail(configuration, environment);
        services.AddReminderCore();
        services.AddScoped<ReminderService>();
        services.AddSingleton<TripReminderInterceptor>();
        // Every way a trip changes (the app, MCP, the stylist) goes through SaveChanges, so the hook lives there.
        services.ConfigureDbContext<CloakroomDb>((sp, o) => o.AddInterceptors(sp.GetRequiredService<TripReminderInterceptor>()));
        return services;
    }

    public static void MapReminderEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/reminders");
        api.MapGet("", (string? timeZone, ReminderService s, CancellationToken ct) => s.GetAsync(timeZone, ct)).RequireAuthorization(Auth.Policy);
        api.MapPatch("", (ReminderInput input, ReminderService s, CancellationToken ct) => s.UpdateAsync(input, ct)).RequireAuthorization(Auth.Policy);

        // The link in an email only shows a button, so mail scanners that open links can't turn reminders off.
        api.MapGet("/unsubscribe", async (string? token, CloakroomDb db, ReminderScheduler scheduler, CancellationToken ct) =>
        {
            var state = await scheduler.StateAsync(ct);
            if (ReminderTokens.Read(state.SigningKey, token) is not { } read) return Broken();
            var kind = read.Kind;
            var what = kind == ReminderKinds.Packing ? "packing reminders" : "the weekly digest";
            return Page("Stop these emails?", $"""
                <p class="lede">You'll stop getting {what} from Cloakroom. Your other settings stay as they are.</p>
                <form method="post" action="/api/reminders/unsubscribe?token={WebUtility.HtmlEncode(Uri.EscapeDataString(token!))}">
                  <button class="primary">Stop {what}</button>
                </form>
                <p class="note"><a href="/#/settings?section=reminders">Change reminders in Settings</a> instead.</p>
                """);
        }).AllowAnonymous();

        // Also the RFC 8058 one-click target, which mail apps POST to with List-Unsubscribe=One-Click.
        api.MapPost("/unsubscribe", async (HttpContext http, CloakroomDb db, ReminderScheduler scheduler, CancellationToken ct) =>
        {
            string? token = http.Request.Query["token"];
            if (string.IsNullOrEmpty(token) && http.Request.HasFormContentType) token = (await http.Request.ReadFormAsync(ct))["token"];
            if (!await ReminderService.UnsubscribeAsync(db, scheduler, token, ct)) return Broken();
            return Page("Done", """
                <p class="lede">You won't get those emails any more.</p>
                <p class="note">Changed your mind? Turn them back on in <a href="/#/settings?section=reminders">Settings</a>.</p>
                """);
        }).AllowAnonymous().DisableAntiforgery();
    }

    private static IResult Broken() => Page("That link doesn't work", """
        <p class="lede">It may have been copied only in part. You can turn reminders off in Settings instead.</p>
        <p class="note"><a href="/#/settings?section=reminders">Open Settings</a></p>
        """, 400);

    private static IResult Page(string title, string body, int status = 200) => Results.Content($$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex">
        <title>{{title}} · Cloakroom</title>
        <link rel="stylesheet" href="/app.css">
        </head><body class="consent"><main class="consent-card">
        <p class="monogram" aria-hidden="true">C</p>
        <h1>{{title}}</h1>
        <div class="rule" aria-hidden="true"></div>
        {{body}}
        </main></body></html>
        """, "text/html", Encoding.UTF8, status);
}

// When a trip is added or its start date moves, a packing reminder may now be due sooner than the waiting tick.
public sealed class TripReminderInterceptor(IServiceScopeFactory scopes, ILogger<TripReminderInterceptor> logger) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, HashSet<Guid>> pending = new();

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (eventData.Context is { } context)
        {
            var owners = context.ChangeTracker.Entries<Trip>()
                .Where(e => e.State == EntityState.Added || (e.State == EntityState.Modified && e.Property(t => t.StartDate).IsModified))
                .Select(e => e.Entity.OwnerId).ToHashSet();
            if (owners.Count > 0) pending.AddOrUpdate(context, owners);
        }
        return base.SavingChangesAsync(eventData, result, ct);
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
    {
        if (eventData.Context is { } context && pending.TryGetValue(context, out var owners))
        {
            pending.Remove(context);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<CloakroomDb>();
                if (await db.ReminderSettings.AnyAsync(s => owners.Contains(s.AccountId) && s.PackingEnabled, ct))
                    await scope.ServiceProvider.GetRequiredService<ReminderScheduler>().ScheduleAsync(DateTimeOffset.UtcNow, ct: ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Couldn't reschedule reminders after a trip change.");
            }
        }
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is { } context) pending.Remove(context);
        base.SaveChangesFailed(eventData);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken ct = default)
    {
        if (eventData.Context is { } context) pending.Remove(context);
        return base.SaveChangesFailedAsync(eventData, ct);
    }
}

[McpServerToolType]
public sealed class ReminderTools(ReminderService reminders, LinkBuilder links)
{
    private string SettingsLink => $"{links.BaseUrl}/#/settings?section=reminders";

    [McpServerTool(Name = "get_reminders", ReadOnly = true, Title = "Get reminder settings"),
     Description("Shows the person's email reminder settings: the trip packing reminder (packingEnabled, packingDaysBefore) and the weekly digest (digestEnabled, digestDay where 0 is Sunday, digestHour from 0 to 23 in their time zone). Both are off unless the person turned them on. available is false when this Cloakroom can't send email.")]
    public async Task<string> Get() => McpSetup.Result(await reminders.GetAsync(), SettingsLink);

    [McpServerTool(Name = "update_reminders", Title = "Update reminder settings", Idempotent = true),
     Description("Turns the person's own email reminders on or off, or changes when they arrive. Only change what the person asked for. packing_days_before is 1 to 14 (default 2): the packing reminder lists what's still unpacked and the first days' weather. The weekly digest lists pieces waiting in Review, unanswered questions, pieces not worn in 90 days and upcoming trips; digest_day is 0 (Sunday) to 6 (Saturday) and digest_hour 0 to 23 in their time zone (time_zone, an IANA name like Europe/London, if they say it).")]
    public async Task<string> Update(bool? packing_enabled = null, int? packing_days_before = null, bool? digest_enabled = null,
        int? digest_day = null, int? digest_hour = null, string? time_zone = null) =>
        McpSetup.Result(await reminders.UpdateAsync(new ReminderInput(packing_enabled, packing_days_before, digest_enabled, digest_day, digest_hour, time_zone)), SettingsLink);
}
