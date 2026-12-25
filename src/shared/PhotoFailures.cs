using System.Net;
using Microsoft.EntityFrameworkCore.Storage;

namespace Cloakroom;

// Tells a photo job that failed because a service was briefly busy or down from one that failed for good.
// Busy failures come back on their own: the job retries with backoff, and after that the piece is marked for a catalog redo.
// Only failures for good are shown as "couldn't be processed".
public static class PhotoFailures
{
    // The jobs that process a garment's photo. Their state is what the photo's status and its Retry button show.
    public static readonly string[] JobKinds = ["intake", "revise"];

    // How many times a job that keeps hitting a busy service runs before it's handed to the catalog redo.
    public const int TransientAttempts = 5;

    public const string Busy = "The image service was busy, so this photo will be made again later.";
    public const string Failed = "Couldn't process this photo. Retry from the garment page, or keep the original.";

    // What a failed job said before busy failures were told apart. They were nearly all the image service turning
    // requests away (429), so they're treated as busy and recovered.
    public static readonly string[] Legacy =
    [
        "Processing failed. Retry from the garment page, or keep the original.",
        "That took too long. Retry from the garment page, or keep the original.",
    ];

    public static readonly string[] TransientErrors = [Busy, .. Legacy];

    public static bool IsTransientError(string? error) => error is not null && TransientErrors.Contains(error);

    // Busy, rate limited, briefly down, or too slow. Shutdown cancellation is handled before this is asked.
    public static bool IsTransient(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case HttpRequestException http:
                    return http.StatusCode is null || IsTransientStatus((int)http.StatusCode);
                case Azure.RequestFailedException azure:
                    return azure.Status == 0 || IsTransientStatus(azure.Status);
                case TimeoutException or OperationCanceledException or IOException or RetryLimitExceededException:
                    return true;
            }
        }
        return false;
    }

    public static bool IsTransientStatus(int status) =>
        status is (int)HttpStatusCode.RequestTimeout or (int)HttpStatusCode.TooManyRequests or >= 500;

    // The wait before the job runs again: what the service asked for, otherwise 1, 2, 4 minutes and so on.
    // Capped so the retry comes back before the worker's sweep treats the job as abandoned.
    public static TimeSpan RetryDelay(int attempt, TimeSpan? retryAfter = null)
    {
        var max = TimeSpan.FromMinutes(5);
        var wait = retryAfter ?? TimeSpan.FromMinutes(Math.Pow(2, Math.Clamp(attempt - 1, 0, 10)));
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait > max ? max : wait;
    }

    // The wait between busy responses within one image request: what the service asked for, otherwise 5, 10, 20 seconds.
    public static TimeSpan InJobDelay(int attempt, TimeSpan? retryAfter = null)
    {
        var max = TimeSpan.FromSeconds(30);
        var wait = retryAfter ?? TimeSpan.FromSeconds(5 * Math.Pow(2, Math.Clamp(attempt, 0, 10)));
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait > max ? max : wait;
    }
}

// The image service still turned requests away after waiting in the job. RetryAfter is what it last asked for.
public sealed class ImageServiceBusyException(HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException($"The image service is busy ({(int)status}).", null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
