using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom;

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
            var brand = Encoding.ASCII.GetString(h[8..12]);
            if (brand is "heic" or "heix" or "hevc" or "heim" or "heis" or "mif1" or "msf1") return "image/heic";
        }
        return null;
    }
}

public sealed record PageInfo(string Url, string? Title, string? Site, string? Image, int Status);
public sealed record FetchResult(int Status, string Url, string? MediaType, byte[]? Body);

// Shared by the api and the worker, so every outbound request goes through the same private-address and size rules.
public static class SafeFetch
{
    public const int MaxRedirects = 4;

    // Retailer pages are fetched server side, so refuse anything that resolves to a private network.
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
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

    public static bool IsWebUrl(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http")) return false;
        // The connect check still guards names that resolve privately; this just turns obvious ones away early.
        if (parsed.IsLoopback || (IPAddress.TryParse(parsed.IdnHost, out var ip) && IsPrivate(ip))) return false;
        uri = parsed;
        return true;
    }

    // A GET that follows at most four redirects, stays on http(s) and never buffers more than maxBytes.
    // Body is null when the response failed or was too large.
    public static async Task<FetchResult?> GetAsync(HttpClient client, string url, long maxBytes, CancellationToken ct, string? accept = null)
    {
        if (!IsWebUrl(url, out var uri)) return null;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (accept is not null) request.Headers.TryAddWithoutValidation("Accept", accept);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                uri = next.IsAbsoluteUri ? next : new Uri(uri, next);
                if (uri.Scheme is not ("https" or "http")) return null;
                continue;
            }
            var type = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes)
                return new FetchResult((int)response.StatusCode, uri.ToString(), type, null);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return new FetchResult((int)response.StatusCode, uri.ToString(), type, await ReadBoundedAsync(stream, maxBytes, ct));
        }
        return null;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream source, long max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public static async Task<PageInfo?> FetchPageAsync(IHttpClientFactory factory, string url, CancellationToken ct)
    {
        var result = await GetAsync(factory.CreateClient("fetch"), url, 3_000_000, ct);
        if (result is null) return null;
        if (result.Status is < 200 or >= 300) return new PageInfo(result.Url, null, null, null, result.Status);
        if (result.MediaType is not "text/html" || result.Body is null) return new PageInfo(result.Url, null, null, null, 200);
        var html = Encoding.UTF8.GetString(result.Body);
        var meta = ListingParser.Metas(html);
        return new PageInfo(result.Url,
            meta.GetValueOrDefault("og:title")?.FirstOrDefault() ?? ListingParser.Title(html),
            meta.GetValueOrDefault("og:site_name")?.FirstOrDefault() ?? new Uri(result.Url).Host.Replace("www.", ""),
            meta.GetValueOrDefault("og:image")?.FirstOrDefault(),
            200);
    }
}

public sealed class ListingInfo
{
    public string Url { get; set; } = "";
    public string? Name { get; set; }
    public string? Brand { get; set; }
    public string? Color { get; set; }
    public string? Material { get; set; }
    public string? Sku { get; set; }
    public string? Price { get; set; }
    public string? Currency { get; set; }
    public List<string> Images { get; set; } = [];
    // Colorways the page lists with their own photos. A page's main photos are often a default color, not the one bought.
    public List<ListingVariant> Variants { get; set; } = [];
    public bool Archived { get; set; }
    public string? ArchiveTimestamp { get; set; }
    // The page's size chart tables as plain text rows, when it has any. Read for the owned size's measurements.
    public string? SizeChart { get; set; }

    public string? PriceText => Listings.FormatPrice(decimal.TryParse(Price, NumberStyles.Number, CultureInfo.InvariantCulture, out var p) ? p : null, Currency);

    // Fills what this one is missing from another reading of the same page.
    public void Merge(ListingInfo? other)
    {
        if (other is null) return;
        Name ??= other.Name;
        Brand ??= other.Brand;
        Color ??= other.Color;
        Material ??= other.Material;
        Sku ??= other.Sku;
        if (Price is null) { Price = other.Price; Currency ??= other.Currency; }
        Images = ListingParser.DistinctImages(Images.Concat(other.Images)).ToList();
        if (Variants.Count == 0) Variants = other.Variants;
        SizeChart ??= other.SizeChart;
    }

    // The photos for the garment's colorway: a matching variant's photos, plus the page's photos that belong to no other colorway.
    // Without a match the page's photos stay as they are, and the catalog step checks each one against the owner's photo.
    public List<string> ImagesFor(string? color) => ColorwayImages(color) ?? Images;

    // The same photos, or null when the page has no colorway matching the garment's color.
    public List<string>? ColorwayImages(string? color)
    {
        var match = VariantFor(color);
        if (match is null) return null;
        var other = Variants.Where(v => v != match).SelectMany(v => v.Images).Except(match.Images).ToHashSet();
        return ListingParser.DistinctImages(match.Images.Concat(Images.Where(i => !other.Contains(i)))).ToList();
    }

    // The colorway with photos that shares the most color words with the text, or null when none does.
    public ListingVariant? VariantFor(string? color)
    {
        var words = Listings.ColorWords(color);
        return words.Count == 0 ? null
            : Variants.Where(v => v.Images.Count > 0)
                .Select(v => (Variant: v, Shared: Listings.ColorWords(v.Color).Intersect(words).Count()))
                .Where(x => x.Shared > 0).OrderByDescending(x => x.Shared).Select(x => x.Variant).FirstOrDefault();
    }

    // The first of the hints that names one of the page's colorways.
    public ListingVariant? VariantFor(IEnumerable<string?> hints) =>
        hints.Select(VariantFor).FirstOrDefault(v => v is not null);

    // Several colorways with their own photos, so the page's main photo and color are only one of them.
    public bool HasColorways => Variants.Count(v => v.Images.Count > 0) >= 2;
}

public sealed record ListingVariant(string Color, List<string> Images);

public static class ListingParser
{
    private static readonly Regex LdJson = new("<script[^>]*type\\s*=\\s*[\"']application/ld\\+json[\"'][^>]*>(.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MetaTag = new("<meta\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Attribute = new("([a-zA-Z_:-]+)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')", RegexOptions.Compiled);
    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // Reads a product page: JSON-LD Product first, then Open Graph and product meta tags for anything missing.
    public static ListingInfo Parse(string html, string pageUrl)
    {
        var info = new ListingInfo { Url = pageUrl };
        foreach (Match m in LdJson.Matches(html))
        {
            var product = ReadJsonLd(m.Groups[1].Value.Trim(), pageUrl);
            if (product is null) continue;
            info.Merge(product);
            if (info.Images.Count > 0 && info.Name is not null) break;
        }

        var meta = Metas(html);
        string? First(params string[] keys) => keys.Select(k => meta.GetValueOrDefault(k)?.FirstOrDefault()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        info.Merge(new ListingInfo
        {
            Name = First("og:title", "twitter:title") ?? Title(html),
            Brand = First("product:brand", "og:brand"),
            Color = First("product:color"),
            Price = First("product:price:amount", "og:price:amount"),
            Currency = First("product:price:currency", "og:price:currency"),
            Images = (meta.GetValueOrDefault("og:image:secure_url") ?? []).Concat(meta.GetValueOrDefault("og:image") ?? [])
                .Select(i => Absolute(i, pageUrl)).OfType<string>().ToList(),
        });
        info.Images = DistinctImages(info.Images).ToList();
        info.SizeChart = SizeChart(html);
        return info;
    }

    private static readonly Regex Table = new("<table\\b.*?</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Row = new("<tr\\b.*?</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Cell = new("<t[hd]\\b[^>]*>(.*?)</t[hd]>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ChartWords = new("\\b(size|chest|waist|inseam|length|sleeve|shoulder|hip|rise|bust|lens|bridge|temple)\\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Tables that read like a size chart (numbers and at least two size or measurement words), as "cell | cell" rows. Charts that only
    // load with scripts aren't seen, which is fine: no chart means nothing is filled in.
    public static string? SizeChart(string html)
    {
        var charts = new List<string>();
        foreach (Match table in Table.Matches(html))
        {
            var rows = Row.Matches(table.Value)
                .Select(r => string.Join(" | ", Cell.Matches(r.Value).Select(c => WebUtility.HtmlDecode(Regex.Replace(c.Groups[1].Value, "<[^>]+>", " ")).Trim())
                    .Select(c => Regex.Replace(c, "\\s+", " "))))
                .Where(r => r.Trim(' ', '|').Length > 0).ToList();
            var text = string.Join("\n", rows);
            if (rows.Count < 2 || ChartWords.Matches(text).Select(m => m.Value.ToLowerInvariant()).Distinct().Count() < 2 || !Regex.IsMatch(text, "\\d")) continue;
            charts.Add(text);
        }
        if (charts.Count == 0) return null;
        var all = string.Join("\n\n", charts);
        return all.Length > 6000 ? all[..6000] : all;
    }

    public static Dictionary<string, List<string>> Metas(string html)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (Match tag in MetaTag.Matches(html))
        {
            string? key = null, content = null;
            foreach (Match a in Attribute.Matches(tag.Value))
            {
                var name = a.Groups[1].Value.ToLowerInvariant();
                var value = a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Value;
                if (name is "property" or "name" or "itemprop") key ??= value.Trim();
                else if (name == "content") content = WebUtility.HtmlDecode(value).Trim();
            }
            if (key is null || string.IsNullOrEmpty(content)) continue;
            if (!result.TryGetValue(key, out var list)) result[key] = list = [];
            list.Add(content);
        }
        return result;
    }

    public static string? Title(string html)
    {
        var m = Regex.Match(html, "<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    private static ListingInfo? ReadJsonLd(string json, string pageUrl)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, Lenient); }
        catch (JsonException)
        {
            try { doc = JsonDocument.Parse(WebUtility.HtmlDecode(json), Lenient); }
            catch (JsonException) { return null; }
        }
        using (doc)
        {
            return FindProduct(doc.RootElement, 0) is { } product ? ReadProduct(product, pageUrl) : null;
        }
    }

    private static JsonElement? FindProduct(JsonElement e, int depth)
    {
        if (depth > 6) return null;
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
                if (FindProduct(item, depth + 1) is { } found) return found;
            return null;
        }
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (IsType(e, "Product") || IsType(e, "ProductGroup")) return e;
        foreach (var p in e.EnumerateObject())
            if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array && FindProduct(p.Value, depth + 1) is { } found) return found;
        return null;
    }

    private static bool IsType(JsonElement e, string type)
    {
        if (!e.TryGetProperty("@type", out var t)) return false;
        static bool Is(string? v, string type) => v is not null && (v.Equals(type, StringComparison.OrdinalIgnoreCase) || v.EndsWith("/" + type, StringComparison.OrdinalIgnoreCase) || v.EndsWith(":" + type, StringComparison.OrdinalIgnoreCase));
        return t.ValueKind switch
        {
            JsonValueKind.String => Is(t.GetString(), type),
            JsonValueKind.Array => t.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && Is(x.GetString(), type)),
            _ => false,
        };
    }

    private static ListingInfo ReadProduct(JsonElement p, string pageUrl)
    {
        var info = new ListingInfo
        {
            Url = pageUrl,
            Name = Text(p, "name"),
            Brand = Text(p, "brand") ?? Text(p, "manufacturer"),
            Color = Text(p, "color"),
            Material = Text(p, "material"),
            Sku = Text(p, "sku") ?? Text(p, "mpn") ?? Text(p, "productID"),
        };
        if (p.TryGetProperty("image", out var image)) CollectImages(image, pageUrl, info.Images);
        ReadOffer(p, info);
        if (p.TryGetProperty("hasVariant", out var variants) && variants.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in variants.EnumerateArray().Take(20))
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                if (v.TryGetProperty("image", out var vi))
                {
                    if (info.Images.Count == 0) CollectImages(vi, pageUrl, info.Images);
                    if (Text(v, "color") is { } color)
                    {
                        var images = new List<string>();
                        CollectImages(vi, pageUrl, images);
                        if (images.Count > 0) info.Variants.Add(new ListingVariant(color, images));
                    }
                }
                if (info.Price is null) ReadOffer(v, info);
                info.Sku ??= Text(v, "sku");
            }
        }
        info.Images = DistinctImages(info.Images).ToList();
        return info;
    }

    private static void ReadOffer(JsonElement p, ListingInfo info)
    {
        if (!p.TryGetProperty("offers", out var offers)) return;
        var list = offers.ValueKind == JsonValueKind.Array ? offers.EnumerateArray().ToList() : [offers];
        foreach (var o in list.Where(o => o.ValueKind == JsonValueKind.Object))
        {
            var price = Text(o, "price") ?? Text(o, "lowPrice");
            if (price is null && o.TryGetProperty("priceSpecification", out var spec) && spec.ValueKind == JsonValueKind.Object) price = Text(spec, "price");
            if (price is null) continue;
            info.Price = price;
            info.Currency = Text(o, "priceCurrency");
            return;
        }
    }

    private static void CollectImages(JsonElement e, string pageUrl, List<string> into)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                if (Absolute(e.GetString(), pageUrl) is { } url) into.Add(url);
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray().Take(20)) CollectImages(item, pageUrl, into);
                break;
            case JsonValueKind.Object:
                foreach (var key in new[] { "url", "contentUrl", "src" })
                {
                    if (e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                    {
                        CollectImages(v, pageUrl, into);
                        break;
                    }
                }
                break;
        }
    }

    private static string? Text(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        var text = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.Object => v.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
            JsonValueKind.Array => v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()
                : x.ValueKind == JsonValueKind.Object && x.TryGetProperty("name", out var xn) && xn.ValueKind == JsonValueKind.String ? xn.GetString() : null)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : WebUtility.HtmlDecode(text).Trim();
    }

    // Shopify's product.json ({ "product": { ... } }) and product.js (the product itself, prices in cents).
    public static ListingInfo? ParseShopify(string json, string pageUrl)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, Lenient);
            var p = doc.RootElement;
            if (p.ValueKind != JsonValueKind.Object) return null;
            if (p.TryGetProperty("product", out var inner) && inner.ValueKind == JsonValueKind.Object) p = inner;
            if (!p.TryGetProperty("title", out _)) return null;
            var info = new ListingInfo { Url = pageUrl, Name = Text(p, "title"), Brand = Text(p, "vendor") };
            if (p.TryGetProperty("images", out var images)) CollectImages(images, pageUrl, info.Images);
            if (info.Images.Count == 0 && p.TryGetProperty("featured_image", out var featured)) CollectImages(featured, pageUrl, info.Images);
            if (p.TryGetProperty("price", out var cents) && cents.ValueKind == JsonValueKind.Number && cents.TryGetDecimal(out var c))
                info.Price = (c / 100m).ToString("0.00", CultureInfo.InvariantCulture);
            if (p.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Array)
            {
                // A variant's own photo, under its option values ("Black / M"), so the bought colorway can be picked.
                foreach (var v in variants.EnumerateArray().Take(50))
                {
                    if (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty("featured_image", out var fi)) continue;
                    var options = string.Join(" / ", new[] { "option1", "option2", "option3" }.Select(o => Text(v, o)).OfType<string>());
                    var own = new List<string>();
                    CollectImages(fi, pageUrl, own);
                    if (options.Length > 0 && own.Count > 0) info.Variants.Add(new ListingVariant(options, own));
                }
                var first = variants.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Object)
                {
                    info.Price ??= Text(first, "price");
                    info.Sku = Text(first, "sku");
                }
            }
            info.Images = DistinctImages(info.Images).ToList();
            if ((Text(p, "description") ?? Text(p, "body_html")) is { } body) info.SizeChart = SizeChart(body);
            return info;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsShopifyProductUrl(string url) =>
        SafeFetch.IsWebUrl(url, out var uri) && uri.AbsolutePath.Contains("/products/", StringComparison.OrdinalIgnoreCase);

    public static string? ShopifyJsonUrl(string url, string extension = ".json")
    {
        if (!IsShopifyProductUrl(url)) return null;
        var uri = new Uri(url);
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) return null;
        return $"{uri.Scheme}://{uri.Authority}{path}{extension}";
    }

    public static string? Absolute(string? url, string pageUrl)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = WebUtility.HtmlDecode(url.Trim());
        if (url.StartsWith("//")) url = "https:" + url;
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var page)) return SafeFetch.IsWebUrl(url, out var abs) ? abs.ToString() : null;
        return Uri.TryCreate(page, url, out var u) && u.Scheme is "https" or "http" ? u.ToString() : null;
    }

    // The same photo often appears at several sizes or cache-busting versions, so compare without the query.
    public static IEnumerable<string> DistinctImages(IEnumerable<string> images) =>
        images.Where(i => !string.IsNullOrWhiteSpace(i))
            .DistinctBy(i => Uri.TryCreate(i, UriKind.Absolute, out var u) ? (u.Host + u.AbsolutePath).ToLowerInvariant() : i);
}

public static class Wayback
{
    public static string AvailabilityUrl(string url) => "https://archive.org/wayback/available?url=" + Uri.EscapeDataString(url);
    public static string PageUrl(string timestamp, string url) => $"https://web.archive.org/web/{timestamp}id_/{url}";
    public static string ImageUrl(string timestamp, string imageUrl) => $"https://web.archive.org/web/{timestamp}im_/{imageUrl}";

    public static string? ParseTimestamp(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("archived_snapshots", out var snaps) || snaps.ValueKind != JsonValueKind.Object
                || !snaps.TryGetProperty("closest", out var closest) || closest.ValueKind != JsonValueKind.Object) return null;
            if (closest.TryGetProperty("available", out var available) && available.ValueKind == JsonValueKind.False) return null;
            if (closest.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() is { } s && !s.StartsWith('2')) return null;
            var ts = closest.TryGetProperty("timestamp", out var t) ? t.GetString() : null;
            return ts is not null && Regex.IsMatch(ts, "^[0-9]{8,14}$") ? ts : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed record ListingCandidate(string Url, string Title, string? ImageUrl, string? Price);

public static class ListingSearch
{
    // Brands whose shop isn't simply <brand>.com.
    private static readonly Dictionary<string, string> KnownHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["quince"] = "onequince.com",
        ["j crew"] = "jcrew.com",
        ["jcrew"] = "jcrew.com",
        ["banana republic"] = "bananarepublic.gap.com",
        ["old navy"] = "oldnavy.gap.com",
        ["gap"] = "gap.com",
        ["madewell"] = "madewell.com",
        ["everlane"] = "everlane.com",
        ["allbirds"] = "allbirds.com",
        ["bombas"] = "bombas.com",
        ["taylor stitch"] = "taylorstitch.com",
        ["rhone"] = "rhone.com",
        ["vuori"] = "vuoriclothing.com",
        ["outerknown"] = "outerknown.com",
        ["buck mason"] = "buckmason.com",
        ["todd snyder"] = "toddsnyder.com",
        ["rapha"] = "rapha.cc",
    };

    private static string Key(string text) => Regex.Replace(text.Trim().ToLowerInvariant().Replace(".", "").Replace("&", " and "), "\\s+", " ");

    public static string? KnownHost(string? brand) => brand is null ? null : KnownHosts.GetValueOrDefault(Key(brand));

    public static string? HostForBrand(string? brand)
    {
        if (string.IsNullOrWhiteSpace(brand)) return null;
        if (KnownHost(brand) is { } known) return known;
        var slug = Regex.Replace(brand.ToLowerInvariant(), "[^a-z0-9]", "");
        return slug.Length is >= 2 and <= 40 ? slug + ".com" : null;
    }

    public static string SuggestUrl(string host, string query) =>
        $"https://{host}/search/suggest.json?q={Uri.EscapeDataString(query)}&resources%5Btype%5D=product&resources%5Blimit%5D=8";

    public static List<ListingCandidate> ParseSuggest(string json, string host)
    {
        var results = new List<ListingCandidate>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("resources", out var resources) || !resources.TryGetProperty("results", out var r)
                || !r.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array) return results;
            var origin = $"https://{host}/";
            foreach (var p in products.EnumerateArray().Take(10))
            {
                var title = p.TryGetProperty("title", out var t) ? t.GetString() : null;
                var url = p.TryGetProperty("url", out var u) ? ListingParser.Absolute(u.GetString(), origin) : null;
                if (string.IsNullOrWhiteSpace(title) || url is null) continue;
                url = url.Split('?')[0];
                string? image = null;
                if (p.TryGetProperty("image", out var i) && i.ValueKind == JsonValueKind.String) image = i.GetString();
                else if (p.TryGetProperty("featured_image", out var f) && f.ValueKind == JsonValueKind.Object && f.TryGetProperty("url", out var fu)) image = fu.GetString();
                var price = p.TryGetProperty("price", out var pr) ? pr.ValueKind == JsonValueKind.String ? pr.GetString() : pr.ValueKind == JsonValueKind.Number ? pr.GetRawText() : null : null;
                results.Add(new ListingCandidate(url, WebUtility.HtmlDecode(title).Trim(), ListingParser.Absolute(image, origin), price));
            }
        }
        catch (JsonException)
        {
        }
        return results;
    }

    private static readonly HashSet<string> Filler = ["the", "a", "an", "and", "with", "in", "of", "for", "my", "men", "mens", "men's", "women", "womens", "women's", "garment"];

    private static List<string> Words(string? text) =>
        Regex.Split((text ?? "").ToLowerInvariant(), "[^a-z0-9'-]+").Where(w => w.Length > 1 && !Filler.Contains(w)).ToList();

    // Words for the retailer's own search box: the name without the brand, or color and type when the name is generic.
    public static string SiteQuery(Garment g)
    {
        var brand = Words(g.Brand).ToHashSet();
        var words = Words(g.Name).Where(w => !brand.Contains(w)).ToList();
        if (words.Count == 0) words = Words($"{g.Color} {(g.Category is "unknown" ? "" : g.Category)}");
        return string.Join(' ', words.Distinct().Take(6));
    }

    // "<brand> <name> <color> <category>", each word once.
    public static string WebQuery(Garment g) =>
        string.Join(' ', Words($"{g.Brand} {g.Name} {g.Color} {(g.Category is "unknown" ? "" : g.Category)}").Distinct().Take(12));

    // 0 to 1: how well a listing title fits what we know about the garment.
    public static double Score(string title, Garment g)
    {
        var titleWords = Words(title).Select(Stem).ToHashSet();
        if (titleWords.Count == 0) return 0;
        var brand = Words(g.Brand).ToHashSet();
        var nameWords = Words(g.Name).Where(w => !brand.Contains(w)).Select(Stem).Distinct().ToList();
        var score = 0.0;
        if (nameWords.Count > 0) score += 0.5 * nameWords.Count(titleWords.Contains) / nameWords.Count;
        if (!string.IsNullOrWhiteSpace(g.Color))
        {
            var colorWords = Words(g.Color).Select(Stem).ToList();
            if (colorWords.Any(titleWords.Contains)) score += 0.2;
        }
        if (g.Category is not ("unknown" or "") && Listings.CategoryFromText(title) is { } titleCategory)
        {
            score += Slots.ForCategory(titleCategory) == Slots.ForCategory(g.Category) ? 0.3 : -0.3;
        }
        else if (nameWords.Count == 0)
        {
            score += 0.1;
        }
        return Math.Clamp(score, 0, 1);
    }

    private static string Stem(string w) => w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss") ? w[..^1] : w;
}

// Bound from "Cloakroom:WebIq". Without a key the web search option never appears.
public sealed class WebIqOptions
{
    public string? Key { get; set; }
    public int MonthlyLimit { get; set; } = WebIq.DefaultMonthlyLimit;
    public bool Enabled => !string.IsNullOrWhiteSpace(Key) && MonthlyLimit > 0;
}

// Microsoft Web IQ Web Search: optional, paid per call, so it's capped per month and used only as a last resort.
public static class WebIq
{
    public const string Endpoint = "https://api.microsoft.ai/v3/search/web";
    public const int DefaultMonthlyLimit = 200;

    public static HttpRequestMessage BuildRequest(string key, string query, string? site)
    {
        var body = new Dictionary<string, object>
        {
            ["query"] = query,
            ["maxResults"] = 5,
            ["language"] = "en",
            ["region"] = "US",
            ["contentFormat"] = "passage",
            ["maxLength"] = 500,
            ["safeSearch"] = "strict",
        };
        if (!string.IsNullOrWhiteSpace(site)) body["includeSites"] = new[] { site };
        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("x-apikey", key);
        return request;
    }

    // Null means search is unavailable (bad key, out of quota, rate limited, unreachable). Never retried.
    public static async Task<List<ListingCandidate>?> SearchAsync(HttpClient client, string key, string query, string? site, CancellationToken ct)
    {
        try
        {
            using var request = BuildRequest(key, query, site);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("webResults", out var results) || results.ValueKind != JsonValueKind.Array) return [];
            // Only the title and url are kept. The returned passage text is never stored.
            return results.EnumerateArray()
                .Select(r => (title: r.TryGetProperty("title", out var t) ? t.GetString() : null, url: r.TryGetProperty("url", out var u) ? u.GetString() : null))
                .Where(r => !string.IsNullOrWhiteSpace(r.title) && SafeFetch.IsWebUrl(r.url, out _))
                .Select(r => new ListingCandidate(r.url!, WebUtility.HtmlDecode(r.title!).Trim(), null, null))
                .Take(5).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public static string MonthKey(DateTimeOffset now) => $"webiq:{now.UtcDateTime:yyyy-MM}";

    // Takes one call from this calendar month's allowance. False once the limit is reached.
    public static async Task<bool> TryReserveAsync(CloakroomDb db, int limit, DateTimeOffset now, CancellationToken ct)
    {
        if (limit <= 0) return false;
        var key = MonthKey(now);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var row = await db.ApiUsage.FirstOrDefaultAsync(u => u.Key == key, ct);
                if (row is null) db.ApiUsage.Add(row = new ApiUsage { Key = key });
                if (row.Count >= limit) return false;
                row.Count++;
                row.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException)
            {
                // Another worker counted at the same moment. Read again.
                foreach (var entry in db.ChangeTracker.Entries<ApiUsage>().ToList()) entry.State = EntityState.Detached;
            }
        }
        return false;
    }
}

public sealed record ListingSource(string? PageUrl, string? ImageUrl, Evidence? From, int OpenLinks)
{
    // Several links the person gave are open, so they pick which one is theirs before anything is settled.
    public bool AwaitingChoice => PageUrl is null && OpenLinks >= 2;
}
public sealed record SearchTarget(string Host, bool KnownHost);
public sealed record GarmentKey(Guid Id, string Name, string? Size, HashSet<string> Urls, HashSet<string> Retailers, string? Color = null);

// The rules for finding and applying a garment's product listing, kept free of I/O so they can be tested directly.
public static class Listings
{
    public const int MaxImages = 6;
    // Pictures for the "Which one is yours?" cards. One per search result, small, and only for the results shown.
    public const int MaxCandidateImages = 4;
    public const long MaxCandidateImageBytes = 5 * 1024 * 1024;
    public static readonly string[] CandidateImageTypes = ["image/jpeg", "image/png", "image/webp"];
    public const string SearchNote = "Found by searching";
    public const string AskQuestion = "Do you have the product link, an order email, or a tag photo?";
    public const string BrandQuestion = "What brand is it? The web search needs it.";
    public const string OneCandidateQuestion = "Is this the one you have?";
    public const string ManyCandidatesQuestion = "Which one is yours?";
    // "link" and "tag" tell the app to open the link box or the photo picker; "web" is the only way into the paid web search.
    public const string LinkOption = "link|Paste a link";
    public const string TagOption = "tag|Add a tag photo";
    public const string WebOption = "web|Search the web for it";
    public const string SkipOption = "skip|Skip";

    public static List<string> AskOptions(bool webSearchAvailable) =>
        webSearchAvailable ? [LinkOption, TagOption, WebOption, SkipOption] : [LinkOption, TagOption, SkipOption];

    // A search result's picture stays while the result is still open or is the one the person picked. Everything else
    // (rejected, expired, or never linked) is returned along with its thumbnail for the caller to delete. Evidence that
    // pointed at a removed picture loses the link. Reads tracked changes, so it sees statuses set but not yet saved.
    public static async Task<List<MediaAsset>> StaleCandidateMediaAsync(CloakroomDb db, Guid garmentId, CancellationToken ct)
    {
        var media = await db.Media.Where(m => m.GarmentId == garmentId && m.Kind == "candidate").ToListAsync(ct);
        if (media.Count == 0) return [];
        var ids = media.Select(m => m.Id).ToList();
        var pointing = await db.Evidence.Where(e => e.GarmentId == garmentId && e.AssetId != null && ids.Contains(e.AssetId.Value)).ToListAsync(ct);
        pointing.AddRange(db.ChangeTracker.Entries<Evidence>()
            .Where(e => e.State == EntityState.Added && e.Entity.GarmentId == garmentId && e.Entity.AssetId is { } a && ids.Contains(a))
            .Select(e => e.Entity));
        // Tracked rows can already point elsewhere in memory, so check again on the current values.
        pointing = pointing.Where(e => e.AssetId is { } a && ids.Contains(a)).Distinct().ToList();
        var kept = pointing.Where(e => e.Status is "candidate" or "confirmed").Select(e => e.AssetId!.Value).ToHashSet();
        var stale = media.Where(m => !kept.Contains(m.Id)).ToList();
        if (stale.Count == 0) return [];
        var staleIds = stale.Select(m => m.Id).ToHashSet();
        foreach (var e in pointing.Where(e => staleIds.Contains(e.AssetId!.Value))) e.AssetId = null;
        var views = staleIds.Select(i => i.ToString()).ToList();
        var thumbnails = await db.Media.Where(m => m.GarmentId == garmentId && m.Kind == "thumbnail" && m.View != null && views.Contains(m.View)).ToListAsync(ct);
        return [.. stale, .. thumbnails];
    }

    public static bool IsListingQuestion(string? question) =>
        question is null or AskQuestion or BrandQuestion or OneCandidateQuestion or ManyCandidatesQuestion;

    public static bool IsAskQuestion(Garment g) => g.PendingQuestion is AskQuestion or BrandQuestion;

    public static bool IsSearchResult(Evidence e) => e.Notes?.StartsWith(SearchNote, StringComparison.Ordinal) == true;

    public static string? NormalizeUrl(string? url)
    {
        if (!SafeFetch.IsWebUrl(url, out var uri)) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        var path = host + uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        // Variant, color and size parameters name a different item, so they stay. Tracking parameters don't, so they go.
        var kept = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Select(p => (Key: Uri.UnescapeDataString(p[0]).ToLowerInvariant(), Value: p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')).Trim().ToLowerInvariant() : ""))
            .Where(p => p.Key.Length > 0 && p.Value.Length > 0 && !IsTrackingParameter(p.Key))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}")
            .ToList();
        return kept.Count == 0 ? path : $"{path}?{string.Join('&', kept)}";
    }

    private static readonly HashSet<string> TrackingParameters = new(StringComparer.Ordinal)
    {
        "gclid", "gbraid", "wbraid", "dclid", "fbclid", "msclkid", "yclid", "igshid", "srsltid", "gad_source", "mc_cid", "mc_eid",
        "_ga", "_gl", "ref", "ref_", "referrer", "source", "src", "cmpid", "sc_cid", "irclickid", "clickid", "_kx", "klaviyo_id",
        "_pos", "_sid", "_ss", "_psq", "_fid", "_bt", "spm", "affiliate", "aff_id", "si", "share",
    };

    private static bool IsTrackingParameter(string key) =>
        key.StartsWith("utm_", StringComparison.Ordinal) || key.StartsWith("pk_", StringComparison.Ordinal) || TrackingParameters.Contains(key);

    public static string? HostOf(string? url) => SafeFetch.IsWebUrl(url, out var uri) ? uri.Host.ToLowerInvariant().Replace("www.", "") : null;

    // "/products/mongolian-cashmere-crewneck-sweater" -> "Mongolian cashmere crewneck sweater".
    public static string? NameFromUrl(string url)
    {
        if (!SafeFetch.IsWebUrl(url, out var uri)) return null;
        var segment = uri.Segments.Select(s => Uri.UnescapeDataString(s.Trim('/'))).LastOrDefault(s => s.Length > 2 && Regex.IsMatch(s, "[a-zA-Z]{3}"));
        if (segment is null) return null;
        segment = Regex.Replace(segment, "\\.(html?|aspx?|php)$", "", RegexOptions.IgnoreCase);
        var words = Regex.Split(segment, "[-_+\\s]+").Where(w => w.Length > 0 && !Regex.IsMatch(w, "^[0-9a-f]{6,}$|^[0-9]+$", RegexOptions.IgnoreCase)).ToList();
        if (words.Count == 0) return null;
        var name = string.Join(' ', words).ToLowerInvariant();
        name = char.ToUpperInvariant(name[0]) + name[1..];
        return name.Length > 200 ? name[..200] : name;
    }

    public static string? CategoryFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var lower = text.ToLowerInvariant();
        // Like Slots.ForCategory, the last garment word names the piece ("shirt dress" is a dress), and of the names
        // ending there the longest wins, so "bow tie" isn't read as "tie" and "running shoes" isn't just "shoes".
        return Slots.KnownCategories
            .Select(k => (Category: k, Match: Regex.Matches(lower, $@"\b{Regex.Escape(k)}s?\b").LastOrDefault()))
            .Where(x => x.Match is not null)
            .OrderByDescending(x => x.Match!.Index + x.Match.Length)
            .ThenByDescending(x => x.Category.Length)
            .Select(x => x.Category)
            .FirstOrDefault();
    }

    // Whether a page reading is the listing: photos or product data. A bare title is often an error page or a sign-in wall.
    public static bool IsUsable(ListingInfo? info) =>
        info is not null && (info.Images.Count > 0 || info.Sku is not null || info.Price is not null);

    public static string Fingerprint(Garment g) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{g.Brand?.Trim().ToLowerInvariant()}|{g.Name.Trim().ToLowerInvariant()}|{g.Color?.Trim().ToLowerInvariant()}")));

    // The link to read the listing from. Confirmed matches and links the person gave come first; search results never count until confirmed.
    public static ListingSource PickSource(Garment g, IReadOnlyCollection<Evidence> evidence)
    {
        var confirmed = evidence.Where(e => e.Status == "confirmed").OrderByDescending(e => e.CreatedAt).ToList();
        var image = confirmed.Select(e => e.ImageUrl).FirstOrDefault(u => SafeFetch.IsWebUrl(u, out _));
        if (g.MatchStatus == "confirmed" && SafeFetch.IsWebUrl(g.RetailerUrl, out _))
            return new ListingSource(g.RetailerUrl, image, confirmed.FirstOrDefault(e => e.Kind == "url" && NormalizeUrl(e.Url) == NormalizeUrl(g.RetailerUrl)), 0);
        if (confirmed.FirstOrDefault(e => e.Kind == "url" && SafeFetch.IsWebUrl(e.Url, out _)) is { } link)
            return new ListingSource(link.Url, image, link, 0);
        var given = evidence.Where(e => e.Kind == "url" && e.Status == "candidate" && !IsSearchResult(e) && SafeFetch.IsWebUrl(e.Url, out _)).ToList();
        if (given.Count == 1) return new ListingSource(given[0].Url, image, given[0], 1);
        return new ListingSource(null, image, confirmed.FirstOrDefault(e => e.ImageUrl == image), given.Count);
    }

    // Where to search: a shop the person's links or orders point at, or a guess from the brand. Null when there's nothing to go on.
    public static SearchTarget? Target(Garment g, IReadOnlyCollection<Evidence> evidence)
    {
        var personal = evidence.Where(e => !IsSearchResult(e) && e.Status != "rejected").OrderByDescending(e => e.CreatedAt).ToList();
        if (personal.Select(e => HostOf(e.Url)).FirstOrDefault(h => h is not null) is { } host) return new SearchTarget(host, true);
        if (ListingSearch.KnownHost(g.Brand) is { } known) return new SearchTarget(known, true);
        var retailer = personal.Select(e => e.Retailer).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
        if (ListingSearch.KnownHost(retailer) is { } knownRetailer) return new SearchTarget(knownRetailer, true);
        if (ListingSearch.HostForBrand(g.Brand) is { } guess) return new SearchTarget(guess, false);
        if (ListingSearch.HostForBrand(retailer) is { } retailerGuess) return new SearchTarget(retailerGuess, false);
        return null;
    }

    public static (string Question, List<string> Options) CandidateQuestion(IReadOnlyList<Evidence> candidates) =>
        candidates.Count == 1
            ? (OneCandidateQuestion, [$"{candidates[0].Id}|{CandidateLabel(candidates[0])}", "none|No, it isn't"])
            : (ManyCandidatesQuestion, candidates.Select(c => $"{c.Id}|{CandidateLabel(c)}").Append("none|Neither of these").ToList());

    // A choice's label names its color and size when the title doesn't, so two colorways of one product read differently.
    public static string CandidateLabel(Evidence c)
    {
        var title = c.Title ?? c.Url ?? "";
        var color = string.IsNullOrWhiteSpace(c.Color) || ColorWords(c.Color).IsSubsetOf(ColorWords(title)) ? null : c.Color.Trim();
        var size = string.IsNullOrWhiteSpace(c.Size) ? null : $"size {c.Size.Trim()}";
        return string.Join(" · ", new[] { title, color, size }.Where(x => x is not null));
    }

    // What says which colorway the person has, most direct first: the color label, an order or link they confirmed,
    // then the garment's name, like "Ponto Short — Light taupe heather".
    public static IEnumerable<string?> ColorHints(Garment g, IEnumerable<Evidence> evidence) =>
        new[] { g.Color }
            .Concat(evidence.Where(e => e.Status == "confirmed" && !string.IsNullOrWhiteSpace(e.Color)).OrderByDescending(e => e.CreatedAt).Select(e => e.Color))
            .Append(g.Name);

    // Listing details fill in what the person hasn't confirmed, over anything a weaker source filled in. Confirmed fields only get a suggestion.
    // On a page with several colorways only the matched one's color is offered; the page's own color is just its default.
    public static void ApplyLabels(Garment g, ListingInfo info, ListingVariant? colorway = null)
    {
        void Offer(string field, string? value, int max)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            value = Clip(value.Trim(), max)!;
            if (field is "color" or "fabric") value = value.ToLowerInvariant();
            AutoLabels.Apply(g, field, value, "listing", 0.9);
        }
        Offer("name", info.Name, 200);
        Offer("brand", info.Brand, 100);
        Offer("color", colorway?.Color ?? (info.HasColorways ? null : info.Color), 60);
        Offer("fabric", info.Material, 100);
        if (CategoryFromText(info.Name) is { } category && (g.Category is "unknown" or "" || DifferentKind(g.Category, category))) Offer("category", category, 40);
    }

    // Whether the listing's title names a different kind of piece than the category so far, like shorts on what a
    // photo or a passing note called chinos. A more general name for the same thing ("shirt" for an oxford shirt)
    // doesn't count, so a specific category isn't traded for a vaguer one.
    public static bool DifferentKind(string current, string listed)
    {
        current = Categories.Normalize(current);
        listed = Categories.Normalize(listed);
        if (current == listed) return false;
        if (Slots.ForCategory(current) != Slots.ForCategory(listed)) return true;
        static bool Short(string c) => Regex.IsMatch(c, @"\bshorts?\b");
        return Short(current) != Short(listed);
    }

    public static string? FormatPrice(decimal? price, string? currency)
    {
        if (price is not { } p) return null;
        var amount = p.ToString("0.00", CultureInfo.InvariantCulture);
        var c = currency?.Trim().ToUpperInvariant();
        return c switch
        {
            "USD" or "" or null => "$" + amount,
            "GBP" => "£" + amount,
            "EUR" => "€" + amount,
            _ => Clip($"{amount} {c}", 40),
        };
    }

    public static string? Clip(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    private static string Simple(string? text) => Regex.Replace((text ?? "").ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

    public static HashSet<string> ColorWords(string? text) =>
        Regex.Split((text ?? "").ToLowerInvariant().Replace("grey", "gray"), "[^a-z]+").Where(w => w.Length > 2).ToHashSet();

    // Two colors are different when both are known and neither says the other: "taupe heather" is "light taupe heather",
    // but "black" isn't "light taupe heather". Unknown colors never count as different.
    public static bool DifferentColors(string? a, string? b)
    {
        var x = ColorWords(a);
        var y = ColorWords(b);
        return x.Count > 0 && y.Count > 0 && !x.IsSubsetOf(y) && !y.IsSubsetOf(x);
    }

    // An item matches a garment with the same product link, or the same shop, name and size. Another color is
    // another piece: one product page usually covers every colorway.
    public static Guid? FindDuplicate(IEnumerable<GarmentKey> garments, string retailer, string name, string? size, string? productUrl, string? color = null)
    {
        var url = NormalizeUrl(productUrl);
        var shop = Simple(retailer);
        var n = Simple(name);
        var s = Simple(size);
        foreach (var g in garments)
        {
            if (DifferentColors(color, g.Color)) continue;
            // The same link in another size is another piece, like a second sweater in L when M is already here.
            if (url is not null && g.Urls.Contains(url) && (s.Length == 0 || Simple(g.Size).Length == 0 || Simple(g.Size) == s)) return g.Id;
            if (n.Length > 0 && Simple(g.Name) == n && Simple(g.Size) == s && g.Retailers.Contains(shop)) return g.Id;
        }
        return null;
    }

    public static GarmentKey KeyFor(Garment g, IEnumerable<Evidence> evidence)
    {
        var list = evidence.Where(e => e.Status != "rejected" && !IsSearchResult(e)).ToList();
        var urls = list.Select(e => NormalizeUrl(e.Url)).Append(NormalizeUrl(g.RetailerUrl)).OfType<string>().ToHashSet();
        var shops = list.Select(e => Simple(e.Retailer)).Append(Simple(g.Brand)).Where(r => r.Length > 0).ToHashSet();
        return new GarmentKey(g.Id, g.Name, g.Size, urls, shops, g.Color);
    }
}

// One rule decides what a garment shows, so approving a catalog edit or choosing the original never
// overrides a chosen shop photo, and switching back to "photo" restores the right one.
public static class GarmentDisplay
{
    public sealed record Choice(Guid? AssetId, string? ThumbnailView, bool Listing);

    public static Choice Choose(Garment g, Guid? approvedAssetId)
    {
        if (g.ImageSource == "listing" && g.ListingAssetId is { } listing) return new Choice(listing, listing.ToString(), true);
        if (!g.UseOriginal && g.ApprovedRevisionId is { } revision && approvedAssetId is { } approved) return new Choice(approved, revision.ToString(), false);
        return new Choice(g.OriginalAssetId, "original", false);
    }

    public static async Task ApplyAsync(CloakroomDb db, Garment g, CancellationToken ct = default)
    {
        Guid? approved = null;
        if (g.ApprovedRevisionId is { } rid)
        {
            approved = db.Revisions.Local.FirstOrDefault(r => r.Id == rid)?.AssetId
                ?? await db.Revisions.Where(r => r.Id == rid).Select(r => r.AssetId).FirstOrDefaultAsync(ct);
        }
        var choice = Choose(g, approved);
        // An original browsers can't show (a legacy HEIC import) stays as a download, never the picture.
        if (choice.AssetId is { } id && id == g.OriginalAssetId && !choice.Listing)
        {
            var type = db.Media.Local.FirstOrDefault(m => m.Id == id)?.ContentType
                ?? await db.Media.Where(m => m.Id == id).Select(m => m.ContentType).FirstOrDefaultAsync(ct);
            if (type is not null && !MediaPolicy.IsWebImage(type)) choice = choice with { AssetId = null };
        }
        g.DisplayAssetId = choice.AssetId;
        g.ThumbnailAssetId = await ThumbnailAsync(db, g.Id, choice.ThumbnailView, ct)
            ?? (choice.Listing ? null : await ThumbnailAsync(db, g.Id, "original", ct));
    }

    private static async Task<Guid?> ThumbnailAsync(CloakroomDb db, Guid garmentId, string? view, CancellationToken ct)
    {
        if (view is null) return null;
        // Thumbnails made in this same unit of work aren't in the database yet.
        var pending = db.ChangeTracker.Entries<MediaAsset>()
            .Where(e => e.State == EntityState.Added && e.Entity.GarmentId == garmentId && e.Entity.Kind == "thumbnail" && e.Entity.View == view)
            .Select(e => e.Entity).OrderByDescending(m => m.CreatedAt).FirstOrDefault();
        if (pending is not null) return pending.Id;
        return await db.Media.Where(m => m.GarmentId == garmentId && m.Kind == "thumbnail" && m.View == view)
            .OrderByDescending(m => m.CreatedAt).Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
    }
}

// Reads listings over the network. Every request uses the "listing" client, which goes through SafeFetch's handler,
// has a short timeout and no automatic retries.
public sealed class ListingFetcher(IHttpClientFactory factory)
{
    public const string ClientName = "listing";
    public const long MaxPageBytes = 4_000_000;
    private const string Html = "text/html,application/xhtml+xml;q=0.9,*/*;q=0.5";

    private HttpClient Client => factory.CreateClient(ClientName);

    // The live page first, its Shopify JSON when the page has no photos, then the Wayback Machine for pages that are gone.
    public async Task<ListingInfo?> FetchAsync(string url, CancellationToken ct)
    {
        var live = await FetchLiveAsync(url, ct);
        if (live is { Images.Count: > 0 }) return live;
        var archived = await FetchArchivedAsync(url, ct);
        if (archived is null) return live;
        archived.Merge(live);
        return archived;
    }

    public async Task<ListingInfo?> FetchLiveAsync(string url, CancellationToken ct)
    {
        ListingInfo? info = null;
        if (await TryGetAsync(url, MaxPageBytes, ct, Html) is { Body: { } body, Status: >= 200 and < 300 } page && IsHtml(page.MediaType))
            info = ListingParser.Parse(Encoding.UTF8.GetString(body), page.Url);
        if (info is { Images.Count: > 0 } || ListingParser.ShopifyJsonUrl(info?.Url ?? url) is not { } json) return info;
        if (await TryGetAsync(json, MaxPageBytes, ct, "application/json") is { Body: { } jsonBody, Status: >= 200 and < 300 }
            && ListingParser.ParseShopify(Encoding.UTF8.GetString(jsonBody), url) is { } shopify)
        {
            if (info is null) return shopify;
            info.Merge(shopify);
        }
        return info;
    }

    public async Task<ListingInfo?> FetchArchivedAsync(string url, CancellationToken ct)
    {
        var candidates = new List<string> { url };
        if (url.Contains('?')) candidates.Add(url.Split('?')[0]);
        foreach (var u in candidates)
        {
            if (await TryGetAsync(Wayback.AvailabilityUrl(u), 200_000, ct, "application/json") is not { Body: { } body, Status: 200 }) continue;
            if (Wayback.ParseTimestamp(Encoding.UTF8.GetString(body)) is not { } ts) continue;
            if (await TryGetAsync(Wayback.PageUrl(ts, u), MaxPageBytes, ct, Html) is not { Body: { } html, Status: >= 200 and < 300 }) return null;
            var info = ListingParser.Parse(Encoding.UTF8.GetString(html), u);
            info.Url = url;
            info.Archived = true;
            info.ArchiveTimestamp = ts;
            return info;
        }
        return null;
    }

    public async Task<List<ListingCandidate>> SearchSiteAsync(string host, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var result = await TryGetAsync(ListingSearch.SuggestUrl(host, query), 1_000_000, ct, "application/json");
        return result is { Body: { } body, Status: >= 200 and < 300 } ? ListingSearch.ParseSuggest(Encoding.UTF8.GetString(body), host) : [];
    }

    public Task<List<ListingCandidate>?> SearchWebAsync(string key, string query, string? site, CancellationToken ct) =>
        WebIq.SearchAsync(Client, key, query, site, ct);

    // An image as bytes and its sniffed type, from the live URL or, failing that, the archive copy.
    public async Task<(byte[] Bytes, string Type)?> DownloadImageAsync(string url, string? archiveTimestamp, long maxBytes, CancellationToken ct)
    {
        // A timestamp means the page itself came from the archive because the shop didn't answer, so the shop's own image
        // server likely won't either. Asking the archive first saves waiting out that timeout.
        foreach (var u in archiveTimestamp is null ? [url] : new[] { Wayback.ImageUrl(archiveTimestamp, url), url })
        {
            if (await TryGetAsync(u, maxBytes, ct, "image/avif;q=0,image/webp,image/jpeg,image/png,image/*;q=0.8") is not { Body: { Length: > 0 } body, Status: >= 200 and < 300 }) continue;
            var type = ImageSniffer.Detect(body.AsSpan(0, Math.Min(body.Length, 64)));
            if (type is not null && ImageSniffer.Allowed.Contains(type)) return (body, type);
        }
        return null;
    }

    private static bool IsHtml(string? type) => type is null or "text/html" or "application/xhtml+xml";

    private async Task<FetchResult?> TryGetAsync(string url, long max, CancellationToken ct, string accept)
    {
        try
        {
            return await SafeFetch.GetAsync(Client, url, max, ct, accept);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}

// The per-account photo storage limit, shared by the api and the worker. It's a soft limit: each writer checks what's
// stored plus what it's about to add, but two writers at the same moment can each see the same room left.
public static class StorageLimit
{
    public const long DefaultQuotaBytes = 5L * 1024 * 1024 * 1024;
    // Archiving keeps a garment's photos, so only deleting frees room.
    public const string Full = "Your photo storage is about full. Delete garments or photos you don't need to make room.";
    public const string ImportTooBig = "This export looks bigger than the photo storage you have left. Delete garments or photos you don't need to make room.";
    public const string ListingPhotosSkipped = "Found the listing, but your photo storage is about full, so its photos weren't saved. Delete garments or photos you don't need to make room.";
}
