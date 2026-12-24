using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

// Azure SQL serverless pauses when nobody's using Cloakroom. The first queries after that fail for up to a minute
// while it resumes. EF's retry strategy rides out most of that; when it runs out, the client is told to try again
// shortly instead of getting an opaque 500.
public static class Waking
{
    public const string Code = "waking-up";
    public const int RetryAfterSeconds = 5;

    // Resuming, failover, throttling and timeout errors from Azure SQL. All of them clear up on their own.
    private static readonly HashSet<int> Numbers = [40613, 40197, 40501, 49918, 49919, 49920, 4060, 233, 10928, 10929, -2];

    public static bool IsDatabaseWaking(Exception? ex)
    {
        for (var depth = 0; ex is not null && depth < 10; depth++, ex = ex.InnerException)
        {
            if (ex is SqlException sql && (sql.Errors.Cast<SqlError>().Any(e => Numbers.Contains(e.Number)) || Numbers.Contains(sql.Number) || IsUnavailableMessage(sql.Message)))
                return true;
            if (ex is AggregateException aggregate && aggregate.InnerExceptions.Any(IsDatabaseWaking)) return true;
        }
        return false;
    }

    // "Database 'x' on server 'y' is not currently available. Please retry the connection later."
    private static bool IsUnavailableMessage(string message) =>
        message.Contains("is not currently available", StringComparison.OrdinalIgnoreCase);

    public static IApplicationBuilder UseWakingResponses(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        try
        {
            await next(context);
        }
        catch (Exception ex) when (!context.Response.HasStarted && IsDatabaseWaking(ex))
        {
            context.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger("Cloakroom.Waking")
                .LogWarning("The database isn't available yet: {Message}", ex.Message);
            context.Response.Clear();
            await WriteAsync(context);
        }
    });

    public static async Task WriteAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new { error = "Cloakroom is waking up. Try again in a moment.", code = Code });
    }
}

// Brings the database up to date (see Bootstrap) in the background, so the api starts listening straight away.
// Requests wait for it instead, which means the first one is answered the moment the database is ready rather than
// at the client's next retry. If it fails, the next request tries again.
public sealed class StartupGate(IServiceProvider services, ILogger<StartupGate> logger)
{
    private readonly Lock gate = new();
    private Task? current;

    public Task EnsureAsync()
    {
        lock (gate)
        {
            if (current is null || current.IsFaulted || current.IsCanceled)
                current = Task.Run(async () =>
                {
                    try
                    {
                        await Bootstrap.InitializeAsync(services);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Couldn't get the database ready. The next request tries again.");
                        throw;
                    }
                });
            return current;
        }
    }
}

public static class StartupGateSetup
{
    // Everything but the health probes needs the database: signing in, the session cookie and its keys included.
    public static IApplicationBuilder UseStartupGate(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/health") && !context.Request.Path.StartsWithSegments("/alive"))
            await context.RequestServices.GetRequiredService<StartupGate>().EnsureAsync().WaitAsync(context.RequestAborted);
        await next(context);
    });
}

public static class WakeEndpoint
{
    private static long lastTouch = long.MinValue / 2;

    // The web page calls this before anything else, so the api's container and the database start together
    // instead of one after the other. Nothing reads the answer.
    public static void MapWakeEndpoint(this WebApplication app) => app.MapGet("/api/wake", async (CloakroomDb db, HttpContext context, CancellationToken ct) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        // The gate has already reached the database. A warm api can still find it paused, so touch it again,
        // at most twice a minute however often this is called.
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastTouch);
        if (now - last > 30_000 && Interlocked.CompareExchange(ref lastTouch, now, last) == last)
            await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
        return Results.NoContent();
    }).AllowAnonymous();
}
