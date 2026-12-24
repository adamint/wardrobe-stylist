using System.Text.Encodings.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Cloakroom;

public enum AiKind { Text, Image }

public sealed record AiUsageSummary(int Images, int Text, int ImageLimit, int TextLimit);

// A household-wide monthly cap on paid AI calls, as insurance against a runaway loop draining the Azure credit.
// Every outbound model call takes one unit first. Once a kind is used up, callers act as if AI isn't set up until the
// month (UTC) ends or the limit is raised.
public sealed class AiBudget(IAiUsageStore store, CloakroomDb db, IConfiguration config, TimeProvider time, IServiceProvider services, ILogger<AiBudget> logger)
{
    public const string PausedMessage = "AI is paused until next month.";
    public const int DefaultImageLimit = 1_500;
    public const int DefaultTextLimit = 20_000;

    public int Limit(AiKind kind) => Math.Max(0, kind == AiKind.Image
        ? config.GetValue<int?>("Cloakroom:Ai:MonthlyImageLimit") ?? DefaultImageLimit
        : config.GetValue<int?>("Cloakroom:Ai:MonthlyTextLimit") ?? DefaultTextLimit);

    public static string MonthKey(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
    public static string KindKey(AiKind kind) => kind == AiKind.Image ? "image" : "text";
    public static int WarnAt(int limit) => (int)Math.Ceiling(limit * 0.8);

    // Takes one call from this month's allowance. False means don't call the model. A counter that can't be reached
    // also says no, so an outage can't turn into unmetered spending.
    public async Task<bool> TryUseAsync(AiKind kind, CancellationToken ct = default)
    {
        var limit = Limit(kind);
        var month = MonthKey(time.GetUtcNow());
        int? count;
        try
        {
            count = await store.TryIncrementAsync(month, KindKey(kind), limit, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Couldn't count AI usage, so the {Kind} call was skipped", KindKey(kind));
            return false;
        }
        if (count is null)
        {
            logger.LogWarning("Monthly AI {Kind} limit of {Limit} reached; skipping the call", KindKey(kind), limit);
            return false;
        }
        if (count >= WarnAt(limit)) await WarnOnceAsync(month, kind, limit, ct);
        return true;
    }

    // Read-only: whether this month's allowance for a kind is already used up.
    public async Task<bool> IsPausedAsync(AiKind kind, CancellationToken ct = default)
    {
        try
        {
            var used = await store.ReadAsync(MonthKey(time.GetUtcNow()), ct);
            return used.GetValueOrDefault(KindKey(kind)) >= Limit(kind);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Couldn't read AI usage");
            return false;
        }
    }

    public async Task<AiUsageSummary> ThisMonthAsync(CancellationToken ct = default)
    {
        var used = await store.ReadAsync(MonthKey(time.GetUtcNow()), ct);
        return new(used.GetValueOrDefault("image"), used.GetValueOrDefault("text"), Limit(AiKind.Image), Limit(AiKind.Text));
    }

    // One email to the household admin per month and kind, the first time usage reaches 80%.
    private async Task WarnOnceAsync(string month, AiKind kind, int limit, CancellationToken ct)
    {
        try
        {
            if (!await store.ClaimWarningAsync(month, KindKey(kind), WarnAt(limit), ct)) return;
            var sender = services.GetService<IEmailSender>();
            var admins = await db.Accounts.AsNoTracking().Where(a => a.IsAdmin && a.RevokedAt == null).Select(a => a.Email).ToListAsync(ct);
            if (sender is null || admins.Count == 0)
            {
                logger.LogWarning("AI {Kind} usage reached 80% of the monthly limit, and there's no admin email to tell", KindKey(kind));
                return;
            }
            var mail = WarningEmail(kind, limit);
            foreach (var to in admins) await sender.SendAsync(mail with { To = to }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Couldn't send the AI usage warning");
        }
    }

    public static OutgoingEmail WarningEmail(AiKind kind, int limit)
    {
        var what = kind == AiKind.Image ? $"{limit:N0} images" : $"{limit:N0} AI requests";
        var text = $"Cloakroom has used 80% of this month's {what}. At the limit, AI pauses until next month. " +
                   "To allow more, raise " + (kind == AiKind.Image ? "Cloakroom:Ai:MonthlyImageLimit" : "Cloakroom:Ai:MonthlyTextLimit") + ".";
        return new("", "Cloakroom AI is at 80% for this month", text, $"<p>{HtmlEncoder.Default.Encode(text)}</p>");
    }
}

public interface IAiUsageStore
{
    // The new count after adding one, or null when the count has already reached the limit.
    Task<int?> TryIncrementAsync(string month, string kind, int limit, CancellationToken ct);
    // True for exactly one caller per month and kind once the count reaches the threshold.
    Task<bool> ClaimWarningAsync(string month, string kind, int threshold, CancellationToken ct);
    Task<Dictionary<string, int>> ReadAsync(string month, CancellationToken ct);
}

// One row per month and kind. MERGE with HOLDLOCK makes the check and the increment one atomic step, so api and
// worker replicas counting at once can't take the count past the limit.
public sealed class SqlAiUsageStore(CloakroomDb db) : IAiUsageStore
{
    internal const string IncrementSql = """
        SET NOCOUNT ON;
        MERGE [AiUsage] WITH (HOLDLOCK) AS t
        USING (SELECT {0} AS [Month], {1} AS [Kind]) AS s ON t.[Month] = s.[Month] AND t.[Kind] = s.[Kind]
        WHEN MATCHED AND t.[Count] < {2} THEN UPDATE SET [Count] = t.[Count] + 1
        WHEN NOT MATCHED AND {2} > 0 THEN INSERT ([Month], [Kind], [Count]) VALUES (s.[Month], s.[Kind], 1)
        OUTPUT inserted.[Count] AS [Value];
        """;

    public async Task<int?> TryIncrementAsync(string month, string kind, int limit, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<int>(IncrementSql, month, kind, limit).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> ClaimWarningAsync(string month, string kind, int threshold, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE [AiUsage] SET [WarnedAt] = SYSDATETIMEOFFSET() WHERE [Month] = {0} AND [Kind] = {1} AND [WarnedAt] IS NULL AND [Count] >= {2}",
            [month, kind, threshold], ct) == 1;

    public async Task<Dictionary<string, int>> ReadAsync(string month, CancellationToken ct) =>
        (await db.Database.SqlQueryRaw<AiUsageRow>("SELECT [Kind], [Count] FROM [AiUsage] WHERE [Month] = {0}", month).ToListAsync(ct))
            .ToDictionary(r => r.Kind, r => r.Count);

    private sealed class AiUsageRow
    {
        public string Kind { get; set; } = "";
        public int Count { get; set; }
    }
}

public static class AiUsageSchema
{
    public static readonly string[] Steps =
    [
        """
        IF OBJECT_ID(N'[AiUsage]') IS NULL
            CREATE TABLE [AiUsage] (
                [Month] char(7) NOT NULL,
                [Kind] varchar(10) NOT NULL,
                [Count] int NOT NULL,
                [WarnedAt] datetimeoffset NULL,
                CONSTRAINT [PK_AiUsage] PRIMARY KEY ([Month], [Kind]));
        """,
    ];
}

public static class AiBudgetSetup
{
    public static IServiceCollection AddAiBudget(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IAiUsageStore, SqlAiUsageStore>();
        services.TryAddScoped<AiBudget>();
        return services;
    }
}
