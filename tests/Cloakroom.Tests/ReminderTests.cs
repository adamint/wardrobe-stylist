using Microsoft.Extensions.Logging.Abstractions;

namespace Cloakroom.Tests;

public sealed class ReminderTests : IDisposable
{
    private readonly TestDb store = new();
    private readonly FakeQueue queue = new();
    private readonly FakeSender sender = new();
    private readonly Guid adam = Guid.CreateVersion7();

    public void Dispose() => store.Dispose();

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);
    private static DateTimeOffset Utc(string s) => DateTimeOffset.Parse(s + "Z", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void DigestSlotFollowsLondonAcrossTheClocksGoingForward()
    {
        // Clocks go forward at 01:00 UTC on Sunday 29 March 2026, so 18:00 that evening is 17:00 UTC.
        var next = ReminderPlanner.NextDigestSlot((int)DayOfWeek.Sunday, 18, Zone("Europe/London"), Utc("2026-03-28T12:00:00"));
        Assert.Equal(Utc("2026-03-29T17:00:00"), next);
        // A week earlier it was still GMT.
        var before = ReminderPlanner.NextDigestSlot((int)DayOfWeek.Sunday, 18, Zone("Europe/London"), Utc("2026-03-21T12:00:00"));
        Assert.Equal(Utc("2026-03-22T18:00:00"), before);
    }

    [Fact]
    public void SkippedAndRepeatedHoursResolveSensibly()
    {
        var newYork = Zone("America/New_York");
        // 02:00 on 8 March 2026 doesn't exist in New York: it lands just after the gap, 03:00 EDT.
        Assert.Equal(Utc("2026-03-08T07:00:00"), ReminderPlanner.ToUtc(new DateTime(2026, 3, 8, 2, 0, 0), newYork));
        // 01:00 on 1 November 2026 happens twice: the first one (EDT) wins.
        Assert.Equal(Utc("2026-11-01T05:00:00"), ReminderPlanner.ToUtc(new DateTime(2026, 11, 1, 1, 0, 0), newYork));
        var slot = ReminderPlanner.NextDigestSlot((int)DayOfWeek.Sunday, 2, newYork, Utc("2026-03-07T12:00:00"));
        Assert.Equal(Utc("2026-03-08T07:00:00"), slot);
    }

    [Fact]
    public void SlotsUseThePersonsOwnDay()
    {
        // Monday 09:00 in Tokyo is midnight UTC on the same Monday; in Los Angeles it's 17:00 UTC.
        var now = Utc("2026-06-14T12:00:00");
        Assert.Equal(Utc("2026-06-15T00:00:00"), ReminderPlanner.NextDigestSlot((int)DayOfWeek.Monday, 9, Zone("Asia/Tokyo"), now));
        Assert.Equal(Utc("2026-06-15T16:00:00"), ReminderPlanner.NextDigestSlot((int)DayOfWeek.Monday, 9, Zone("America/Los_Angeles"), now));
        Assert.Equal(Utc("2026-06-10T07:00:00"), ReminderPlanner.PackingDue(new DateOnly(2026, 6, 12), 2, Zone("Europe/London")));
    }

    [Fact]
    public void DigestIsDueOnceWithinADayAndNotBeforeItWasTurnedOn()
    {
        var london = Zone("Europe/London");
        var settings = new ReminderSettings { DigestEnabled = true, DigestDay = 0, DigestHour = 18, DigestFrom = Utc("2026-06-01T00:00:00") };
        var now = Utc("2026-06-14T17:30:00"); // Sunday 18:30 BST
        var plan = ReminderPlanner.Plan(settings, london, [], new HashSet<string>(), now);
        var due = Assert.Single(plan.Due);
        Assert.Equal("digest:2026-06-14", due.Key);
        Assert.Equal(now, plan.Next);

        var sent = new HashSet<string> { due.Key };
        plan = ReminderPlanner.Plan(settings, london, [], sent, now);
        Assert.Empty(plan.Due);
        Assert.Equal(Utc("2026-06-21T17:00:00"), plan.Next);

        // Turned on after this week's slot: nothing until next week.
        settings.DigestFrom = Utc("2026-06-14T17:10:00");
        Assert.Empty(ReminderPlanner.Plan(settings, london, [], new HashSet<string>(), now).Due);

        // More than a day late: skipped rather than sent days afterwards.
        settings.DigestFrom = null;
        Assert.Empty(ReminderPlanner.Plan(settings, london, [], new HashSet<string>(), Utc("2026-06-16T09:00:00")).Due);
    }

    [Fact]
    public void PackingReminderIsDueBeforeTheTripAndNotAfterItStarts()
    {
        var london = Zone("Europe/London");
        var settings = new ReminderSettings { PackingEnabled = true, PackingDaysBefore = 2 };
        var trip = new ReminderTrip(Guid.NewGuid(), new DateOnly(2026, 6, 12));
        var early = ReminderPlanner.Plan(settings, london, [trip], new HashSet<string>(), Utc("2026-06-09T12:00:00"));
        Assert.Empty(early.Due);
        Assert.Equal(Utc("2026-06-10T07:00:00"), early.Next);

        // Late (the trip was added the evening before) still sends.
        var late = ReminderPlanner.Plan(settings, london, [trip], new HashSet<string>(), Utc("2026-06-11T20:00:00"));
        Assert.Equal(ReminderPlanner.PackingKey(trip.Id, trip.StartDate), Assert.Single(late.Due).Key);

        // Once the trip has started there's nothing to remind about.
        var started = ReminderPlanner.Plan(settings, london, [trip], new HashSet<string>(), Utc("2026-06-12T09:00:00"));
        Assert.Empty(started.Due);
        Assert.Null(started.Next);
    }

    [Fact]
    public void TurnedOffMeansNothingIsPlanned()
    {
        var plan = ReminderPlanner.Plan(new ReminderSettings(), TimeZoneInfo.Utc,
            [new ReminderTrip(Guid.NewGuid(), new DateOnly(2026, 6, 12))], new HashSet<string>(), Utc("2026-06-11T12:00:00"));
        Assert.Empty(plan.Due);
        Assert.Null(plan.Next);
    }

    [Fact]
    public async Task NobodyOptedInSchedulesNoTick()
    {
        await SeedAsync(new ReminderSettings { AccountId = adam });
        using var db = store.Open(Guid.Empty);
        Assert.Null(await Scheduler(db).ScheduleAsync(Utc("2026-06-11T12:00:00")));
        Assert.Empty(queue.Sent);
    }

    [Fact]
    public async Task OneTickWaitsAndRepeatSchedulingDoesNotAddMore()
    {
        await SeedAsync(new ReminderSettings { AccountId = adam, DigestEnabled = true, DigestDay = 0, DigestHour = 18, TimeZone = "Europe/London" });
        var now = Utc("2026-06-10T12:00:00");
        using var db = store.Open(Guid.Empty);
        var scheduler = Scheduler(db);
        Assert.Equal(Utc("2026-06-14T17:00:00"), await scheduler.ScheduleAsync(now));
        Assert.Equal(Utc("2026-06-14T17:00:00"), await scheduler.ScheduleAsync(now.AddMinutes(5)));
        var (_, delay) = Assert.Single(queue.Sent);
        Assert.Equal(Utc("2026-06-14T17:00:00") - now, delay);

    }

    [Fact]
    public async Task AFarOffReminderWaitsAtMostSevenDays()
    {
        await SeedAsync(new ReminderSettings { AccountId = adam, PackingEnabled = true, TimeZone = "UTC" });
        using (var seed = store.Open(Guid.Empty))
        {
            seed.Trips.Add(new Trip { OwnerId = adam, Name = "Skye", StartDate = new DateOnly(2026, 8, 1), EndDate = new DateOnly(2026, 8, 5) });
            await seed.SaveChangesAsync();
        }
        var now = Utc("2026-06-10T12:00:00");
        using var db = store.Open(Guid.Empty);
        Assert.Equal(now.AddDays(7), await Scheduler(db).ScheduleAsync(now));
    }

    [Fact]
    public async Task RemindersLinkToThePublicOriginOverTheAddressSavedWithTheSettings()
    {
        await SeedAsync(new ReminderSettings { AccountId = adam, PackingEnabled = true, PackingDaysBefore = 2, TimeZone = "Europe/London", BaseUrl = "https://old-host.example" });
        using (var seed = store.Open(Guid.Empty))
        {
            seed.Trips.Add(new Trip { Id = Guid.NewGuid(), OwnerId = adam, Name = "Lisbon", StartDate = new DateOnly(2026, 6, 12), EndDate = new DateOnly(2026, 6, 15), Entries = [new TripEntry { Kind = "checklist", Label = "Passport" }] });
            await seed.SaveChangesAsync();
        }

        var now = Utc("2026-06-10T07:05:00");
        using (var db = store.Open(Guid.Empty)) await Scheduler(db).ScheduleAsync(now);
        using (var db = store.Open(Guid.Empty)) await Runner(db, "https://cloakroom.example/").RunAsync(queue.Sent.Single().TickId, () => now);

        var mail = Assert.Single(sender.Sent);
        Assert.DoesNotContain("old-host.example", mail.Text);
        Assert.StartsWith("<https://cloakroom.example/api/reminders/unsubscribe?token=", mail.Headers!["List-Unsubscribe"]);
    }

    [Fact]
    public async Task ATickSendsEachReminderOnceAndIgnoresStaleTicks()
    {
        await SeedAsync(new ReminderSettings { AccountId = adam, PackingEnabled = true, PackingDaysBefore = 2, TimeZone = "Europe/London", BaseUrl = "https://cloakroom.test" });
        var tripId = Guid.NewGuid();
        using (var seed = store.Open(Guid.Empty))
        {
            seed.Trips.Add(new Trip
            {
                Id = tripId, OwnerId = adam, Name = "Lisbon", StartDate = new DateOnly(2026, 6, 12), EndDate = new DateOnly(2026, 6, 15),
                Entries = [new TripEntry { Kind = "checklist", Label = "Passport" }, new TripEntry { Kind = "garment", Label = "Linen shirt", Packed = true }],
            });
            await seed.SaveChangesAsync();
        }

        var now = Utc("2026-06-10T07:05:00");
        using (var db = store.Open(Guid.Empty)) await Scheduler(db).ScheduleAsync(now);
        var tick = queue.Sent.Single().TickId;

        using (var db = store.Open(Guid.Empty)) await Runner(db).RunAsync(tick, () => now);
        var mail = Assert.Single(sender.Sent);
        Assert.Contains("Passport", mail.Text);
        Assert.DoesNotContain("- Linen shirt", mail.Text);
        Assert.Contains($"https://cloakroom.test/#/trips/{tripId}", mail.Text);
        Assert.StartsWith("<https://cloakroom.test/api/reminders/unsubscribe?token=", mail.Headers!["List-Unsubscribe"]);

        // The same message delivered again, and a fresh tick for the same moment, send nothing new.
        using (var db = store.Open(Guid.Empty)) await Runner(db).RunAsync(tick, () => now.AddMinutes(1));
        using (var db = store.Open(Guid.Empty)) await Runner(db).RunAsync((await Scheduler(db).StateAsync()).TickId ?? Guid.Empty, () => now.AddMinutes(2));
        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task AFailedSendIsRetriedLater()
    {
        await SeedAsync(new ReminderSettings { AccountId = adam, DigestEnabled = true, DigestDay = 0, DigestHour = 18, TimeZone = "UTC", BaseUrl = "https://cloakroom.test" });
        using (var seed = store.Open(Guid.Empty))
        {
            seed.Garments.Add(new Garment { OwnerId = adam, Name = "Gray coat", Status = GarmentStatus.Draft });
            await seed.SaveChangesAsync();
        }

        var now = Utc("2026-06-14T18:05:00");
        using (var db = store.Open(Guid.Empty)) await Scheduler(db).ScheduleAsync(now.AddHours(-1));
        sender.Fail = true;
        using (var db = store.Open(Guid.Empty)) await Runner(db).RunAsync(queue.Sent.Last().TickId, () => now);
        Assert.Empty(sender.Sent);
        using (var db = store.Open(Guid.Empty))
        {
            Assert.Empty(db.ReminderSends);
            // Retried an hour later rather than straight away.
            Assert.Equal(now.AddHours(1), (await Scheduler(db).StateAsync()).NextTickAt);
        }

        sender.Fail = false;
        using (var db = store.Open(Guid.Empty)) await Runner(db).RunAsync(queue.Sent.Last().TickId, () => now.AddHours(1));
        var mail = Assert.Single(sender.Sent);
        Assert.Contains("1 piece is waiting", mail.Text);
    }

    [Fact]
    public void UnsubscribeTokensOnlyWorkUnchanged()
    {
        var key = ReminderTokens.NewKey();
        var token = ReminderTokens.Create(key, adam, ReminderKinds.Digest);
        Assert.Equal((adam, ReminderKinds.Digest), ReminderTokens.Read(key, token));

        Assert.Null(ReminderTokens.Read(key, token.Replace(".digest.", ".packing.")));
        Assert.Null(ReminderTokens.Read(key, token[..^2] + (token[^2] == 'A' ? "BB" : "AA")));
        Assert.Null(ReminderTokens.Read(key, ReminderTokens.Create(key, Guid.NewGuid(), ReminderKinds.Digest).Split('.')[0] + token[token.IndexOf('.')..]));
        Assert.Null(ReminderTokens.Read(ReminderTokens.NewKey(), token));
        Assert.Null(ReminderTokens.Read(key, null));
        Assert.Null(ReminderTokens.Read(key, "nonsense"));
    }

    [Fact]
    public async Task UnsubscribeTurnsOffOnlyThatKind()
    {
        await SeedAsync(new ReminderSettings { AccountId = adam, PackingEnabled = true, DigestEnabled = true });
        using var db = store.Open(Guid.Empty);
        var scheduler = Scheduler(db);
        var key = (await scheduler.StateAsync()).SigningKey;

        Assert.False(await ReminderService.UnsubscribeAsync(db, scheduler, "tampered"));
        Assert.True(await ReminderService.UnsubscribeAsync(db, scheduler, ReminderTokens.Create(key, adam, ReminderKinds.Digest)));
        var settings = db.ReminderSettings.Single();
        Assert.False(settings.DigestEnabled);
        Assert.True(settings.PackingEnabled);
    }

    private async Task SeedAsync(ReminderSettings settings)
    {
        using var db = store.Open(Guid.Empty);
        db.Accounts.Add(new Account { Id = adam, Email = "adam@example.com", DisplayName = "Adam" });
        db.ReminderSettings.Add(settings);
        await db.SaveChangesAsync();
    }

    private ReminderScheduler Scheduler(CloakroomDb db) => new(db, queue, NullLogger<ReminderScheduler>.Instance);

    private ReminderRunner Runner(CloakroomDb db, string? publicOrigin = null) =>
        new(db, Scheduler(db), new ServiceCollection()
            .AddSingleton<IEmailSender>(sender)
            .AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [PublicOrigin.Key] = publicOrigin }).Build())
            .BuildServiceProvider(), NullLogger<ReminderRunner>.Instance);

    private sealed class FakeQueue : IReminderQueue
    {
        public List<(Guid TickId, TimeSpan Delay)> Sent { get; } = [];
        public Task SendAsync(Guid tickId, TimeSpan delay, CancellationToken ct = default)
        {
            Sent.Add((tickId, delay));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSender : IEmailSender
    {
        public List<OutgoingEmail> Sent { get; } = [];
        public bool Fail { get; set; }
        public Task SendAsync(OutgoingEmail email, CancellationToken ct)
        {
            if (Fail) throw new InvalidOperationException("Mail server said no.");
            Sent.Add(email);
            return Task.CompletedTask;
        }
    }
}
