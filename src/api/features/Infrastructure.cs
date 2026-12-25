using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;

namespace Cloakroom.Api;

public sealed class MediaStore(BlobServiceClient service)
{
    private BlobContainerClient Container => service.GetBlobContainerClient(Blobs.Container);

    public async Task EnsureContainerAsync() => await Container.CreateIfNotExistsAsync(PublicAccessType.None);

    public async Task<string> UploadAsync(Guid ownerId, string kind, Stream content, string contentType, CancellationToken ct = default)
    {
        // Blob names start with the owner id so a whole account can be exported or deleted by prefix.
        var name = $"{ownerId:N}/{kind}/{Guid.CreateVersion7():N}";
        await Container.GetBlobClient(name).UploadAsync(content, new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
        }, ct);
        return name;
    }

    public async Task<Stream> OpenAsync(string blobName, CancellationToken ct = default) =>
        await Container.GetBlobClient(blobName).OpenReadAsync(cancellationToken: ct);

    public async Task DeleteAsync(string blobName) => await Container.GetBlobClient(blobName).DeleteIfExistsAsync();
}

public sealed class JobQueue(QueueServiceClient service)
{
    private QueueClient Queue => service.GetQueueClient(Blobs.JobQueue);
    private QueueClient Background => service.GetQueueClient(Blobs.BackgroundQueue);

    public async Task EnsureQueueAsync()
    {
        await Queue.CreateIfNotExistsAsync();
        await Background.CreateIfNotExistsAsync();
    }

    // For work nobody is waiting on, like catalog backfills. The worker drains it separately from the main queue.
    public async Task EnqueueBackgroundAsync(Job job) =>
        await Background.SendMessageAsync(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new JobMessage(job.Id, job.OwnerId))));

    // In Azure the worker sleeps until the queue has messages, so its sweep can't rescue a job whose message never
    // landed. Try a few times here, and ResendStrandedAsync re-sends from the api when a person checks on the job.
    public async Task EnqueueAsync(Job job)
    {
        var message = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new JobMessage(job.Id, job.OwnerId)));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Queue.SendMessageAsync(message);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt));
            }
        }
    }

    // Re-sends stranded jobs, at most once a minute each. A duplicate message is harmless: the worker claims jobs atomically.
    // A job never picked up while its queue still holds messages is waiting its turn, not lost, so it isn't sent again.
    public async Task ResendStrandedAsync(IEnumerable<Job> jobs, ILogger logger)
    {
        var now = DateTimeOffset.UtcNow;
        var waiting = new Dictionary<bool, bool>();
        foreach (var job in jobs)
        {
            if (!JobRescue.IsStranded(job, now)) continue;
            try
            {
                if (job.Attempts == 0)
                {
                    if (!waiting.TryGetValue(job.Background, out var busy))
                        waiting[job.Background] = busy = await JobRescue.HasMessagesAsync(job.Background ? Background : Queue);
                    if (busy) continue;
                }
                if (!JobRescue.TryClaim(job.Id, now)) continue;
                await (job.Background ? Background : Queue).SendMessageAsync(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new JobMessage(job.Id, job.OwnerId))));
                logger.LogInformation("Re-sent stranded job {JobId}", job.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't re-send stranded job {JobId}", job.Id);
            }
        }
    }
}

// The same thresholds as the worker's sweep (QueueWorker.SweepAsync).
public static class JobRescue
{
    public static readonly TimeSpan NeverPicked = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ResendEvery = TimeSpan.FromMinutes(1);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> LastSent = new();

    // Background jobs wait their turn behind each other, so only an hour without a pickup means the message was lost.
    public static readonly TimeSpan BackgroundNeverPicked = TimeSpan.FromHours(1);

    public static async Task<bool> HasMessagesAsync(QueueClient queue, CancellationToken ct = default) =>
        (await queue.GetPropertiesAsync(ct)).Value.ApproximateMessagesCount > 0;

    public static bool IsStranded(Job job, DateTimeOffset now) =>
        (job.Status == JobStatus.Queued && job.Attempts == 0 && job.CreatedAt < now - (job.Background ? BackgroundNeverPicked : NeverPicked))
        || (job.Status == JobStatus.Queued && job.Attempts > 0 && job.StartedAt < now - Abandoned)
        || (job.Status == JobStatus.Running && job.StartedAt < now - Abandoned);

    // True when this job hasn't been re-sent in the last minute, and records the send.
    public static bool TryClaim(Guid jobId, DateTimeOffset now)
    {
        if (LastSent.Count > 10_000)
        {
            foreach (var (id, at) in LastSent)
                if (at < now - ResendEvery) LastSent.TryRemove(id, out _);
        }
        while (true)
        {
            if (LastSent.TryGetValue(jobId, out var last))
            {
                if (now - last < ResendEvery) return false;
                if (LastSent.TryUpdate(jobId, now, last)) return true;
            }
            else if (LastSent.TryAdd(jobId, now)) return true;
        }
    }
}

// ImageSniffer, SafeFetch and PageInfo live in src/shared/Listings.cs so the worker uses the same rules.
