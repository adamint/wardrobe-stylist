using System.Net;
using System.Net.Sockets;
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

    public async Task EnsureQueueAsync() => await Queue.CreateIfNotExistsAsync();

    public async Task EnqueueAsync(Job job) =>
        await Queue.SendMessageAsync(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new JobMessage(job.Id, job.OwnerId))));
}

public static class ImageSniffer
{
    public static readonly string[] Allowed = ["image/jpeg", "image/png", "image/webp", "image/gif"];

    public const string HeicAdvice =
        "HEIC photos can't be processed yet. Save it as JPEG — on iPhone, Settings → Camera → Formats → Most Compatible, or share it as JPEG.";

    // Trust the bytes, not the browser's content type.
    public static string? Detect(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return "image/jpeg";
        if (h.Length >= 8 && h[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (h.Length >= 6 && h[..6].SequenceEqual("GIF89a"u8) || h.Length >= 6 && h[..6].SequenceEqual("GIF87a"u8)) return "image/gif";
        if (h.Length >= 12 && h[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(h[8..12]);
            if (brand is "heic" or "heix" or "hevc" or "heim" or "heis" or "mif1" or "msf1") return "image/heic";
        }
        if (h.Length >= 5 && h[..5].SequenceEqual("%PDF-"u8)) return "application/pdf";
        return null;
    }
}

public static class SafeFetch
{
    // Retailer pages are fetched server side, so refuse anything that resolves to a private network.
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var address = addresses.FirstOrDefault(a => !IsPrivate(a))
                ?? throw new HttpRequestException("That address isn't allowed.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    public static bool IsPrivate(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any);
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 127 || b[0] == 0
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            || b[0] >= 224;
    }

    public static async Task<PageInfo?> FetchPageAsync(IHttpClientFactory factory, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;
        var client = factory.CreateClient("fetch");
        for (var hop = 0; hop < 4; hop++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                uri = next.IsAbsoluteUri ? next : new Uri(uri, next);
                if (uri.Scheme is not ("https" or "http")) return null;
                continue;
            }
            if (!response.IsSuccessStatusCode) return new PageInfo(uri.ToString(), null, null, null, (int)response.StatusCode);
            if (response.Content.Headers.ContentType?.MediaType is not "text/html") return new PageInfo(uri.ToString(), null, null, null, 200);

            var buffer = new char[400_000];
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            var read = await reader.ReadBlockAsync(buffer, ct);
            var html = new string(buffer, 0, read);
            return new PageInfo(uri.ToString(),
                Meta(html, "og:title") ?? Title(html),
                Meta(html, "og:site_name") ?? uri.Host.Replace("www.", ""),
                Meta(html, "og:image"),
                200);
        }
        return null;
    }

    private static string? Meta(string html, string property)
    {
        var m = System.Text.RegularExpressions.Regex.Match(html,
            $"<meta[^>]+(?:property|name)=[\"']{System.Text.RegularExpressions.Regex.Escape(property)}[\"'][^>]*content=[\"']([^\"']+)[\"']",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    private static string? Title(string html)
    {
        var m = System.Text.RegularExpressions.Regex.Match(html, "<title[^>]*>([^<]+)</title>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }
}

public sealed record PageInfo(string Url, string? Title, string? Site, string? Image, int Status);
