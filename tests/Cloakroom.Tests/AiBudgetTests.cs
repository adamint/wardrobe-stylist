using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cloakroom.Tests;

public class AiBudgetTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Same contract as the SQL store: check and increment as one step.
    private sealed class MemoryStore : IAiUsageStore
    {
        private readonly Lock gate = new();
        public readonly Dictionary<(string, string), (int Count, bool Warned)> Rows = [];
        public int Calls;

        public Task<int?> TryIncrementAsync(string month, string kind, int limit, CancellationToken ct)
        {
            lock (gate)
            {
                Calls++;
                var row = Rows.GetValueOrDefault((month, kind));
                if (row.Count >= limit) return Task.FromResult<int?>(null);
                Rows[(month, kind)] = (row.Count + 1, row.Warned);
                return Task.FromResult<int?>(row.Count + 1);
            }
        }

        public Task<bool> ClaimWarningAsync(string month, string kind, int threshold, CancellationToken ct)
        {
            lock (gate)
            {
                var row = Rows.GetValueOrDefault((month, kind));
                if (row.Warned || row.Count < threshold) return Task.FromResult(false);
                Rows[(month, kind)] = (row.Count, true);
                return Task.FromResult(true);
            }
        }

        public Task<Dictionary<string, int>> ReadAsync(string month, CancellationToken ct)
        {
            lock (gate) return Task.FromResult(Rows.Where(r => r.Key.Item1 == month).ToDictionary(r => r.Key.Item2, r => r.Value.Count));
        }
    }

    private sealed class FailingStore : IAiUsageStore
    {
        public Task<int?> TryIncrementAsync(string month, string kind, int limit, CancellationToken ct) => throw new InvalidOperationException("down");
        public Task<bool> ClaimWarningAsync(string month, string kind, int threshold, CancellationToken ct) => throw new InvalidOperationException("down");
        public Task<Dictionary<string, int>> ReadAsync(string month, CancellationToken ct) => throw new InvalidOperationException("down");
    }

    private sealed class Outbox : IEmailSender
    {
        public readonly List<OutgoingEmail> Sent = [];
        public Task SendAsync(OutgoingEmail email, CancellationToken ct) { lock (Sent) Sent.Add(email); return Task.CompletedTask; }
    }

    private static IConfiguration Limits(int images, int text) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Cloakroom:Ai:MonthlyImageLimit"] = images.ToString(),
        ["Cloakroom:Ai:MonthlyTextLimit"] = text.ToString(),
    }).Build();

    private static AiBudget Budget(IAiUsageStore store, CloakroomDb db, IConfiguration config, TimeProvider time, Outbox? outbox = null)
    {
        var services = new ServiceCollection();
        if (outbox is not null) services.AddSingleton<IEmailSender>(outbox);
        return new AiBudget(store, db, config, time, services.BuildServiceProvider(), NullLogger<AiBudget>.Instance);
    }

    private static readonly DateTimeOffset March = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Counts_each_call_and_blocks_at_the_cap()
    {
        using var test = new TestDb();
        using var db = test.Open(Guid.Empty);
        var store = new MemoryStore();
        var budget = Budget(store, db, Limits(images: 2, text: 3), new Clock(March));

        Assert.True(await budget.TryUseAsync(AiKind.Image));
        Assert.True(await budget.TryUseAsync(AiKind.Image));
        Assert.False(await budget.TryUseAsync(AiKind.Image));
        Assert.True(await budget.IsPausedAsync(AiKind.Image));
        // Text has its own allowance.
        Assert.False(await budget.IsPausedAsync(AiKind.Text));
        Assert.True(await budget.TryUseAsync(AiKind.Text));
        Assert.Equal(new AiUsageSummary(2, 1, 2, 3), await budget.ThisMonthAsync());
    }

    [Fact]
    public async Task A_new_month_starts_from_zero()
    {
        using var test = new TestDb();
        using var db = test.Open(Guid.Empty);
        var clock = new Clock(new DateTimeOffset(2026, 3, 31, 23, 59, 0, TimeSpan.Zero));
        var budget = Budget(new MemoryStore(), db, Limits(images: 1, text: 1), clock);

        Assert.True(await budget.TryUseAsync(AiKind.Image));
        Assert.False(await budget.TryUseAsync(AiKind.Image));
        clock.Now = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.False(await budget.IsPausedAsync(AiKind.Image));
        Assert.True(await budget.TryUseAsync(AiKind.Image));
        Assert.Equal(1, (await budget.ThisMonthAsync()).Images);
    }

    [Fact]
    public void Month_is_utc()
    {
        // 8pm on March 31 in New York is already April in UTC.
        Assert.Equal("2026-04", AiBudget.MonthKey(new DateTimeOffset(2026, 3, 31, 20, 0, 0, TimeSpan.FromHours(-4))));
    }

    [Fact]
    public async Task Raising_the_limit_resumes_this_month()
    {
        using var test = new TestDb();
        using var db = test.Open(Guid.Empty);
        var store = new MemoryStore();
        var clock = new Clock(March);
        Assert.True(await Budget(store, db, Limits(1, 1), clock).TryUseAsync(AiKind.Text));
        Assert.False(await Budget(store, db, Limits(1, 1), clock).TryUseAsync(AiKind.Text));
        Assert.True(await Budget(store, db, Limits(1, 5), clock).TryUseAsync(AiKind.Text));
    }

    [Fact]
    public async Task Concurrent_calls_never_pass_the_cap()
    {
        using var test = new TestDb();
        using var db = test.Open(Guid.Empty);
        var store = new MemoryStore();
        var budget = Budget(store, db, Limits(images: 25, text: 25), new Clock(March));

        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => budget.TryUseAsync(AiKind.Image))));

        Assert.Equal(25, results.Count(r => r));
        Assert.Equal(25, (await budget.ThisMonthAsync()).Images);
    }

    [Fact]
    public async Task Emails_the_admin_once_a_month_per_kind_at_80_percent()
    {
        using var test = new TestDb();
        using (var seed = test.Open(Guid.Empty))
        {
            seed.Accounts.Add(new Account { Email = "adam@example.com", DisplayName = "Adam", IsAdmin = true });
            seed.Accounts.Add(new Account { Email = "mum@example.com", DisplayName = "Mum" });
            seed.Accounts.Add(new Account { Email = "old@example.com", DisplayName = "Old", IsAdmin = true, RevokedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
        }
        using var db = test.Open(Guid.Empty);
        var outbox = new Outbox();
        var clock = new Clock(March);
        var budget = Budget(new MemoryStore(), db, Limits(images: 10, text: 10), clock, outbox);

        for (var i = 0; i < 7; i++) await budget.TryUseAsync(AiKind.Image);
        Assert.Empty(outbox.Sent);
        await budget.TryUseAsync(AiKind.Image);
        var mail = Assert.Single(outbox.Sent);
        Assert.Equal("adam@example.com", mail.To);
        Assert.Contains("10 images", mail.Text);
        await budget.TryUseAsync(AiKind.Image);
        await budget.TryUseAsync(AiKind.Image);
        await budget.TryUseAsync(AiKind.Image);
        Assert.Single(outbox.Sent);

        // Text warns separately, and so does next month.
        for (var i = 0; i < 8; i++) await budget.TryUseAsync(AiKind.Text);
        Assert.Equal(2, outbox.Sent.Count);
        clock.Now = March.AddMonths(1);
        for (var i = 0; i < 8; i++) await budget.TryUseAsync(AiKind.Image);
        Assert.Equal(3, outbox.Sent.Count);
    }

    [Fact]
    public async Task An_unreachable_counter_skips_the_call()
    {
        using var test = new TestDb();
        using var db = test.Open(Guid.Empty);
        var budget = Budget(new FailingStore(), db, Limits(10, 10), new Clock(March));
        Assert.False(await budget.TryUseAsync(AiKind.Text));
    }

    [Fact]
    public void Defaults_apply_when_unset()
    {
        using var test = new TestDb();
        using var db = test.Open(Guid.Empty);
        var budget = Budget(new MemoryStore(), db, new ConfigurationBuilder().Build(), new Clock(March));
        Assert.Equal(1_500, budget.Limit(AiKind.Image));
        Assert.Equal(20_000, budget.Limit(AiKind.Text));
    }

    // Runs the real statements against SQL Server when CLOAKROOM_TEST_SQL has a connection string (for example the
    // local Aspire SQL container, pointed at a scratch database). Skipped otherwise.
    [Fact]
    public async Task Sql_store_is_atomic_under_concurrency()
    {
        var connection = Environment.GetEnvironmentVariable("CLOAKROOM_TEST_SQL");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connection), "Set CLOAKROOM_TEST_SQL to run against SQL Server.");
        CloakroomDb Open() => new(new DbContextOptionsBuilder<CloakroomDb>().UseSqlServer(connection).Options);

        await using (var setup = Open())
        {
            foreach (var step in AiUsageSchema.Steps) await setup.Database.ExecuteSqlRawAsync(step);
            await setup.Database.ExecuteSqlRawAsync("DELETE FROM [AiUsage] WHERE [Month] IN ('1999-01', '1999-02')");
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => Task.Run(async () =>
        {
            await using var db = Open();
            return await new SqlAiUsageStore(db).TryIncrementAsync("1999-01", "image", 25, CancellationToken.None);
        })));
        Assert.Equal(25, results.Count(r => r is not null));
        Assert.Equal(Enumerable.Range(1, 25), results.OfType<int>().Order());

        var claims = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            await using var db = Open();
            return await new SqlAiUsageStore(db).ClaimWarningAsync("1999-01", "image", 20, CancellationToken.None);
        })));
        Assert.Equal(1, claims.Count(c => c));

        await using var check = Open();
        var store = new SqlAiUsageStore(check);
        Assert.Equal(25, (await store.ReadAsync("1999-01", CancellationToken.None))["image"]);
        Assert.Null(await store.TryIncrementAsync("1999-01", "image", 25, CancellationToken.None));
        Assert.Equal(1, await store.TryIncrementAsync("1999-02", "image", 25, CancellationToken.None));
        Assert.Null(await store.TryIncrementAsync("1999-02", "text", 0, CancellationToken.None));
        await check.Database.ExecuteSqlRawAsync("DELETE FROM [AiUsage] WHERE [Month] IN ('1999-01', '1999-02')");
    }
}
