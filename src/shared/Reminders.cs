using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Azure.Storage.Queues;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cloakroom;

// Optional email reminders, off until the person turns them on in Settings → Reminders.
public sealed class ReminderSettings
{
    [Key] public Guid AccountId { get; set; }
    public bool PackingEnabled { get; set; }
    public int PackingDaysBefore { get; set; } = ReminderPlanner.DefaultPackingDays;
    public bool DigestEnabled { get; set; }
    // 0 is Sunday, as DayOfWeek counts.
    public int DigestDay { get; set; } = (int)DayOfWeek.Sunday;
    public int DigestHour { get; set; } = 18;
    // Digests are only sent for slots after this, so turning one on or moving it doesn't send last week's straight away.
    public DateTimeOffset? DigestFrom { get; set; }
    // The browser's IANA zone, recorded whenever Settings is opened or saved.
    [MaxLength(64)] public string? TimeZone { get; set; }
    // Where the person opens Cloakroom, so emails sent from the worker can link back to it.
    [MaxLength(300)] public string? BaseUrl { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

// One row per reminder, claimed before it's sent. The unique key makes sure the same reminder never goes out twice.
public sealed class ReminderSend
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid AccountId { get; set; }
    [MaxLength(20)] public string Kind { get; set; } = "";
    [MaxLength(120)] public string Key { get; set; } = "";
    public DateTimeOffset ClaimedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
}

// A single row: the one tick waiting in the queue and the key that signs unsubscribe links.
public sealed class ReminderState
{
    [Key, DatabaseGenerated(DatabaseGeneratedOption.None)] public int Id { get; set; } = 1;
    public Guid? TickId { get; set; }
    public DateTimeOffset? NextTickAt { get; set; }
    [MaxLength(64)] public string SigningKey { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class ReminderModel
{
    public static void Configure(ModelBuilder b)
    {
        b.Entity<ReminderSettings>().ToTable("ReminderSettings");
        b.Entity<ReminderSend>(e =>
        {
            e.ToTable("ReminderSends");
            e.HasIndex(s => new { s.AccountId, s.Kind, s.Key }).IsUnique();
        });
        b.Entity<ReminderState>().ToTable("ReminderStates");
    }
}

public static class ReminderSchema
{
    public static readonly string[] Steps =
    [
        """
        IF OBJECT_ID(N'[ReminderSettings]') IS NULL
            CREATE TABLE [ReminderSettings] (
                [AccountId] uniqueidentifier NOT NULL CONSTRAINT [PK_ReminderSettings] PRIMARY KEY,
                [PackingEnabled] bit NOT NULL,
                [PackingDaysBefore] int NOT NULL,
                [DigestEnabled] bit NOT NULL,
                [DigestDay] int NOT NULL,
                [DigestHour] int NOT NULL,
                [DigestFrom] datetimeoffset NULL,
                [TimeZone] nvarchar(64) NULL,
                [BaseUrl] nvarchar(300) NULL,
                [UpdatedAt] datetimeoffset NOT NULL);
        """,
        """
        IF OBJECT_ID(N'[ReminderSends]') IS NULL
        BEGIN
            CREATE TABLE [ReminderSends] (
                [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_ReminderSends] PRIMARY KEY,
                [AccountId] uniqueidentifier NOT NULL,
                [Kind] nvarchar(20) NOT NULL,
                [Key] nvarchar(120) NOT NULL,
                [ClaimedAt] datetimeoffset NOT NULL,
                [SentAt] datetimeoffset NULL);
            CREATE UNIQUE INDEX [IX_ReminderSends_AccountId_Kind_Key] ON [ReminderSends] ([AccountId], [Kind], [Key]);
        END
        """,
        """
        IF OBJECT_ID(N'[ReminderStates]') IS NULL
            CREATE TABLE [ReminderStates] (
                [Id] int NOT NULL CONSTRAINT [PK_ReminderStates] PRIMARY KEY,
                [TickId] uniqueidentifier NULL,
                [NextTickAt] datetimeoffset NULL,
                [SigningKey] nvarchar(64) NOT NULL,
                [UpdatedAt] datetimeoffset NOT NULL);
        """,
    ];
}

public static class ReminderKinds
{
    public const string Packing = "packing";
    public const string Digest = "digest";
    public static bool IsKnown(string? kind) => kind is Packing or Digest;
}

public sealed record ReminderTrip(Guid Id, DateOnly StartDate);
public sealed record DueReminder(string Kind, string Key, DateTimeOffset DueAt, Guid? TripId = null);
public sealed record ReminderPlan(IReadOnlyList<DueReminder> Due, DateTimeOffset? Next);

// Works out what's due for one person and when the next thing will be. No I/O, so it's easy to test.
public static class ReminderPlanner
{
    public const int DefaultPackingDays = 2;
    public const int MaxPackingDays = 14;
    public const int PackingHour = 8;
    // A digest that's more than a day late (the app was down, say) is skipped rather than sent days later.
    public static readonly TimeSpan DigestGrace = TimeSpan.FromDays(1);

    public static TimeZoneInfo Zone(params string?[] ids)
    {
        foreach (var id in ids)
            if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)) return zone;
        return TimeZoneInfo.Utc;
    }

    public static DateTime LocalNow(DateTimeOffset now, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(now, zone).DateTime;

    // A wall-clock time in a zone as an instant. A time the clocks skip over (spring forward) moves to just after the
    // gap, and a time that happens twice (fall back) is the first of the two.
    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (zone.IsInvalidTime(local)) offset = zone.GetUtcOffset(local.AddHours(-3));
        else if (zone.IsAmbiguousTime(local)) offset = zone.GetAmbiguousTimeOffsets(local).Max();
        else offset = zone.GetUtcOffset(local);
        return new DateTimeOffset(local - offset, TimeSpan.Zero);
    }

    public static (DateOnly Date, DateTimeOffset At) LatestDigestSlot(int day, int hour, TimeZoneInfo zone, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(LocalNow(now, zone));
        var date = today.AddDays(-(((int)today.DayOfWeek - day + 7) % 7));
        var at = DigestAt(date, hour, zone);
        if (at > now)
        {
            date = date.AddDays(-7);
            at = DigestAt(date, hour, zone);
        }
        return (date, at);
    }

    public static DateTimeOffset NextDigestSlot(int day, int hour, TimeZoneInfo zone, DateTimeOffset now) =>
        DigestAt(LatestDigestSlot(day, hour, zone, now).Date.AddDays(7), hour, zone);

    public static DateTimeOffset PackingDue(DateOnly start, int daysBefore, TimeZoneInfo zone) =>
        ToUtc(start.AddDays(-daysBefore).ToDateTime(new TimeOnly(PackingHour, 0)), zone);

    public static string DigestKey(DateOnly date) => $"digest:{date:yyyy-MM-dd}";
    public static string PackingKey(Guid tripId, DateOnly start) => $"trip:{tripId:N}:{start:yyyy-MM-dd}";

    public static ReminderPlan Plan(ReminderSettings settings, TimeZoneInfo zone, IEnumerable<ReminderTrip> trips, ISet<string> sent, DateTimeOffset now)
    {
        var due = new List<DueReminder>();
        var upcoming = new List<DateTimeOffset>();

        if (settings.DigestEnabled)
        {
            var (date, at) = LatestDigestSlot(settings.DigestDay, settings.DigestHour, zone, now);
            var key = DigestKey(date);
            if (at >= (settings.DigestFrom ?? DateTimeOffset.MinValue) && now - at <= DigestGrace && !sent.Contains(key))
                due.Add(new(ReminderKinds.Digest, key, at));
            upcoming.Add(NextDigestSlot(settings.DigestDay, settings.DigestHour, zone, now));
        }

        if (settings.PackingEnabled)
        {
            var today = DateOnly.FromDateTime(LocalNow(now, zone));
            var days = Math.Clamp(settings.PackingDaysBefore, 1, MaxPackingDays);
            // A reminder that's late (the trip was added the day before, say) still goes out, as long as the trip hasn't started.
            foreach (var trip in trips.Where(t => t.StartDate > today))
            {
                var key = PackingKey(trip.Id, trip.StartDate);
                if (sent.Contains(key)) continue;
                var at = PackingDue(trip.StartDate, days, zone);
                if (at <= now) due.Add(new(ReminderKinds.Packing, key, at, trip.Id));
                else upcoming.Add(at);
            }
        }

        DateTimeOffset? next = due.Count > 0 ? now : upcoming.Count > 0 ? upcoming.Min() : null;
        return new(due, next);
    }

    private static DateTimeOffset DigestAt(DateOnly date, int hour, TimeZoneInfo zone) =>
        ToUtc(date.ToDateTime(new TimeOnly(Math.Clamp(hour, 0, 23), 0)), zone);
}

// Unsubscribe links work without signing in, so they carry an HMAC over the account and the kind of email.
public static class ReminderTokens
{
    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static string Create(string key, Guid accountId, string kind) =>
        $"{accountId:N}.{kind}.{Sign(key, accountId, kind)}";

    public static (Guid AccountId, string Kind)? Read(string key, string? token)
    {
        var parts = (token ?? "").Split('.');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var accountId) || !ReminderKinds.IsKnown(parts[1])) return null;
        var expected = Encoding.ASCII.GetBytes(Sign(key, accountId, parts[1]));
        var actual = Encoding.ASCII.GetBytes(parts[2]);
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? (accountId, parts[1]) : null;
    }

    private static string Sign(string key, Guid accountId, string kind)
    {
        var mac = HMACSHA256.HashData(Convert.FromBase64String(key), Encoding.UTF8.GetBytes($"{accountId:N}.{kind}"));
        return Convert.ToBase64String(mac, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

public sealed record ReminderTick(Guid TickId);

public interface IReminderQueue
{
    // The message stays invisible for `delay`, so the worker's queue scaler only wakes it when the tick is due.
    Task SendAsync(Guid tickId, TimeSpan delay, CancellationToken ct = default);
}

public sealed class StorageReminderQueue(QueueServiceClient service) : IReminderQueue
{
    public const string Name = "reminders";
    // Azure Storage hides a message for at most 7 days.
    public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(7);
    private static volatile bool created;

    public QueueClient Queue => service.GetQueueClient(Name);

    public async Task EnsureAsync(CancellationToken ct = default)
    {
        if (created) return;
        await Queue.CreateIfNotExistsAsync(cancellationToken: ct);
        created = true;
    }

    public async Task SendAsync(Guid tickId, TimeSpan delay, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        var message = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new ReminderTick(tickId)));
        var visibility = delay < TimeSpan.Zero ? TimeSpan.Zero : delay > MaxDelay ? MaxDelay : delay;
        // The default time to live is 7 days, which would expire a 7-day tick just as it became visible.
        await Queue.SendMessageAsync(message, visibility, TimeSpan.FromSeconds(-1), ct);
    }

    public static ReminderTick? Parse(string body)
    {
        try { return JsonSerializer.Deserialize<ReminderTick>(Convert.FromBase64String(body)); }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }
}

// Keeps exactly one tick waiting in the queue, due when the next reminder is. Nothing runs on a timer, so the worker
// and the database can stay asleep until then.
public sealed class ReminderScheduler(CloakroomDb db, IReminderQueue queue, ILogger<ReminderScheduler> logger)
{
    // A tick that should have fired this long ago is presumed lost and replaced.
    public static readonly TimeSpan Overdue = TimeSpan.FromMinutes(10);

    public async Task<ReminderState> StateAsync(CancellationToken ct = default)
    {
        var state = await db.ReminderStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
        if (state is not null) return state;
        db.ReminderStates.Add(new ReminderState { SigningKey = ReminderTokens.NewKey() });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { /* Someone else made it first. */ }
        db.ChangeTracker.Clear();
        return await db.ReminderStates.AsNoTracking().SingleAsync(s => s.Id == 1, ct);
    }

    // Everyone with a reminder turned on, with what they need for planning.
    public async Task<List<ReminderPerson>> PeopleAsync(DateTimeOffset now, Guid? onlyAccount = null, CancellationToken ct = default)
    {
        var settings = await db.ReminderSettings.AsNoTracking()
            .Where(s => (s.PackingEnabled || s.DigestEnabled) && (onlyAccount == null || s.AccountId == onlyAccount))
            .ToListAsync(ct);
        if (settings.Count == 0) return [];
        var ids = settings.Select(s => s.AccountId).ToList();
        var accounts = await db.Accounts.AsNoTracking().Where(a => ids.Contains(a.Id) && a.RevokedAt == null).ToDictionaryAsync(a => a.Id, ct);
        var earliest = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);
        var packers = settings.Where(s => s.PackingEnabled).Select(s => s.AccountId).ToList();
        var trips = packers.Count == 0 ? [] : await db.Trips.IgnoreQueryFilters().AsNoTracking()
            .Where(t => packers.Contains(t.OwnerId) && t.StartDate >= earliest)
            .Select(t => new { t.OwnerId, t.Id, t.StartDate }).ToListAsync(ct);
        var since = now.AddDays(-60);
        var sent = await db.ReminderSends.AsNoTracking().Where(s => ids.Contains(s.AccountId) && s.ClaimedAt >= since)
            .Select(s => new { s.AccountId, s.Key }).ToListAsync(ct);

        return settings.Where(s => accounts.ContainsKey(s.AccountId)).Select(s =>
        {
            var account = accounts[s.AccountId];
            return new ReminderPerson(s, account, ReminderPlanner.Zone(s.TimeZone, account.TimeZone),
                trips.Where(t => t.OwnerId == s.AccountId).Select(t => new ReminderTrip(t.Id, t.StartDate)).ToList(),
                sent.Where(x => x.AccountId == s.AccountId).Select(x => x.Key).ToHashSet());
        }).ToList();
    }

    public async Task<DateTimeOffset?> NextDueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        DateTimeOffset? next = null;
        foreach (var person in await PeopleAsync(now, ct: ct))
        {
            var plan = person.Plan(now);
            if (plan.Next is { } at && (next is null || at < next)) next = at;
        }
        return next;
    }

    // Called after reminder settings or trips change, and at the end of every tick (passing its id as consumed).
    // Makes sure one tick is waiting for the next due time, or for 7 days' time when that's further off.
    public async Task<DateTimeOffset?> ScheduleAsync(DateTimeOffset now, Guid? consumed = null, DateTimeOffset? notBefore = null, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var state = await StateAsync(ct);
            var target = await NextDueAsync(now, ct);
            if (target is null)
            {
                // Nobody has anything turned on. A tick still waiting finds nothing to do and clears itself.
                if (consumed is not null && state.TickId == consumed) await TryReplaceAsync(state.TickId, null, null, now, ct);
                return null;
            }

            var at = target.Value < now ? now : target.Value;
            if (at > now + StorageReminderQueue.MaxDelay) at = now + StorageReminderQueue.MaxDelay;
            if (notBefore is { } floor && at < floor) at = floor;

            if (state.TickId is not null && state.TickId != consumed && state.NextTickAt is { } pending && pending <= at && pending > now - Overdue)
                return pending;

            var tickId = Guid.NewGuid();
            await queue.SendAsync(tickId, at - now, ct);
            if (await TryReplaceAsync(state.TickId, tickId, at, now, ct))
            {
                logger.LogInformation("Next reminder tick {TickId} at {At:u}.", tickId, at);
                return at;
            }
            // Another change replaced the tick first. Ours finds it isn't current and does nothing; check theirs is soon enough.
        }
        return null;
    }

    private async Task<bool> TryReplaceAsync(Guid? expected, Guid? tickId, DateTimeOffset? at, DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            return await db.ReminderStates.Where(s => s.Id == 1 && s.TickId == expected)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.TickId, tickId).SetProperty(x => x.NextTickAt, at).SetProperty(x => x.UpdatedAt, now), ct) == 1;
        }
        var state = await db.ReminderStates.SingleAsync(s => s.Id == 1, ct);
        if (state.TickId != expected) return false;
        state.TickId = tickId;
        state.NextTickAt = at;
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }
}

public sealed record ReminderPerson(ReminderSettings Settings, Account Account, TimeZoneInfo Zone, IReadOnlyList<ReminderTrip> Trips, ISet<string> Sent)
{
    public ReminderPlan Plan(DateTimeOffset now) => ReminderPlanner.Plan(Settings, Zone, Trips, Sent, now);
}

public sealed record ReminderLinks(string BaseUrl, string SigningKey, Guid AccountId)
{
    public string Settings => $"{BaseUrl}/#/settings?section=reminders";
    public string Review => $"{BaseUrl}/#/review";
    public string Wardrobe => $"{BaseUrl}/#/wardrobe";
    public string Trip(Guid id) => $"{BaseUrl}/#/trips/{id}";
    public string Garment(Guid id) => $"{BaseUrl}/#/wardrobe/{id}";
    public string Unsubscribe(string kind) => $"{BaseUrl}/api/reminders/unsubscribe?token={Uri.EscapeDataString(ReminderTokens.Create(SigningKey, AccountId, kind))}";
}

public sealed record PackingEmailData(string DisplayName, Trip Trip, IReadOnlyList<string> ToPack, int PackedCount, IReadOnlyList<string> Weather);
public sealed record DigestPiece(Guid Id, string Name, DateTimeOffset? LastWornAt);
public sealed record DigestTrip(Guid Id, string Name, DateOnly StartDate, DateOnly EndDate);
public sealed record DigestEmailData(string DisplayName, int ReviewCount, IReadOnlyList<DigestPiece> Questions, IReadOnlyList<DigestPiece> NotWorn, IReadOnlyList<DigestTrip> Trips)
{
    public bool IsEmpty => ReviewCount == 0 && Questions.Count == 0 && NotWorn.Count == 0 && Trips.Count == 0;
}

// Plain, readable emails: short paragraphs, real links, and a way out at the bottom of every one.
public static class ReminderEmails
{
    private static string E(string s) => HtmlEncoder.Default.Encode(s);
    public static string Day(DateOnly date) => date.ToString("dddd, MMMM d", CultureInfo.InvariantCulture);
    private static string Short(DateOnly date) => date.ToString("MMM d", CultureInfo.InvariantCulture);

    public static OutgoingEmail Packing(string to, PackingEmailData data, ReminderLinks links, DateOnly today)
    {
        var trip = data.Trip;
        var name = string.IsNullOrWhiteSpace(trip.Name) ? trip.Destination : trip.Name;
        var days = trip.StartDate.DayNumber - today.DayNumber;
        var when = days switch { <= 0 => "today", 1 => "tomorrow", _ => $"on {Day(trip.StartDate)}" };
        var subject = $"Packing for {name}: you leave {when}";
        var tripLink = links.Trip(trip.Id);

        var text = new StringBuilder();
        var html = new StringBuilder();
        Para($"Hi {data.DisplayName},");
        Para($"{name} starts {when}.");
        if (data.ToPack.Count == 0)
            Para(data.PackedCount > 0 ? "Everything on the checklist is packed." : "The checklist is empty. Open the trip to add to it.");
        else
        {
            Para(data.PackedCount > 0 ? $"Still to pack ({data.PackedCount} already packed):" : "Still to pack:");
            List(data.ToPack);
        }
        if (data.Weather.Count > 0)
        {
            Para("Weather for the first days:");
            List(data.Weather);
        }
        Link("Open the trip", tripLink);
        Footer("packing reminders", ReminderKinds.Packing);
        return Build(subject);

        void Para(string s) { text.Append(s).Append("\n\n"); html.Append("<p>").Append(E(s)).Append("</p>\n"); }
        void List(IEnumerable<string> items)
        {
            foreach (var i in items) text.Append("- ").Append(i).Append('\n');
            text.Append('\n');
            html.Append("<ul>\n").AppendJoin("", items.Select(i => $"<li>{E(i)}</li>\n")).Append("</ul>\n");
        }
        void Link(string label, string url) { text.Append(label).Append(": ").Append(url).Append("\n\n"); html.Append($"<p><a href=\"{E(url)}\">{E(label)}</a></p>\n"); }
        void Footer(string what, string kind) => AppendFooter(text, html, what, links, kind);
        OutgoingEmail Build(string s) => new(to, s, text.ToString().TrimEnd() + "\n", html.ToString(), Headers(links, ReminderKinds.Packing));
    }

    public static OutgoingEmail Digest(string to, DigestEmailData data, ReminderLinks links, DateOnly today)
    {
        var text = new StringBuilder();
        var html = new StringBuilder();
        Para($"Hi {data.DisplayName},");

        if (data.ReviewCount > 0)
        {
            Heading("Waiting in Review");
            Para(data.ReviewCount == 1 ? "1 piece is waiting for you to check." : $"{data.ReviewCount} pieces are waiting for you to check.");
            Link("Open Review", links.Review);
        }
        if (data.Questions.Count > 0)
        {
            Heading("Questions for you");
            Items(data.Questions.Select(q => (q.Name, links.Garment(q.Id))));
        }
        if (data.NotWorn.Count > 0)
        {
            Heading("Not worn in a while");
            Para("Not worn for 90 days or more.");
            Items(data.NotWorn.Select(p => ($"{p.Name} ({(p.LastWornAt is { } w ? $"last worn {Short(DateOnly.FromDateTime(w.UtcDateTime))}" : "not worn yet")})", links.Garment(p.Id))));
        }
        if (data.Trips.Count > 0)
        {
            Heading("Coming up");
            Items(data.Trips.Select(t => ($"{t.Name}, {Short(t.StartDate)} to {Short(t.EndDate)}", links.Trip(t.Id))));
        }
        AppendFooter(text, html, "the weekly digest", links, ReminderKinds.Digest);
        return new(to, $"Your Cloakroom week, {Short(today)}", text.ToString().TrimEnd() + "\n", html.ToString(), Headers(links, ReminderKinds.Digest));

        void Heading(string s) { text.Append(s.ToUpperInvariant()).Append('\n'); html.Append("<h2 style=\"font-size:1.1em;margin:1.4em 0 .4em\">").Append(E(s)).Append("</h2>\n"); }
        void Para(string s) { text.Append(s).Append("\n\n"); html.Append("<p>").Append(E(s)).Append("</p>\n"); }
        void Link(string label, string url) { text.Append(label).Append(": ").Append(url).Append("\n\n"); html.Append($"<p><a href=\"{E(url)}\">{E(label)}</a></p>\n"); }
        void Items(IEnumerable<(string Label, string Url)> items)
        {
            var list = items.ToList();
            foreach (var (label, url) in list) text.Append("- ").Append(label).Append(": ").Append(url).Append('\n');
            text.Append('\n');
            html.Append("<ul>\n").AppendJoin("", list.Select(i => $"<li><a href=\"{E(i.Url)}\">{E(i.Label)}</a></li>\n")).Append("</ul>\n");
        }
    }

    private static void AppendFooter(StringBuilder text, StringBuilder html, string what, ReminderLinks links, string kind)
    {
        var off = links.Unsubscribe(kind);
        text.Append("--\n")
            .Append($"You're getting this because you turned on {what} in Cloakroom.\n")
            .Append($"Change your reminders: {links.Settings}\n")
            .Append($"Stop {what}: {off}\n");
        html.Append("<hr style=\"border:0;border-top:1px solid #ddd;margin:2em 0 1em\">\n")
            .Append($"<p style=\"color:#666;font-size:.9em\">You're getting this because you turned on {E(what)} in Cloakroom. ")
            .Append($"<a href=\"{E(links.Settings)}\">Change your reminders</a> or <a href=\"{E(off)}\">stop {E(what)}</a>.</p>\n");
    }

    // RFC 8058 one-click unsubscribe, so mail apps can show their own unsubscribe button.
    private static Dictionary<string, string> Headers(ReminderLinks links, string kind) => new()
    {
        ["List-Unsubscribe"] = $"<{links.Unsubscribe(kind)}>",
        ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
    };
}

// Runs one tick: sends whatever is due, then schedules the next tick.
public sealed class ReminderRunner(CloakroomDb db, ReminderScheduler scheduler, IServiceProvider services, ILogger<ReminderRunner> logger)
{
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);
    public const int NotWornDays = 90;

    public async Task RunAsync(Guid tickId, Func<DateTimeOffset> clock, CancellationToken ct = default)
    {
        var now = clock();
        var state = await scheduler.StateAsync(ct);
        if (state.TickId != tickId)
        {
            // A tick that was replaced, or delivered twice. Only check that the current one hasn't been lost.
            await scheduler.ScheduleAsync(now, ct: ct);
            return;
        }

        var sender = services.GetService<IEmailSender>();
        var failed = false;
        if (sender is null)
        {
            logger.LogWarning("Reminders are due but email isn't set up for the worker.");
            failed = true;
        }
        else
        {
            foreach (var person in await scheduler.PeopleAsync(now, ct: ct))
            {
                foreach (var due in person.Plan(now).Due)
                {
                    if (!await SendOneAsync(person, due, state.SigningKey, sender, now, ct)) failed = true;
                }
            }
        }

        var after = clock();
        await scheduler.ScheduleAsync(after, tickId, failed ? after + RetryAfterFailure : null, ct);
    }

    // Claims the reminder first. If the claim already exists it was sent (or is being sent) by another tick.
    // A failed send drops the claim so a later tick tries again.
    public async Task<bool> SendOneAsync(ReminderPerson person, DueReminder due, string signingKey, IEmailSender sender, DateTimeOffset now, CancellationToken ct = default)
    {
        var accountId = person.Account.Id;
        if (await db.ReminderSends.AnyAsync(s => s.AccountId == accountId && s.Kind == due.Kind && s.Key == due.Key, ct)) return true;
        var claim = new ReminderSend { AccountId = accountId, Kind = due.Kind, Key = due.Key, ClaimedAt = now };
        db.ReminderSends.Add(claim);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return true;
        }

        try
        {
            var email = await ComposeAsync(person, due, signingKey, now, ct);
            if (email is not null) await sender.SendAsync(email, ct);
            claim.SentAt = now;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Sent {Kind} reminder {Key} to {AccountId}{Skipped}.", due.Kind, due.Key, accountId, email is null ? " (nothing to say, skipped)" : "");
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Couldn't send {Kind} reminder {Key} to {AccountId}.", due.Kind, due.Key, accountId);
            db.ReminderSends.Remove(claim);
            await db.SaveChangesAsync(CancellationToken.None);
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<OutgoingEmail?> ComposeAsync(ReminderPerson person, DueReminder due, string signingKey, DateTimeOffset now, CancellationToken ct = default)
    {
        var account = person.Account;
        // The public origin wins over the address saved with the settings, so links follow a move to a new domain.
        var baseUrl = PublicOrigin.From(services.GetService<IConfiguration>()) ?? (person.Settings.BaseUrl ?? "").TrimEnd('/');
        var links = new ReminderLinks(baseUrl, signingKey, account.Id);
        var today = DateOnly.FromDateTime(ReminderPlanner.LocalNow(now, person.Zone));
        if (due.Kind == ReminderKinds.Packing)
        {
            var trip = await db.Trips.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(t => t.Id == due.TripId && t.OwnerId == account.Id, ct);
            if (trip is null) return null;
            // Lines for a piece in Recently deleted are left out, as they are on the trip page.
            var deleted = (await db.Garments.IgnoreQueryFilters().AsNoTracking().Where(g => g.OwnerId == account.Id && g.DeletedAt != null)
                .Select(g => g.Id).ToListAsync(ct)).ToHashSet();
            var packable = trip.Entries.Where(e => e.Kind != "outfit" && !(e.GarmentId is { } gid && deleted.Contains(gid))).ToList();
            var toPack = packable.Where(e => !e.Packed).Select(e => e.Label).Where(l => !string.IsNullOrWhiteSpace(l))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var weather = await WeatherAsync(trip, ct);
            return ReminderEmails.Packing(account.Email, new(account.DisplayName, trip, toPack, packable.Count(e => e.Packed), weather), links, today);
        }

        var data = await DigestAsync(account.Id, account.DisplayName, today, now, ct);
        return data.IsEmpty ? null : ReminderEmails.Digest(account.Email, data, links, today);
    }

    public async Task<DigestEmailData> DigestAsync(Guid accountId, string displayName, DateOnly today, DateTimeOffset now, CancellationToken ct = default)
    {
        var garments = db.Garments.IgnoreQueryFilters().AsNoTracking().Where(g => g.OwnerId == accountId && g.DeletedAt == null);
        var reviewCount = await garments.CountAsync(g => g.Status == GarmentStatus.Draft, ct);
        var questions = await garments.Where(g => g.Status != GarmentStatus.Archived && g.PendingQuestion != null)
            .OrderBy(g => g.CreatedAt).Take(5).Select(g => new DigestPiece(g.Id, g.Name, g.LastWornAt)).ToListAsync(ct);
        var cutoff = now.AddDays(-NotWornDays);
        var notWorn = await garments.Where(g => g.Status == GarmentStatus.Active && (g.LastWornAt ?? g.CreatedAt) < cutoff)
            .OrderBy(g => g.LastWornAt ?? g.CreatedAt).Take(5).Select(g => new DigestPiece(g.Id, g.Name, g.LastWornAt)).ToListAsync(ct);
        var horizon = today.AddDays(30);
        var trips = await db.Trips.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.OwnerId == accountId && t.EndDate >= today && t.StartDate <= horizon)
            .OrderBy(t => t.StartDate).Take(5).Select(t => new DigestTrip(t.Id, t.Name == "" ? t.Destination : t.Name, t.StartDate, t.EndDate)).ToListAsync(ct);
        return new(displayName, reviewCount, questions.Select(Named).ToList(), notWorn.Select(Named).ToList(), trips);

        static DigestPiece Named(DigestPiece p) => string.IsNullOrWhiteSpace(p.Name) ? p with { Name = "Unnamed piece" } : p;
    }

    private static int Fahrenheit(double celsius) => (int)Math.Floor(celsius * 9 / 5 + 32 + 0.5);

    // A fresh forecast for the first stop when the worker can reach Open-Meteo, otherwise what the trip page last saved.
    private async Task<IReadOnlyList<string>> WeatherAsync(Trip trip, CancellationToken ct)
    {
        var first = trip.Days.OrderBy(d => d.Date).Take(3).ToList();
        var stored = first.Select(d => $"{d.Date.ToString("ddd, MMM d", CultureInfo.InvariantCulture)}, {d.Place}: {(d.IsForecast ? "" : "typically ")}{d.Summary}").ToList();
        var stop = trip.Stops.FirstOrDefault();
        var http = services.GetService<IHttpClientFactory>();
        if (http is null || stop?.Latitude is not { } lat || stop.Longitude is not { } lon) return stored;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var end = trip.StartDate.AddDays(Math.Min(3, Math.Max(1, stop.Days)) - 1);
            using var doc = JsonDocument.Parse(await http.CreateClient("weather").GetStringAsync(FormattableString.Invariant(
                $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&daily=temperature_2m_max,temperature_2m_min,precipitation_probability_max&timezone=auto&start_date={trip.StartDate:yyyy-MM-dd}&end_date={end:yyyy-MM-dd}"), timeout.Token));
            var daily = doc.RootElement.GetProperty("daily");
            var lines = new List<string>();
            for (var i = 0; i < daily.GetProperty("time").GetArrayLength(); i++)
            {
                var date = DateOnly.Parse(daily.GetProperty("time")[i].GetString()!, CultureInfo.InvariantCulture);
                var high = daily.GetProperty("temperature_2m_max")[i];
                var low = daily.GetProperty("temperature_2m_min")[i];
                var rain = daily.GetProperty("precipitation_probability_max")[i];
                if (high.ValueKind != JsonValueKind.Number || low.ValueKind != JsonValueKind.Number) return stored;
                var wet = rain.ValueKind == JsonValueKind.Number && rain.GetDouble() >= 30 ? $", {rain.GetDouble():0}% chance of rain" : "";
                lines.Add($"{date.ToString("ddd, MMM d", CultureInfo.InvariantCulture)}, {stop.Label ?? stop.Place}: {Fahrenheit(low.GetDouble())}–{Fahrenheit(high.GetDouble())}°F{wet}");
            }
            return lines.Count > 0 ? lines : stored;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return stored;
        }
    }
}

public static class ReminderServices
{
    // What both api and worker need. The api adds its endpoints and the worker its queue reader on top.
    public static IServiceCollection AddReminderCore(this IServiceCollection services)
    {
        services.AddSingleton<StorageReminderQueue>();
        services.AddSingleton<IReminderQueue>(sp => sp.GetRequiredService<StorageReminderQueue>());
        services.AddScoped<ReminderScheduler>();
        services.AddScoped<ReminderRunner>();
        return services;
    }
}
