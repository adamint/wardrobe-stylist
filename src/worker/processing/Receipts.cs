using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

// Receipts someone uploaded or pasted for a garment. Only the order lines that might be this garment are kept, as "order"
// evidence. Emails, addresses and payment details never are, and the upload is deleted once it's been read.
public sealed partial class JobProcessor
{
    private const int MaxReceiptCandidates = 4;
    private static readonly TimeSpan ReceiptTimeout = TimeSpan.FromSeconds(90);

    private async Task ReceiptsAsync(Job job, CancellationToken ct)
    {
        var upload = await db.ReceiptUploads.FirstOrDefaultAsync(s => s.JobId == job.Id, ct);
        if (upload is null || upload.Status is "done" or "failed") return;
        var garment = await db.Garments.FirstOrDefaultAsync(g => g.Id == job.GarmentId, ct);
        upload.Status = "running";
        if (garment is null)
        {
            Finish(upload, "failed", "That piece was deleted.");
            DropUpload(upload);
            return;
        }

        var target = ReceiptTarget.From(garment);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ReceiptTimeout);
            var (receipts, note) = await ReadUploadAsync(upload, job.OwnerId, timeout.Token);
            if (receipts is null)
            {
                Finish(upload, "failed", note);
                return;
            }

            var lines = await ExtractAsync(receipts, target, job.OwnerId, timeout.Token);
            // Someone added this for this piece, so it counts as a receipt even without an order word in it.
            if (lines.Count == 0)
                lines = receipts.SelectMany(r => ReceiptRules.Extract(r with { Subject = r.Subject.Length > 0 ? r.Subject : "Order" }, target)).ToList();
            lines = lines.OrderByDescending(l => l.Score).DistinctBy(l => (l.Item.ToLowerInvariant(), l.Color?.ToLowerInvariant(), l.Size, l.Date)).Take(MaxReceiptCandidates).ToList();
            upload.Found = lines.Count;
            await SaveOrderEvidenceAsync(garment, job.OwnerId, lines, ct);

            var found = lines.Count switch
            {
                0 => "Nothing that looks like this piece.",
                1 => "Found 1 possible match.",
                _ => $"Found {lines.Count} possible matches.",
            };
            Finish(upload, "done", $"{note} {found}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Finish(upload, "failed", "Reading the receipt took too long, so it stopped. Try pasting just the order part.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Receipt {ReceiptId} failed", upload.Id);
            Finish(upload, "failed", "Couldn't read the receipt just now. Try again later.");
        }
        finally
        {
            DropUpload(upload);
            garment.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private static void Finish(ReceiptUpload upload, string status, string? summary)
    {
        upload.Status = status;
        upload.Summary = Listings.Clip(summary?.Trim(), 500);
        upload.CompletedAt = DateTimeOffset.UtcNow;
    }

    // The upload goes once this run commits, so a retry after a conflict can still read it.
    private void DropUpload(ReceiptUpload upload)
    {
        if (upload.UploadBlob is not { } blob) return;
        _deleteAfterCommit.Add(blob);
        upload.UploadBlob = null;
    }

    // A receipts job that failed for good: its receipt says so and its upload is deleted.
    private async Task FailReceiptAsync(Guid jobId)
    {
        if (await db.ReceiptUploads.FirstOrDefaultAsync(s => s.JobId == jobId) is not { Status: "queued" or "running" } upload) return;
        Finish(upload, "failed", "Couldn't finish reading the receipt. Try again.");
        if (upload.UploadBlob is { } blob)
        {
            try { await Container.GetBlobClient(blob).DeleteIfExistsAsync(); }
            catch (Exception ex) { logger.LogWarning(ex, "Couldn't delete receipt upload {Blob}", blob); }
            upload.UploadBlob = null;
        }
    }

    // An uploaded or pasted receipt. The upload is deleted once it's been read, whatever happens.
    private async Task<(List<MailText>? Receipts, string Note)> ReadUploadAsync(ReceiptUpload upload, Guid ownerId, CancellationToken ct)
    {
        if (upload.UploadBlob is null) return (null, "The receipt was already removed.");
        var bytes = await ReadAsync(upload.UploadBlob, ct);
        var what = upload.Source == "text" ? "the pasted text" : upload.FileName ?? "the receipt";
        if (ImageSniffer.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, 64))) is { } type && type.StartsWith("image/", StringComparison.Ordinal))
        {
            var read = await ReadReceiptImageAsync(bytes, ownerId, ct);
            return read is null
                ? (null, (_aiPaused ? AiBudget.PausedMessage : "Reading receipt screenshots needs AI, which isn't available.") + " Paste the receipt text or upload the email or PDF instead.")
                : ([read], $"Read {what}.");
        }
        MailText mail;
        if (PdfText.LooksLikePdf(bytes))
        {
            var text = PdfText.Extract(bytes);
            if (text.Length < 20) return (null, "Couldn't read any text in that PDF. Try a screenshot or paste the text instead.");
            mail = MimeText.FromText(text);
        }
        else if (MimeText.LooksLikeEmail(bytes)) mail = MimeText.Parse(bytes);
        else mail = MimeText.FromText(System.Text.Encoding.UTF8.GetString(bytes));
        return ([mail], $"Read {what}.");
    }

    // Set when the monthly AI cap turned a call away, so the receipt can say why.
    private bool _aiPaused;

    private (string Endpoint, string Key, string Model)? AiSettings()
    {
        var endpoint = config["Cloakroom:Ai:Endpoint"];
        var key = config["Cloakroom:Ai:Key"];
        var model = config["Cloakroom:Ai:Model"];
        return string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model) ? null : (endpoint, key, model);
    }

    private async Task<bool> AiAllowedAsync(Guid ownerId, CancellationToken ct) =>
        AiSettings() is not null && !await db.StyleProfiles.AsNoTracking().Where(p => p.OwnerId == ownerId).Select(p => p.AiOptOut).FirstOrDefaultAsync(ct);

    private async Task<string?> AskAiAsync(string system, object user, CancellationToken ct)
    {
        var (endpoint, key, model) = AiSettings()!.Value;
        if (!await budget.TryUseAsync(AiKind.Text, ct))
        {
            _aiPaused = true;
            return null;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/chat/completions");
        request.Headers.Authorization = new("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            model,
            response_format = new { type = "json_object" },
            messages = new object[] { new { role = "system", content = system }, new { role = "user", content = user } },
        });
        using var response = await http.CreateClient("images").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogInformation("Receipt model returned {Status}", (int)response.StatusCode);
            return null;
        }
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
    }

    private async Task<List<OrderLine>> ExtractAsync(List<MailText> receipts, ReceiptTarget target, Guid ownerId, CancellationToken ct)
    {
        if (await AiAllowedAsync(ownerId, ct))
        {
            try
            {
                if (await AskAiAsync(ReceiptAi.SystemPrompt, ReceiptAi.UserText(target, receipts), ct) is { } answer)
                    return target.PreferOwnColor(ReceiptAi.Parse(answer, receipts));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogInformation("Receipt model unavailable, using rules: {Message}", ex.Message);
            }
        }
        return receipts.SelectMany(r => ReceiptRules.Extract(r, target)).ToList();
    }

    // A screenshot or photo of a receipt, transcribed by the vision model. Without AI there's no way to read it.
    private async Task<MailText?> ReadReceiptImageAsync(byte[] bytes, Guid ownerId, CancellationToken ct)
    {
        if (!await AiAllowedAsync(ownerId, ct)) return null;
        using var image = Imaging.Load(bytes);
        using var small = image.ResizeToFit(1600, 1600);
        var content = new object[]
        {
            new { type = "text", text = """Transcribe the order lines, shop name and order date from this receipt as plain text. Leave out names, addresses, phone numbers and payment details. Answer {"text": "..."}.""" },
            new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(small.Encode(PhotoFormat.Jpeg, 85)) } },
        };
        try
        {
            if (await AskAiAsync("You transcribe shopping receipts for a private wardrobe app.", content, ct) is not { } answer) return null;
            using var doc = JsonDocument.Parse(answer);
            var text = doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            return string.IsNullOrWhiteSpace(text) ? null : MimeText.FromText("Order receipt\n" + text);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Receipt image model unavailable: {Message}", ex.Message);
            return null;
        }
    }

    // New order lines become candidates in the usual "Which one is yours?" question. Older unpicked ones from receipts are
    // replaced, and a line seen before reuses its row, so adding a receipt again doesn't pile up copies or bring back one marked "No".
    private async Task SaveOrderEvidenceAsync(Garment garment, Guid ownerId, List<OrderLine> lines, CancellationToken ct)
    {
        if (lines.Count == 0) return;
        var existing = await db.Evidence.Where(e => e.GarmentId == garment.Id && e.Kind == "order").ToListAsync(ct);
        const string where = "From your receipt";
        foreach (var e in existing.Where(e => e.Status == "candidate" && e.Notes?.StartsWith(where, StringComparison.Ordinal) == true)) e.Status = "expired";
        var status = garment.MatchStatus == "confirmed" ? "suggested" : "candidate";
        var added = new List<Evidence>();
        foreach (var l in lines)
        {
            var title = Listings.Clip(l.Item + (l.Merchant is null ? "" : $" — {l.Merchant}") + (l.Date is { } d ? $", {d.ToString("MMM d, yyyy", System.Globalization.CultureInfo.GetCultureInfo("en-US"))}" : ""), 300);
            var size = Listings.Clip(l.Size, IntakeHints.MaxSize);
            var color = Listings.Clip(l.Color, 60);
            var seen = existing.FirstOrDefault(e => string.Equals(e.Title, title, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Size, size, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Color, color, StringComparison.OrdinalIgnoreCase) && e.OrderDate == l.Date);
            if (seen is not null && seen.Status is not ("expired" or "suggested")) continue;
            var evidence = seen ?? new Evidence { OwnerId = ownerId, GarmentId = garment.Id, Kind = "order" };
            evidence.Status = status;
            evidence.Title = title;
            // Only the brand, so picking this line never sets the garment's brand to the shop's name.
            evidence.Retailer = Listings.Clip(l.Brand, 100);
            evidence.Sku = Listings.Clip(l.Sku, 100);
            evidence.Color = color;
            evidence.Size = size;
            evidence.Price = Listings.Clip(l.Price, 40);
            evidence.OrderDate = l.Date;
            evidence.Url = Listings.Clip(l.Link, 1000);
            evidence.Notes = Listings.Clip($"{where}. {l.Reason}", 1000);
            if (seen is null) db.Evidence.Add(evidence);
            added.Add(evidence);
        }
        if (added.Count == 0) return;

        if (garment.MatchStatus == "confirmed" || !Listings.IsListingQuestion(garment.PendingQuestion)) return;
        var links = await db.Evidence.Where(e => e.GarmentId == garment.Id && e.Kind == "url" && e.Status == "candidate").ToListAsync(ct);
        var orders = added.Concat(existing.Where(e => e.Status == "candidate")).Distinct();
        var (question, options) = Listings.CandidateQuestion(orders.Concat(links).ToList());
        garment.PendingQuestion = question;
        garment.PendingOptions = options;
        garment.MatchStatus = "possible";
    }
}
