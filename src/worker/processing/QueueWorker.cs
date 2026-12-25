using System.Diagnostics;
using System.Text.Json;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

public sealed class QueueWorker(QueueServiceClient queues, IServiceScopeFactory scopes, ILogger<QueueWorker> logger) : BackgroundService
{
    private const int MaxAttempts = 3;
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    // Two loops: jobs someone is waiting on, like a try-on, never sit behind catalog backfills in the background queue.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var main = queues.GetQueueClient(Blobs.JobQueue);
        var background = queues.GetQueueClient(Blobs.BackgroundQueue);
        await main.CreateIfNotExistsAsync(cancellationToken: stoppingToken);
        await background.CreateIfNotExistsAsync(cancellationToken: stoppingToken);
        await Task.WhenAll(
            RunAsync(main, background, parallel: 2, sweep: true, stoppingToken),
            RunAsync(background, background, parallel: 1, sweep: false, stoppingToken));
    }

    private async Task RunAsync(QueueClient queue, QueueClient background, int parallel, bool sweep, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (sweep && DateTimeOffset.UtcNow - _lastSweep > TimeSpan.FromMinutes(1))
                {
                    await SweepAsync(queue, background, stoppingToken);
                    _lastSweep = DateTimeOffset.UtcNow;
                }

                QueueMessage[] messages = await queue.ReceiveMessagesAsync(maxMessages: parallel, visibilityTimeout: TimeSpan.FromMinutes(3), stoppingToken);
                if (messages.Length == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5), stoppingToken);
                    continue;
                }

                await Parallel.ForEachAsync(messages, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = stoppingToken },
                    async (message, ct) => await HandleAsync(queue, message, ct));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Queue loop for {Queue} failed. Retrying shortly.", queue.Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task HandleAsync(QueueClient queue, QueueMessage message, CancellationToken ct)
    {
        JobMessage? payload;
        try
        {
            payload = JsonSerializer.Deserialize<JobMessage>(Convert.FromBase64String(message.MessageText));
        }
        catch (Exception)
        {
            payload = null;
        }
        if (payload is null)
        {
            await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
            return;
        }

        using var activity = ServiceDefaults.Activity.StartActivity("process job", ActivityKind.Consumer);
        activity?.SetTag("cloakroom.job_id", payload.JobId);

        using var scope = scopes.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<JobProcessor>();
        var outcome = await processor.RunAsync(payload, MaxAttempts, ct);
        activity?.SetTag("cloakroom.outcome", outcome.ToString());

        // Finished or permanently failed jobs leave the queue. Retryable failures reappear after the visibility timeout, or the job's own delay.
        if (outcome is JobOutcome.Done or JobOutcome.Failed or JobOutcome.Skipped)
        {
            await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
        }
        else if (outcome == JobOutcome.Retry && processor.RetryDelay is { } wait)
        {
            // A busy service gets time to recover rather than the same short wait every time.
            await queue.UpdateMessageAsync(message.MessageId, message.PopReceipt, message.MessageText, wait, ct);
        }
        else if (outcome == JobOutcome.Busy)
        {
            await queue.UpdateMessageAsync(message.MessageId, message.PopReceipt, message.MessageText, TimeSpan.FromSeconds(30), ct);
        }
    }

    // If the api saved a job but couldn't enqueue it, pick it up here. Jobs are claimed atomically, so a duplicate message is harmless.
    private async Task SweepAsync(QueueClient queue, QueueClient background, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CloakroomDb>();
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-3);
        var backgroundCutoff = DateTimeOffset.UtcNow.AddHours(-1);
        var abandoned = DateTimeOffset.UtcNow.AddMinutes(-10);
        // A job waiting for a retry normally comes back with its message. If that message is lost, its last attempt goes stale.
        var stale = await db.Jobs.IgnoreQueryFilters()
            .Where(j => (j.Status == JobStatus.Queued && j.Attempts == 0 && (j.Background ? j.CreatedAt < backgroundCutoff : j.CreatedAt < cutoff))
                     || (j.Status == JobStatus.Queued && j.Attempts > 0 && j.StartedAt < abandoned)
                     || (j.Status == JobStatus.Running && j.StartedAt < abandoned))
            .Take(20).ToListAsync(ct);
        // A job never picked up while its queue still holds messages is waiting its turn, not lost.
        var waiting = new Dictionary<bool, bool>();
        foreach (var job in stale)
        {
            // A photo job whose message went missing is re-sent to the background queue, so it doesn't jump ahead of a try-on.
            if (job.Attempts == 0 && !job.Background && PhotoFailures.JobKinds.Contains(job.Kind))
            {
                job.Background = true;
                await db.Jobs.IgnoreQueryFilters().Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Background, true), ct);
            }
            if (job.Attempts == 0)
            {
                if (!waiting.TryGetValue(job.Background, out var busy))
                    waiting[job.Background] = busy = (await (job.Background ? background : queue).GetPropertiesAsync(ct)).Value.ApproximateMessagesCount > 0;
                if (busy) continue;
            }
            logger.LogInformation("Re-enqueueing job {JobId}", job.Id);
            await (job.Background ? background : queue).SendMessageAsync(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new JobMessage(job.Id, job.OwnerId))), ct);
        }
    }
}

public enum JobOutcome { Done, Retry, Failed, Skipped, Busy }
