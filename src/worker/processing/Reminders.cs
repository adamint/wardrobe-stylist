using System.Diagnostics;
using Azure.Storage.Queues.Models;

namespace Cloakroom.Worker;

// Reads reminder ticks. Each one waits invisible in the "reminders" queue until it's due, and the worker's queue
// scaler only counts visible messages, so the worker (and the database) sleep until then.
public sealed class ReminderQueueWorker(StorageReminderQueue reminders, IServiceScopeFactory scopes, ILogger<ReminderQueueWorker> logger) : BackgroundService
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await reminders.EnsureAsync(stoppingToken);
                QueueMessage[] messages = await reminders.Queue.ReceiveMessagesAsync(maxMessages: 4, visibilityTimeout: TimeSpan.FromMinutes(5), stoppingToken);
                foreach (var message in messages) await HandleAsync(message, stoppingToken);
                if (messages.Length == 0) await Task.Delay(PollEvery, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Reminder queue loop failed. Retrying shortly.");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }
    }

    private async Task HandleAsync(QueueMessage message, CancellationToken ct)
    {
        var tick = StorageReminderQueue.Parse(message.MessageText);
        await using var scope = scopes.CreateAsyncScope();
        if (tick is null)
        {
            await reminders.Queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
            return;
        }

        using var activity = ServiceDefaults.Activity.StartActivity("reminder tick", ActivityKind.Consumer);
        activity?.SetTag("cloakroom.tick_id", tick.TickId);
        try
        {
            await scope.ServiceProvider.GetRequiredService<ReminderRunner>().RunAsync(tick.TickId, () => DateTimeOffset.UtcNow, ct);
            await reminders.Queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Reminder tick {TickId} failed (attempt {Attempt}).", tick.TickId, message.DequeueCount);
            // The message comes back after its visibility timeout. After a few tries, give up on it and schedule a
            // fresh tick an hour out so one bad run can't keep the worker awake.
            if (message.DequeueCount < MaxAttempts) return;
            await reminders.Queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
            try
            {
                var now = DateTimeOffset.UtcNow;
                await scope.ServiceProvider.GetRequiredService<ReminderScheduler>().ScheduleAsync(now, tick.TickId, now.AddHours(1), ct);
            }
            catch (Exception again) when (again is not OperationCanceledException)
            {
                logger.LogError(again, "Couldn't reschedule reminders after giving up on tick {TickId}.", tick.TickId);
            }
        }
    }
}
