using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cloakroom.Api;

public static class ReceiptSchema
{
    public static readonly string[] Steps =
    [
        // Mailbox connections and their searches were withdrawn before release. Only development databases ever had these tables.
        "IF OBJECT_ID(N'[PurchaseConnections]') IS NOT NULL DROP TABLE [PurchaseConnections];",
        "IF OBJECT_ID(N'[ReceiptSearches]') IS NOT NULL DROP TABLE [ReceiptSearches];",
        """
        IF OBJECT_ID(N'[ReceiptUploads]') IS NULL
        BEGIN
            CREATE TABLE [ReceiptUploads] (
                [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_ReceiptUploads] PRIMARY KEY,
                [OwnerId] uniqueidentifier NOT NULL,
                [GarmentId] uniqueidentifier NOT NULL,
                [JobId] uniqueidentifier NULL,
                [Source] nvarchar(20) NOT NULL,
                [Status] nvarchar(20) NOT NULL,
                [Found] int NOT NULL,
                [Summary] nvarchar(500) NULL,
                [UploadBlob] nvarchar(300) NULL,
                [FileName] nvarchar(200) NULL,
                [CreatedAt] datetimeoffset NOT NULL,
                [CompletedAt] datetimeoffset NULL);
            CREATE INDEX [IX_ReceiptUploads_OwnerId_GarmentId] ON [ReceiptUploads] ([OwnerId], [GarmentId]);
        END
        """,
    ];
}

public sealed record ReceiptTextRequest(string? Text);

// Receipts someone adds to a garment: an .eml, a PDF, a screenshot or pasted order text. Everything is scoped to the signed-in person.
public sealed class ReceiptService(
    CloakroomDb db, CurrentAccount current, MediaStore media, JobQueue queue, GarmentService garments,
    IOptions<CloakroomOptions> options, ILogger<ReceiptService> logger)
{
    public async Task<object> StatusAsync(Guid garmentId)
    {
        await EnsureGarmentAsync(garmentId);
        var uploads = await db.ReceiptUploads.AsNoTracking().Where(s => s.GarmentId == garmentId).OrderByDescending(s => s.CreatedAt).Take(5).ToListAsync();
        var orders = await db.Evidence.AsNoTracking().Where(e => e.GarmentId == garmentId && e.Kind == "order").OrderByDescending(e => e.CreatedAt).Take(10).ToListAsync();
        return new
        {
            reading = uploads.Any(s => s.Status is "queued" or "running" && s.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-10)),
            receipts = uploads.Select(s => new { s.Id, s.Source, s.Status, s.Found, s.Summary, s.FileName, s.CreatedAt, s.CompletedAt }),
            orders = orders.Select(e => new { e.Id, e.Title, e.Retailer, e.Sku, e.Color, e.Size, e.Price, e.OrderDate, e.Url, e.Notes, e.Status }),
        };
    }

    // A lone product link goes through the usual link flow instead.
    public async Task<object> AddReceiptAsync(Guid garmentId, Stream? file, string? fileName, string? text, CancellationToken ct)
    {
        await EnsureGarmentAsync(garmentId);
        var trimmed = (text ?? "").Trim();
        if (file is null && SafeFetch.IsWebUrl(trimmed, out _) && !trimmed.Contains(' ') && !trimmed.Contains('\n'))
        {
            await garments.AddEvidenceAsync(garmentId, "url", trimmed, null, null, ct);
            return await StatusAsync(garmentId);
        }

        byte[] bytes;
        string source, type;
        if (file is not null)
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            if (buffer.Length == 0) throw new ServiceException("That file is empty.");
            if (buffer.Length > options.Value.MaxUploadBytes) throw new ServiceException($"Receipts must be under {options.Value.MaxUploadBytes / 1024 / 1024} MB.", 413);
            bytes = buffer.ToArray();
            type = ImageSniffer.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, 64))) ?? (PdfText.LooksLikePdf(bytes) ? "application/pdf"
                : MimeText.LooksLikeEmail(bytes) ? "message/rfc822" : IsText(bytes) ? "text/plain" : "");
            if (type == "image/heic") throw new ServiceException(ImageSniffer.HeicAdvice, 415);
            if (type.Length == 0) throw new ServiceException("Use an .eml email, a PDF, a screenshot or a text file.", 415);
            source = "file";
        }
        else
        {
            if (trimmed.Length == 0) throw new ServiceException("Paste the receipt text or a product link, or choose a file.");
            if (trimmed.Length > 100_000) throw new ServiceException("That's too much text. Paste just the order part.");
            bytes = Encoding.UTF8.GetBytes(trimmed);
            type = "text/plain";
            source = "text";
        }

        var upload = new ReceiptUpload
        {
            OwnerId = current.Id, GarmentId = garmentId, Source = source,
            FileName = file is null ? null : Listings.Clip(Path.GetFileName(fileName ?? "receipt"), 200),
        };
        upload.UploadBlob = await media.UploadAsync(current.Id, "receipt-upload", new MemoryStream(PhotoMetadata.Strip(bytes, type)), type, ct);
        try { await QueueAsync(upload); }
        catch
        {
            await media.DeleteAsync(upload.UploadBlob);
            throw;
        }
        return await StatusAsync(garmentId);
    }

    private async Task QueueAsync(ReceiptUpload upload)
    {
        // One stuck for ten minutes (a lost queue message, a crashed worker) doesn't block a new one.
        var fresh = DateTimeOffset.UtcNow.AddMinutes(-10);
        if (await db.ReceiptUploads.AnyAsync(s => s.GarmentId == upload.GarmentId && (s.Status == "queued" || s.Status == "running") && s.CreatedAt > fresh))
            throw new ServiceException("Still reading the last receipt for this piece.", 409);
        var queued = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running);
        if (queued >= options.Value.MaxQueuedJobsPerAccount) throw new ServiceException("Lots of things are still processing. Try again in a few minutes.", 429);
        var job = new Job { OwnerId = current.Id, Kind = "receipts", GarmentId = upload.GarmentId, RequestId = $"receipts-{upload.Id:N}" };
        upload.JobId = job.Id;
        db.Jobs.Add(job);
        db.ReceiptUploads.Add(upload);
        await db.SaveChangesAsync();
        try { await queue.EnqueueAsync(job); }
        catch (Exception ex) { logger.LogWarning(ex, "Couldn't enqueue receipt job {JobId}", job.Id); }
    }

    private async Task EnsureGarmentAsync(Guid id)
    {
        if (!await db.Garments.AnyAsync(g => g.Id == id)) throw new ServiceException("Garment not found.", 404);
    }

    private static bool IsText(byte[] bytes)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            return !text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));
        }
        catch (DecoderFallbackException) { return false; }
    }
}

public static class ReceiptEndpoints
{
    public static void MapReceiptEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        var limits = app.Services.GetRequiredService<IOptions<CloakroomOptions>>().Value;
        var oneFile = limits.MaxUploadBytes + 1024 * 1024;

        api.MapGet("/garments/{id:guid}/receipts", (Guid id, ReceiptService s) => s.StatusAsync(id));
        api.MapPost("/garments/{id:guid}/receipts", async (Guid id, HttpRequest request, ReceiptService s, CancellationToken ct) =>
        {
            if (request.HasFormContentType)
            {
                var form = await request.ReadFormAsync(ct);
                var file = form.Files.FirstOrDefault();
                return await s.AddReceiptAsync(id, file?.OpenReadStream(), file?.FileName, form["text"].ToString(), ct);
            }
            var body = await request.ReadFromJsonAsync<ReceiptTextRequest>(ct);
            return await s.AddReceiptAsync(id, null, null, body?.Text, ct);
        }).DisableAntiforgery().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(oneFile)).WithFormOptions(multipartBodyLengthLimit: oneFile);
    }
}
