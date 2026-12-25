using System.Net;
using Azure.Storage.Blobs;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class WebIqTests
{
    [Fact]
    public async Task The_request_has_the_documented_shape_and_only_urls_and_titles_come_back()
    {
        var handler = new FakeHandler(_ => FakeHandler.Text("""
            { "webResults": [
              { "title": "Mongolian Cashmere Crewneck &amp; more", "url": "https://www.onequince.com/products/crewneck", "content": "long passage" },
              { "title": "No link" },
              { "title": "Local", "url": "file:///etc/passwd" } ] }
            """, "application/json"));
        using var client = new HttpClient(handler);

        var results = await WebIq.SearchAsync(client, "secret", "Quince crewneck gray sweater", null, TestContext.Current.CancellationToken);

        var (request, body) = Assert.Single(handler.Seen);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.microsoft.ai/v3/search/web", request.RequestUri!.ToString());
        Assert.Equal("secret", Assert.Single(request.Headers.GetValues("x-apikey")));
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("""{"query":"Quince crewneck gray sweater","maxResults":5,"language":"en","region":"US","contentFormat":"passage","maxLength":500,"safeSearch":"strict"}""", body);
        var only = Assert.Single(results!);
        Assert.Equal(new ListingCandidate("https://www.onequince.com/products/crewneck", "Mongolian Cashmere Crewneck & more", null, null), only);
    }

    [Fact]
    public async Task A_known_shop_is_passed_as_include_sites()
    {
        var handler = new FakeHandler(_ => FakeHandler.Text("""{ "webResults": [] }""", "application/json"));
        using var client = new HttpClient(handler);

        var results = await WebIq.SearchAsync(client, "k", "q", "onequince.com", TestContext.Current.CancellationToken);

        Assert.Empty(results!);
        Assert.EndsWith(""","includeSites":["onequince.com"]}""", handler.Seen[0].Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Refusals_mean_search_is_unavailable_and_are_not_retried(HttpStatusCode status)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(status));
        using var client = new HttpClient(handler);

        Assert.Null(await WebIq.SearchAsync(client, "k", "q", null, TestContext.Current.CancellationToken));
        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task The_monthly_allowance_stops_calls_and_resets_next_month()
    {
        using var store = new TestDb();
        var march = new DateTimeOffset(2026, 3, 31, 23, 0, 0, TimeSpan.Zero);
        var ct = TestContext.Current.CancellationToken;

        await using (var db = store.Open(Guid.Empty))
        {
            Assert.True(await WebIq.TryReserveAsync(db, 2, march, ct));
            Assert.True(await WebIq.TryReserveAsync(db, 2, march, ct));
            Assert.False(await WebIq.TryReserveAsync(db, 2, march, ct));
            Assert.True(await WebIq.TryReserveAsync(db, 2, march.AddHours(2), ct));
            Assert.False(await WebIq.TryReserveAsync(db, 0, march.AddHours(2), ct));
        }
        await using (var db = store.Open(Guid.Empty))
        {
            Assert.Equal(2, (await db.ApiUsage.SingleAsync(u => u.Key == "webiq:2026-03", ct)).Count);
            Assert.Equal(1, (await db.ApiUsage.SingleAsync(u => u.Key == "webiq:2026-04", ct)).Count);
        }
    }
}

public class OrderImportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static (ListingService Listings, CloakroomDb Db) Service(TestDb store, Guid owner)
    {
        var db = store.Open(owner);
        var current = new CurrentAccount { Id = owner };
        var queues = new FakeQueues();
        var options = Options.Create(new CloakroomOptions());
        var webIq = Options.Create(new WebIqOptions());
        var garments = new GarmentService(db, current, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")), new JobQueue(queues), Links.None,
            new FakeHttpFactory(new FakeHandler(_ => null)), options, webIq, NullLogger<GarmentService>.Instance);
        return (new ListingService(db, current, garments, Links.None, webIq), db);
    }

    private static OrderInput Order(string requestId, params OrderItem[] items) => new("Quince", "2023-11-02", "Q-123", [.. items], requestId);

    [Fact]
    public async Task An_order_is_added_once_and_pieces_already_owned_are_not_added_again()
    {
        using var store = new TestDb();
        var (listings, db) = Service(store, Adam);
        await using var _ = db;
        var crew = new OrderItem("Mongolian Cashmere Crewneck Sweater", "https://www.onequince.com/products/crewneck?variant=1", null, "M", "Gray", 50m, "USD", 1);
        var tee = new OrderItem("Organic Cotton Tee", null, "https://cdn.onequince.com/tee.jpg", "S", null, null, null, 2);

        var first = await listings.ImportOrderAsync(Order("order-1", crew, tee));
        var replay = await listings.ImportOrderAsync(Order("order-1", crew, tee));
        var again = await listings.ImportOrderAsync(Order("order-2",
            crew with { ProductUrl = "https://onequince.com/products/crewneck" },
            tee with { Name = "organic cotton tee" },
            tee with { Size = "L" }));

        Assert.Equal(2, first.Count);
        Assert.All(first, g => Assert.False(g.Duplicate));
        Assert.Equal(first, replay);
        Assert.Equal([true, true, false], again.Select(g => g.Duplicate));
        Assert.Equal(first.Select(g => g.Id), again.Take(2).Select(g => g.Id));
        Assert.Equal(3, await db.Garments.CountAsync(TestContext.Current.CancellationToken));

        var made = await db.Garments.SingleAsync(g => g.Id == first[0].Id, TestContext.Current.CancellationToken);
        Assert.Equal(GarmentStatus.Draft, made.Status);
        Assert.Equal("M", made.Size);
        Assert.Equal("gray", made.Color);
        Assert.Equal("confirmed", made.MatchStatus);
        Assert.Equal("searching", made.ListingStatus);
        Assert.Null(made.Brand);
        var note = await db.Evidence.SingleAsync(e => e.GarmentId == made.Id && e.Kind == "note", TestContext.Current.CancellationToken);
        Assert.Equal("$50.00", note.Price);
        Assert.Equal("From a Quince order: Order Q-123, ordered 2 November 2023.", note.Notes);
        // New pieces get a lookup job; owned pieces only a finished marker, so nothing extra is searched.
        Assert.Equal(3, await db.Jobs.CountAsync(j => j.Kind == "listing", TestContext.Current.CancellationToken));
        Assert.Equal(2, await db.Jobs.CountAsync(j => j.Kind == "import" && j.Status == JobStatus.Succeeded, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Each_color_of_one_product_is_its_own_piece()
    {
        using var store = new TestDb();
        var (listings, db) = Service(store, Adam);
        await using var _ = db;
        var black = new OrderItem("Ponto Performance Short", "https://vuori.com/products/ponto-short", null, "M", "Black", 89m, "USD", 1);

        var order = await listings.ImportOrderAsync(new OrderInput("Vuori", null, null, [black, black with { Color = "Light Taupe Heather" }], "order-1"));
        var link = await listings.CreateFromLinksAsync(["https://vuori.com/products/ponto-short"], "link-1", Ct, "M", "Dark Heather Green");
        var repeat = await listings.CreateFromLinksAsync(["https://vuori.com/products/ponto-short"], "link-2", Ct, "M", "black");

        Assert.Equal([false, false], order.Select(g => g.Duplicate));
        Assert.False(Assert.Single(link).Duplicate);
        Assert.Equal(order[0].Id, Assert.Single(repeat).Id);
        var green = await db.Garments.SingleAsync(g => g.Id == link[0].Id, Ct);
        // Set before the listing lookup runs, so it picks this colorway's photos.
        Assert.Equal(("dark heather green", "M"), (green.Color, green.Size));
        Assert.Contains("color", green.ConfirmedFields);
        Assert.Equal(3, await db.Garments.CountAsync(Ct));
    }

    [Fact]
    public async Task Bad_input_gets_a_friendly_error()
    {
        using var store = new TestDb();
        var (listings, db) = Service(store, Adam);
        await using var _ = db;

        var noShop = await Assert.ThrowsAsync<ServiceException>(() => listings.ImportOrderAsync(new OrderInput(" ", null, null, [new OrderItem("Tee", null, null, null, null, null, null, null)], "r1")));
        var badLink = await Assert.ThrowsAsync<ServiceException>(() => listings.ImportOrderAsync(Order("r2", new OrderItem("Tee", "http://127.0.0.1/admin", null, null, null, null, null, null))));
        var noLinks = await Assert.ThrowsAsync<ServiceException>(() => listings.CreateFromLinksAsync([" "], "r3"));

        Assert.Equal("Say which shop the order is from.", noShop.Message);
        Assert.StartsWith("This isn't a product link", badLink.Message);
        Assert.Equal("Add at least one product link.", noLinks.Message);
    }

    [Fact]
    public async Task Another_account_cannot_see_or_change_the_listing()
    {
        using var store = new TestDb();
        var (adams, adamDb) = Service(store, Adam);
        await using var _ = adamDb;
        var made = await adams.CreateFromLinksAsync(["https://www.onequince.com/products/silk-shirt"], "links-1");
        var id = Assert.Single(made).Id;

        var (theirs, otherDb) = Service(store, Other);
        await using var __ = otherDb;
        var find = await Assert.ThrowsAsync<ServiceException>(() => theirs.FindAsync(id, null, "find-1"));
        var use = await Assert.ThrowsAsync<ServiceException>(() => theirs.UseListingPhotoAsync(id, null));
        var mine = await Assert.ThrowsAsync<ServiceException>(() => theirs.UseMyPhotoAsync(id));

        Assert.All([find, use, mine], e => Assert.Equal(404, e.Status));
        // The same request id in another account is a different request.
        var theirOwn = await theirs.CreateFromLinksAsync(["https://www.onequince.com/products/silk-shirt"], "links-1");
        Assert.NotEqual(id, Assert.Single(theirOwn).Id);
        Assert.False(theirOwn[0].Duplicate);
    }
}

// Records sent messages; fails the first FailFirst sends.
internal sealed class FakeQueues : QueueServiceClient
{
    public readonly FakeQueue Queue = new();
    public override QueueClient GetQueueClient(string queueName) => Queue;
}

internal sealed class FakeQueue : QueueClient
{
    public int FailFirst;
    public int Calls;
    public int Waiting;
    public List<string> Sent { get; } = [];

    public override Task<Response<QueueProperties>> GetPropertiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Response.FromValue(QueuesModelFactory.QueueProperties(new Dictionary<string, string>(), Waiting), null!));

    public override Task<Response<SendReceipt>> SendMessageAsync(string messageText)
    {
        Calls++;
        if (Calls <= FailFirst) throw new RequestFailedException(503, "Unavailable");
        Sent.Add(messageText);
        return Task.FromResult<Response<SendReceipt>>(null!);
    }
}

public class JobRescueTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private static Job At(JobStatus status, int attempts, int createdMinutesAgo, int? startedMinutesAgo = null) => new() { Kind = "intake", RequestId = "r",
        Status = status, Attempts = attempts, CreatedAt = Now.AddMinutes(-createdMinutesAgo),
        StartedAt = startedMinutesAgo is { } s ? Now.AddMinutes(-s) : null,
    };

    [Fact]
    public void Stranded_uses_the_same_thresholds_as_the_worker_sweep()
    {
        Assert.True(JobRescue.IsStranded(At(JobStatus.Queued, 0, 4), Now));
        Assert.False(JobRescue.IsStranded(At(JobStatus.Queued, 0, 2), Now));
        Assert.True(JobRescue.IsStranded(At(JobStatus.Queued, 1, 30, 11), Now));
        Assert.False(JobRescue.IsStranded(At(JobStatus.Queued, 1, 30, 9), Now));
        Assert.True(JobRescue.IsStranded(At(JobStatus.Running, 1, 30, 11), Now));
        Assert.False(JobRescue.IsStranded(At(JobStatus.Running, 1, 30, 5), Now));
        Assert.False(JobRescue.IsStranded(At(JobStatus.Succeeded, 1, 30, 20), Now));
        Assert.False(JobRescue.IsStranded(At(JobStatus.Failed, 3, 30, 20), Now));
    }

    [Fact]
    public void A_background_job_waiting_its_turn_is_not_stranded()
    {
        var waiting = At(JobStatus.Queued, 0, 30);
        waiting.Background = true;
        Assert.False(JobRescue.IsStranded(waiting, Now));
        var lost = At(JobStatus.Queued, 0, 61);
        lost.Background = true;
        Assert.True(JobRescue.IsStranded(lost, Now));
    }

    [Fact]
    public void A_job_is_re_sent_at_most_once_a_minute()
    {
        var id = Guid.NewGuid();
        Assert.True(JobRescue.TryClaim(id, Now));
        Assert.False(JobRescue.TryClaim(id, Now.AddSeconds(30)));
        Assert.True(JobRescue.TryClaim(id, Now.AddSeconds(61)));
        Assert.True(JobRescue.TryClaim(Guid.NewGuid(), Now));
    }

    [Fact]
    public async Task Polling_re_sends_a_stranded_job_once_and_leaves_healthy_ones_alone()
    {
        var queues = new FakeQueues();
        var queue = new JobQueue(queues);
        var stranded = new Job { Kind = "intake", RequestId = Guid.NewGuid().ToString(), OwnerId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) };
        var fresh = new Job { Kind = "intake", RequestId = Guid.NewGuid().ToString(), OwnerId = Guid.NewGuid() };

        await queue.ResendStrandedAsync([stranded, fresh], NullLogger.Instance);
        await queue.ResendStrandedAsync([stranded, fresh], NullLogger.Instance);

        var sent = Assert.Single(queues.Queue.Sent);
        Assert.Contains(stranded.Id.ToString(), System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(sent)));
    }

    [Fact]
    public async Task A_job_waiting_behind_other_messages_is_not_sent_again()
    {
        var queues = new FakeQueues();
        queues.Queue.Waiting = 12;
        var waiting = new Job { Kind = "visualize", RequestId = Guid.NewGuid().ToString(), OwnerId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) };

        await new JobQueue(queues).ResendStrandedAsync([waiting], NullLogger.Instance);

        Assert.Empty(queues.Queue.Sent);
    }

    [Fact]
    public async Task Enqueue_tries_again_after_a_failed_send()
    {
        var queues = new FakeQueues();
        queues.Queue.FailFirst = 2;

        await new JobQueue(queues).EnqueueAsync(new Job { Kind = "intake", RequestId = Guid.NewGuid().ToString(), OwnerId = Guid.NewGuid() });

        Assert.Equal(3, queues.Queue.Calls);
        Assert.Single(queues.Queue.Sent);
    }
}

public class CandidatePhotoTests
{
    [Fact]
    public async Task Pictures_of_rejected_results_go_with_their_thumbnails_and_open_or_picked_ones_stay()
    {
        var owner = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        using var store = new TestDb();
        await using var db = store.Open(owner);
        var g = Wardrobe.Piece("Crewneck", "sweater");
        g.OwnerId = owner;
        db.Garments.Add(g);
        MediaAsset Picture(string kind, string? view = null)
        {
            var m = new MediaAsset { OwnerId = owner, GarmentId = g.Id, Kind = kind, BlobName = Guid.NewGuid().ToString(), ContentType = "image/jpeg", View = view };
            db.Media.Add(m);
            return m;
        }
        Evidence Result(string status, MediaAsset picture)
        {
            var e = new Evidence { OwnerId = owner, GarmentId = g.Id, Kind = "url", Url = $"https://shop.example/{Guid.NewGuid()}", Status = status, AssetId = picture.Id };
            db.Evidence.Add(e);
            return e;
        }
        var open = Picture("candidate");
        var picked = Picture("candidate");
        var rejected = Picture("candidate");
        var rejectedThumb = Picture("thumbnail", rejected.Id.ToString());
        var openThumb = Picture("thumbnail", open.Id.ToString());
        var listing = Picture("listing");
        Result("candidate", open);
        Result("confirmed", picked);
        var gone = Result("candidate", rejected);
        await db.SaveChangesAsync(ct);

        // Answered but not saved yet: the helper goes by what's in memory.
        gone.Status = "rejected";
        var stale = await Listings.StaleCandidateMediaAsync(db, g.Id, ct);

        Assert.Equal(new[] { rejected.Id, rejectedThumb.Id }.Order(), stale.Select(m => m.Id).Order());
        Assert.Null(gone.AssetId);
        Assert.DoesNotContain(stale, m => m.Id == open.Id || m.Id == openThumb.Id || m.Id == picked.Id || m.Id == listing.Id);
    }
}
