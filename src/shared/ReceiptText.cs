using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cloakroom;

// The parts of an email that matter for a receipt. Addresses never leave this record: only the sender's name and domain.
public sealed record MailText(string Subject, string Sender, string SenderDomain, DateTimeOffset? Date, string Text, List<string> Links);

public static class MimeText
{
    public const int MaxText = 60_000;

    static MimeText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static MailText Parse(byte[] raw)
    {
        var (headers, body) = Split(raw);
        var plain = new StringBuilder();
        var html = new StringBuilder();
        Walk(headers, body, plain, html, 0);
        var links = Links(html.ToString());
        var text = plain.Length >= 200 || html.Length == 0 ? plain.ToString() : HtmlToText(html.ToString());
        if (text.Length < 200 && html.Length > 0 && plain.Length > 0) text = HtmlToText(html.ToString());
        var (sender, domain) = Sender(Header(headers, "From"));
        DateTimeOffset? date = DateTimeOffset.TryParse(Regex.Replace(Header(headers, "Date") ?? "", @"\s*\([^)]*\)\s*$", ""), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d) ? d : null;
        return new MailText(Clip(DecodeWords(Header(headers, "Subject") ?? ""), 300), sender, domain, date, Clip(Tidy(text), MaxText), links);
    }

    // Pasted text or a text file: no headers, just the words.
    public static MailText FromText(string text) => new("", "", "", null, Clip(Tidy(text), MaxText), Links(text));

    public static bool LooksLikeEmail(byte[] raw)
    {
        var head = Encoding.ASCII.GetString(raw, 0, Math.Min(raw.Length, 4096));
        return Regex.IsMatch(head, @"^(From|Received|Return-Path|Delivered-To|MIME-Version|Date|Subject|Message-ID|To|X-[\w-]+):", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            && Regex.IsMatch(head, @"^(From|Subject):", RegexOptions.Multiline | RegexOptions.IgnoreCase);
    }

    private static void Walk(Dictionary<string, string> headers, byte[] body, StringBuilder plain, StringBuilder html, int depth)
    {
        var type = Header(headers, "Content-Type") ?? "text/plain";
        var mediaType = type.Split(';')[0].Trim().ToLowerInvariant();
        if (depth < 6 && mediaType.StartsWith("multipart/", StringComparison.Ordinal) && Param(type, "boundary") is { } boundary)
        {
            foreach (var part in Parts(body, boundary))
            {
                var (h, b) = Split(part);
                Walk(h, b, plain, html, depth + 1);
            }
            return;
        }
        if (mediaType == "message/rfc822" && depth < 6)
        {
            var (h, b) = Split(Decode(body, Header(headers, "Content-Transfer-Encoding")));
            Walk(h, b, plain, html, depth + 1);
            return;
        }
        if (Header(headers, "Content-Disposition")?.TrimStart().StartsWith("attachment", StringComparison.OrdinalIgnoreCase) == true) return;
        if (mediaType is not ("text/plain" or "text/html")) return;
        var bytes = Decode(body, Header(headers, "Content-Transfer-Encoding"));
        var text = Charset(Param(type, "charset")).GetString(bytes);
        (mediaType == "text/html" ? html : plain).Append(text).Append('\n');
    }

    private static (Dictionary<string, string> Headers, byte[] Body) Split(byte[] raw)
    {
        var at = IndexOf(raw, "\r\n\r\n"u8);
        var skip = 4;
        var lf = IndexOf(raw, "\n\n"u8);
        if (at < 0 || (lf >= 0 && lf < at)) { at = lf; skip = 2; }
        var headerText = Encoding.Latin1.GetString(raw, 0, at < 0 ? raw.Length : at);
        var body = at < 0 ? [] : raw[(at + skip)..];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Regex.Replace(headerText, @"\r?\n[ \t]+", " ").Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            if (!headers.ContainsKey(name)) headers[name] = line[(colon + 1)..].Trim();
        }
        return (headers, body);
    }

    private static IEnumerable<byte[]> Parts(byte[] body, string boundary)
    {
        var text = Encoding.Latin1.GetString(body);
        var marker = "--" + boundary;
        var pieces = text.Split(marker);
        // The preamble comes before the first boundary, and everything after the closing "--" is the epilogue.
        foreach (var piece in pieces.Skip(1))
        {
            if (piece.StartsWith("--", StringComparison.Ordinal)) break;
            var trimmed = piece.StartsWith("\r\n", StringComparison.Ordinal) ? piece[2..] : piece.TrimStart('\n');
            yield return Encoding.Latin1.GetBytes(trimmed);
        }
    }

    private static byte[] Decode(byte[] body, string? encoding)
    {
        switch ((encoding ?? "").Trim().ToLowerInvariant())
        {
            case "base64":
                var clean = Regex.Replace(Encoding.Latin1.GetString(body), @"[^A-Za-z0-9+/=]", "");
                clean = clean.TrimEnd('=');
                clean = clean[..(clean.Length - clean.Length % 4 == 1 ? clean.Length - 1 : clean.Length)];
                clean = clean.PadRight(clean.Length + (4 - clean.Length % 4) % 4, '=');
                try { return Convert.FromBase64String(clean); } catch (FormatException) { return []; }
            case "quoted-printable":
                return QuotedPrintable(body, underscoreIsSpace: false);
            default:
                return body;
        }
    }

    private static byte[] QuotedPrintable(byte[] input, bool underscoreIsSpace)
    {
        var output = new MemoryStream(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            var b = input[i];
            if (b == '=' && i + 1 < input.Length && input[i + 1] is (byte)'\r' or (byte)'\n')
            {
                i += input[i + 1] == '\r' && i + 2 < input.Length && input[i + 2] == '\n' ? 2 : 1;
                continue;
            }
            if (b == '=' && i + 2 < input.Length && IsHex(input[i + 1]) && IsHex(input[i + 2]))
            {
                output.WriteByte(Convert.ToByte(Encoding.ASCII.GetString(input, i + 1, 2), 16));
                i += 2;
                continue;
            }
            output.WriteByte(underscoreIsSpace && b == '_' ? (byte)' ' : b);
        }
        return output.ToArray();
    }

    private static bool IsHex(byte b) => b is >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'F' or >= (byte)'a' and <= (byte)'f';

    private static Encoding Charset(string? name)
    {
        try { return string.IsNullOrWhiteSpace(name) ? Encoding.UTF8 : Encoding.GetEncoding(name.Trim('"', ' ')); }
        catch (ArgumentException) { return Encoding.UTF8; }
    }

    // =?utf-8?B?...?= and =?iso-8859-1?Q?...?= in headers.
    public static string DecodeWords(string value) =>
        Regex.Replace(Regex.Replace(value, @"\?=\s+=\?", "?==?"), @"=\?([^?]+)\?([BbQq])\?([^?]*)\?=", m =>
        {
            var bytes = m.Groups[2].Value is "B" or "b"
                ? Decode(Encoding.ASCII.GetBytes(m.Groups[3].Value), "base64")
                : QuotedPrintable(Encoding.ASCII.GetBytes(m.Groups[3].Value), underscoreIsSpace: true);
            return Charset(m.Groups[1].Value.Split('*')[0]).GetString(bytes);
        });

    private static string? Header(Dictionary<string, string> headers, string name) => headers.TryGetValue(name, out var v) ? v : null;

    private static string? Param(string header, string name)
    {
        var m = Regex.Match(header, $@";\s*{name}\s*=\s*(""([^""]*)""|[^;\s]+)", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value) : null;
    }

    // "Uniqlo <orders@mail.uniqlo.com>" gives "Uniqlo" and "uniqlo.com". The address itself is dropped.
    private static (string Name, string Domain) Sender(string? from)
    {
        var value = DecodeWords(from ?? "");
        var address = Regex.Match(value, @"[\w.+\-]+@([\w\-]+(?:\.[\w\-]+)+)");
        var host = address.Success ? address.Groups[1].Value.ToLowerInvariant() : "";
        var labels = host.Split('.');
        var domain = labels.Length >= 3 && labels[^2].Length <= 3 && labels[^1].Length == 2 ? string.Join('.', labels[^3..]) : labels.Length >= 2 ? string.Join('.', labels[^2..]) : host;
        var name = Regex.Replace(value, @"<[^>]*>|[\w.+\-]+@[\w.\-]+", "").Trim().Trim('"', '\'', ' ');
        if (Regex.IsMatch(name, @"^(no-?reply|do-?not-?reply|orders?|info|hello|support|service|notifications?)$", RegexOptions.IgnoreCase)) name = "";
        if (name.Length == 0 && domain.Length > 0) name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(domain.Split('.')[0]);
        return (Clip(name, 100), domain);
    }

    public static string HtmlToText(string html)
    {
        var s = Regex.Replace(html, @"<(script|style|head|title)\b[^>]*>.*?</\1\s*>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<!--.*?-->", " ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"<\s*(br|/p|/div|/tr|/li|/h[1-6]|/table|p|div|tr|li|h[1-6])\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\s*/?\s*(td|th)\b[^>]*>", "  ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", " ");
        return WebUtility.HtmlDecode(s);
    }

    private static List<string> Links(string text) =>
        Regex.Matches(text, @"https?://[^\s""'<>()]+", RegexOptions.IgnoreCase).Select(m => WebUtility.HtmlDecode(m.Value).TrimEnd('.', ',', ';'))
            .Where(u => u.Length <= 1000).Distinct().Take(300).ToList();

    private static string Tidy(string text)
    {
        var lines = text.Replace("\r", "").Replace('\u00a0', ' ').Replace("\u200c", "").Replace("\u200b", "").Split('\n')
            .Select(l => Regex.Replace(l, @"[ \t]{3,}", "  ").Trim()).Where(l => l.Length > 0);
        return string.Join('\n', lines);
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private static int IndexOf(byte[] haystack, ReadOnlySpan<byte> needle) => haystack.AsSpan().IndexOf(needle);
}

// Text from a PDF receipt, as far as it can be read without a PDF library: text drawn with Tj and TJ, in compressed or
// plain content streams. PDFs that draw text with embedded font encodings come back empty, and the person is told so.
public static class PdfText
{
    public static bool LooksLikePdf(byte[] raw) => raw.Length > 4 && raw.AsSpan(0, 5).SequenceEqual("%PDF-"u8);

    public static string Extract(byte[] pdf)
    {
        var data = Encoding.Latin1.GetString(pdf);
        var output = new StringBuilder();
        foreach (Match m in Regex.Matches(data, @"stream\r?\n"))
        {
            var start = m.Index + m.Length;
            var end = data.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) break;
            var dict = data[Math.Max(0, m.Index - 300)..m.Index];
            var bytes = pdf.AsSpan(start, end - start).ToArray();
            string content;
            if (dict.Contains("/FlateDecode", StringComparison.Ordinal))
            {
                try
                {
                    using var z = new ZLibStream(new MemoryStream(bytes), CompressionMode.Decompress);
                    using var outStream = new MemoryStream();
                    var buffer = new byte[8192];
                    int read;
                    while ((read = z.Read(buffer)) > 0 && outStream.Length < 4_000_000) outStream.Write(buffer, 0, read);
                    content = Encoding.Latin1.GetString(outStream.ToArray());
                }
                catch (InvalidDataException) { continue; }
            }
            else if (dict.Contains("/Filter", StringComparison.Ordinal)) continue;
            else content = Encoding.Latin1.GetString(bytes);
            if (!content.Contains("BT", StringComparison.Ordinal)) continue;
            AppendText(content, output);
            if (output.Length > MimeText.MaxText) break;
        }
        return output.ToString();
    }

    private static void AppendText(string content, StringBuilder output)
    {
        foreach (Match block in Regex.Matches(content, @"BT(.*?)ET", RegexOptions.Singleline))
        {
            var line = new StringBuilder();
            foreach (Match op in Regex.Matches(block.Groups[1].Value, @"\((?:\\.|[^\\)])*\)\s*(?:Tj|'|"")|\[(?:\\.|[^\]\\])*\]\s*TJ|(?:-?[\d.]+\s+){2}T[dD]|T\*", RegexOptions.Singleline))
            {
                var v = op.Value;
                if (v.EndsWith("Td") || v.EndsWith("TD") || v == "T*")
                {
                    var numbers = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (v == "T*" || (numbers.Length >= 2 && double.TryParse(numbers[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var dy) && dy != 0))
                    {
                        if (line.Length > 0) { output.AppendLine(line.ToString().Trim()); line.Clear(); }
                    }
                    else line.Append(' ');
                    continue;
                }
                if (v.EndsWith("TJ"))
                {
                    foreach (Match part in Regex.Matches(v, @"\((?:\\.|[^\\)])*\)|-?\d+(?:\.\d+)?"))
                    {
                        if (part.Value.StartsWith('(')) line.Append(Unescape(part.Value[1..^1]));
                        else if (double.TryParse(part.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var gap) && gap < -200) line.Append(' ');
                    }
                }
                else
                {
                    var close = v.LastIndexOf(')');
                    line.Append(Unescape(v[1..close]));
                }
            }
            if (line.Length > 0) output.AppendLine(line.ToString().Trim());
        }
    }

    private static string Unescape(string s) => Regex.Replace(s, @"\\([nrtbf()\\]|[0-7]{1,3})", m => m.Groups[1].Value switch
    {
        "n" => "\n", "r" => "", "t" => " ", "b" or "f" => "", "(" => "(", ")" => ")", "\\" => "\\",
        var octal => ((char)Convert.ToInt32(octal, 8)).ToString(),
    });
}

// What the garment is, as far as a receipt search needs to know.
public sealed record ReceiptTarget(string? Name, string? Category, string? Color, string? Brand, string? StyleCode, string? Size)
{
    public static ReceiptTarget From(Garment g) => new(g.Name, g.Category, g.Color, g.Brand, g.StyleCode, g.Size);

    // An order line in another color is another colorway of the product, so it ranks below lines in this one.
    public const int OtherColorPenalty = 4;

    public bool IsOtherColor(string? lineColor) => Listings.DifferentColors(Color, lineColor);

    public List<OrderLine> PreferOwnColor(IEnumerable<OrderLine> lines) =>
        lines.Select(l => IsOtherColor(l.Color) ? l with { Score = l.Score - OtherColorPenalty } : l).OrderByDescending(l => l.Score).ToList();

    private static readonly HashSet<string> Filler = ["the", "and", "with", "for", "unknown", "item", "piece", "other"];

    // Words that describe the item itself, like "linen" and "shirt", without the color or brand.
    public IReadOnlyList<string> ItemWords()
    {
        var brand = (Brand ?? "").ToLowerInvariant();
        var color = (Color ?? "").ToLowerInvariant();
        return Regex.Split($"{Name} {Category}".ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Where(w => w.Length >= 3 && !Filler.Contains(w) && !brand.Contains(w) && !color.Split(' ').Contains(w))
            .Distinct().Take(6).ToList();
    }
}

// One item from an order, receipt, shipping notice, exchange or return. Only these fields are ever saved.
public sealed record OrderLine(
    string Item, string? Merchant, string? Brand, string? Sku, string? Color, string? Size, string? Price, DateOnly? Date,
    string? Link, string Reason, int Score);

// Finds order lines in receipt text with rules, for when no model is configured or AI is turned off.
public static partial class ReceiptRules
{
    private const int MaxPerMessage = 3;

    public static bool IsOrderMessage(MailText mail) =>
        OrderPattern().IsMatch(mail.Subject) || OrderPattern().IsMatch(mail.Text.Length > 3000 ? mail.Text[..3000] : mail.Text);

    public static List<OrderLine> Extract(MailText mail, ReceiptTarget target)
    {
        if (!IsOrderMessage(mail)) return [];
        var lines = mail.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(3000).ToList();
        var blocks = new List<(string Title, string Details)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsTitle(lines[i])) continue;
            var details = new StringBuilder(lines[i]);
            var j = i + 1;
            for (; j < lines.Count && j <= i + 6; j++)
            {
                if (IsAttribute(lines[j])) details.Append('\n').Append(lines[j]);
                else if (IsTitle(lines[j])) break;
            }
            var text = details.ToString();
            if (!HasAttribute(text)) continue;
            blocks.Add((CleanTitle(lines[i]), text));
            i = j - 1;
        }

        var merchant = string.IsNullOrWhiteSpace(mail.Sender) ? null : mail.Sender;
        var brandSaid = Mentions(mail, target.Brand);
        var words = target.ItemWords();
        var found = new List<OrderLine>();
        // The same product can be on an order twice in different colors or sizes; each is its own line.
        var read = blocks.Select(b => (b.Title, b.Details,
            Color: ColorPattern().Match(b.Details) is { Success: true } c ? c.Groups[1].Value.Trim() : null, Size: IntakeHints.SizeFrom(b.Details)));
        foreach (var (title, details, color, size) in read.DistinctBy(b => (b.Title.ToLowerInvariant(), b.Color?.ToLowerInvariant(), b.Size)))
        {
            var sku = SkuPattern().Match(details) is { Success: true } s && s.Groups[1].Value.Any(char.IsDigit) ? s.Groups[1].Value.Trim('.', '-') : null;
            var price = PricePattern().Match(details) is { Success: true } p ? p.Value : null;
            var titleWords = Regex.Split(title.ToLowerInvariant(), @"[^\p{L}\p{N}]+").ToHashSet();
            var matched = words.Where(w => titleWords.Contains(w) || titleWords.Contains(w.TrimEnd('s'))).ToList();
            var score = matched.Count * 2;
            var skuMatch = sku is not null && Squash(sku) == Squash(target.StyleCode);
            if (skuMatch) score += 6;
            if (target.Color is { } tc && (color ?? title).Contains(tc, StringComparison.OrdinalIgnoreCase)) score += 1;
            if (brandSaid) score += 1;
            if (score == 0 || (matched.Count == 0 && !skuMatch && !(brandSaid && blocks.Count == 1))) continue;
            var otherColor = target.IsOtherColor(color);
            if (otherColor) score -= ReceiptTarget.OtherColorPenalty;
            var reasons = new List<string>();
            if (skuMatch) reasons.Add("same style code");
            if (matched.Count > 0) reasons.Add($"mentions {string.Join(" and ", matched.Select(m => $"“{m}”"))}");
            if (brandSaid) reasons.Add($"mentions {target.Brand}");
            if (otherColor) reasons.Add($"but in {color}, not {target.Color}");
            found.Add(new OrderLine(
                Redact(title), merchant, brandSaid ? target.Brand : null, sku, color, size, price,
                mail.Date is { } d ? DateOnly.FromDateTime(d.UtcDateTime) : null, ProductLink(mail, title), Capitalise(string.Join(", ", reasons)) + ".", score));
        }
        return found.OrderByDescending(f => f.Score).Take(MaxPerMessage).ToList();
    }

    private static bool Mentions(MailText mail, string? word) =>
        !string.IsNullOrWhiteSpace(word) && (mail.Sender.Contains(word, StringComparison.OrdinalIgnoreCase) || mail.Subject.Contains(word, StringComparison.OrdinalIgnoreCase)
            || mail.SenderDomain.Contains(Regex.Replace(word, @"[^A-Za-z0-9]", ""), StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(mail.Text, $@"(?<![\p{{L}}]){Regex.Escape(word)}(?![\p{{L}}])", RegexOptions.IgnoreCase));

    private static bool IsTitle(string line)
    {
        if (line.Length is < 4 or > 120 || StopPattern().IsMatch(line) || !Regex.IsMatch(line, @"\p{L}{3,}")) return false;
        var stripped = AttributePattern().Replace(PricePattern().Replace(line, ""), "").Trim(' ', '-', '|', ':', '·', ',');
        var count = stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return count is >= 1 and <= 14 && Regex.IsMatch(stripped, @"\p{L}{3,}") && !Regex.IsMatch(stripped, @"^(qty|quantity|size|color|price)\b", RegexOptions.IgnoreCase);
    }

    private static bool IsAttribute(string line) =>
        line.Length <= 80 && (AttributePattern().IsMatch(line) || Regex.IsMatch(line, $"^{PricePattern()}$", RegexOptions.IgnoreCase) || SkuPattern().IsMatch(line));

    private static bool HasAttribute(string text) => AttributePattern().IsMatch(text) || SkuPattern().IsMatch(text) || PricePattern().IsMatch(text);

    private static string CleanTitle(string line)
    {
        var t = PricePattern().Replace(line, "");
        t = Regex.Replace(t, @"\b(size|color|qty|quantity)\s*[:\-]?.*$", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"^\d+\s*[x×]\s*", "", RegexOptions.IgnoreCase);
        return Regex.Replace(t, @"\s+", " ").Trim(' ', '-', '|', ':', '·', ',');
    }

    // A product page on the sender's own site, without tracking parameters. Tracking redirects and account links are skipped.
    private static string? ProductLink(MailText mail, string title) => ProductLinks(mail).FirstOrDefault();

    internal static IEnumerable<string> ProductLinks(MailText mail)
    {
        if (mail.SenderDomain.Length == 0) yield break;
        foreach (var link in mail.Links)
        {
            if (!SafeFetch.IsWebUrl(link, out var uri) || uri.Scheme != "https") continue;
            if (!uri.Host.EndsWith(mail.SenderDomain, StringComparison.OrdinalIgnoreCase)) continue;
            if (Regex.IsMatch(uri.AbsolutePath, @"unsubscribe|track|click|account|login|sign|order|email|preferences|privacy|help|returns", RegexOptions.IgnoreCase)) continue;
            if (!Regex.IsMatch(uri.AbsolutePath, @"/(p|product|products|dp|item|prd|pd)/|\d{5,}|\.html?$", RegexOptions.IgnoreCase)) continue;
            yield return new UriBuilder(uri) { Query = "", Fragment = "" }.Uri.ToString();
        }
    }

    // Saved text never carries an email address, a card number or a postcode, even when a receipt line had one.
    // The same goes for the person's name in a greeting and their street address, which also never reach the model.
    public static string Redact(string value)
    {
        var v = value.Replace("\r\n", "\n");
        v = AddressBlockPattern().Replace(v, "");
        v = StreetPattern().Replace(v, "");
        v = CityZipPattern().Replace(v, "");
        v = GreetingPattern().Replace(v, "$1");
        v = ThanksNamePattern().Replace(v, "$1");
        v = Regex.Replace(v, @"[\w.+\-]+@[\w\-]+(\.[\w\-]+)+", "");
        v = Regex.Replace(v, @"\b(?:\d[ \-]?){12,19}\b", "");
        v = Regex.Replace(v, @"\b[A-Z]{1,2}\d[A-Z\d]?\s+\d[A-Z]{2}\b", "");
        v = Regex.Replace(v, @"[ \t]{2,}", " ");
        v = Regex.Replace(v, @"[ \t]*\n[ \t]*", "\n");
        return Regex.Replace(v, @"\n{3,}", "\n\n").Trim();
    }

    public static string? Squash(string? v) => v is null ? null : Regex.Replace(v, @"[^A-Za-z0-9]", "").ToUpperInvariant();

    private static string Capitalise(string v) => v.Length == 0 ? v : char.ToUpperInvariant(v[0]) + v[1..];

    [GeneratedRegex(@"\b(order|receipt|dispatched|shipped|on its way|delivered|delivery confirmation|return|exchange|refund|purchase|invoice|your items)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OrderPattern();

    [GeneratedRegex(@"^(order|subtotal|sub-total|total|delivery|shipping|postage|tax|vat|discount|promo|address|billing|payment|paid|card|visa|mastercard|amex|paypal|thank|thanks|hello|hi\b|dear|account|track|help|unsubscribe|privacy|returns? policy|invoice|estimated|arriving|view|manage|download|questions|need help|summary|item(s)?$|qty$|quantity$|price$|description$)", RegexOptions.IgnoreCase)]
    private static partial Regex StopPattern();

    [GeneratedRegex(@"\b(size|color|qty|quantity|variant|fit|waist|length|leg)\s*[:\-]", RegexOptions.IgnoreCase)]
    private static partial Regex AttributePattern();

    [GeneratedRegex(@"\b(?:sku|style\s*(?:no\.?|number|code)?|item\s*(?:no\.?|number|code|#)|product\s*(?:code|no\.?|number|id)|art(?:icle)?\.?\s*(?:no\.?|number)?|ref(?:erence)?\s*(?:no\.?)?|model\s*(?:no\.?)?)\s*[:#.]?\s*([A-Z0-9][A-Z0-9\-/.]{3,30})", RegexOptions.IgnoreCase)]
    private static partial Regex SkuPattern();

    [GeneratedRegex(@"\bcolor\s*[:\-]\s*([A-Za-z][A-Za-z /\-]{1,40}?)(?=\s{2,}|\s*[|,;·]|\s+(?:size|qty|quantity|sku|style|price|item)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ColorPattern();

    [GeneratedRegex(@"(?:£|\$|€|GBP\s?|USD\s?|EUR\s?)\d{1,5}(?:[.,]\d{2})?")]
    private static partial Regex PricePattern();

    // A labeled address, with up to five lines under it. Lines with a price or an item detail are order lines, and so is
    // the line just above one (the item's name), so they stay.
    [GeneratedRegex(@"^[ \t]*(?:(?:shipping|delivery|billing|postal|mailing|home)\s+address|ship(?:ping)?\s+to|deliver(?:ing|ed|y)?\s+to|bill(?:ing)?\s+to)[ \t]*(?::[^\n]*)?$(?:\n(?![^\n]*(?:£|\$|€|\b(?:size|color|qty|sku)\b))[ \t]*\S[^\n]*$(?!\n[^\n]*(?:£|\$|€|\b(?:size|color|qty|sku)\b))){0,5}", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AddressBlockPattern();

    // A street line like "221B Baker Street" or "Flat 4", wherever it appears.
    [GeneratedRegex(@"^(?![^\n]*(?:£|\$|€))[^\n]*(?:\b\d{1,5}[A-Za-z]?,?[ \t]+(?:[\p{L}'.\-]+[ \t]+){1,4}(?:street|st|road|rd|avenue|ave|lane|ln|drive|dr|close|court|ct|place|pl|boulevard|blvd|crescent|terrace|grove|square|sq|parade|mews|highway|hwy|parkway|pkwy|circle|cir)\b|\b(?:flat|apt|apartment|suite)\.?[ \t]*#?\d)[^\n]*\n?", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex StreetPattern();

    // A US city line like "Springfield, IL 62704".
    [GeneratedRegex(@"^[ \t]*[\p{L} .'\-]+,[ \t]*[A-Z]{2}[ \t]+\d{5}(?:-\d{4})?[ \t]*\n?", RegexOptions.Multiline)]
    private static partial Regex CityZipPattern();

    // "Hi Adam," or "Dear Adam Smith:" keeps the greeting and loses the name.
    [GeneratedRegex(@"^([ \t]*(?i:hi|hello|hey|hiya|dear|good morning|good afternoon|good evening))[ \t]+\p{Lu}[\p{L}'\-]*(?:[ \t]+\p{Lu}[\p{L}'\-.]*){0,2}(?=[ \t]*[,!:.]|[ \t]*$)", RegexOptions.Multiline)]
    private static partial Regex GreetingPattern();

    // "Thanks for your order, Adam!" and "Adam, thanks for your order".
    [GeneratedRegex(@"((?i:thanks|thank you)[^\n,!.]{0,60}),[ \t]*\p{Lu}[\p{L}'\-]*(?:[ \t]+\p{Lu}[\p{L}'\-]*)?(?=[ \t]*[!.]|[ \t]*$)|^[ \t]*\p{Lu}[\p{L}'\-]*,[ \t]+(?=(?i:thanks|thank you|your|we've|we have|good news|great news))", RegexOptions.Multiline)]
    private static partial Regex ThanksNamePattern();
}

// Order lines from a language model, given the garment and up to a few receipts. Kept free of I/O so it can be tested.
public static class ReceiptAi
{
    public const int MaxTextPerReceipt = 6000;

    public const string SystemPrompt = """
        You read order confirmations, receipts, shipping notices, exchanges and returns for a private wardrobe app.
        You get a description of one garment the person owns, then one or more receipts, each numbered.
        Find the order lines that could be this garment. Ignore every other item, marketing, and anything that isn't an order.
        Never copy names, email addresses, postal addresses, phone numbers, order totals or payment details.
        Answer with one JSON object and nothing else: {"lines": [ ... ]}, an empty array when nothing fits. Each line has:
        receipt (the receipt number), item (the product name as written), merchant (the shop), brand, sku (style, item or product code),
        color, size (exactly as written), price (the item's price with currency), date (YYYY-MM-DD, the order or receipt date),
        link (a product page link only if it appears in the receipt), likely (true when the details clearly match the garment;
        a line in another color is another colorway of the product, not this garment, so likely is false),
        reason (under 15 words, why it matches). Use null for anything not stated. Write the reason in American English.
        """;

    public static string UserText(ReceiptTarget target, IReadOnlyList<MailText> receipts)
    {
        var lines = new List<string>
        {
            "The garment: " + string.Join(", ", new[]
            {
                target.Name, target.Category is "unknown" ? null : target.Category, target.Color is null ? null : $"color {target.Color}",
                target.Brand is null ? null : $"brand {target.Brand}", target.StyleCode is null ? null : $"style code {target.StyleCode}",
                target.Size is null ? null : $"size {target.Size}",
            }.Where(v => !string.IsNullOrWhiteSpace(v))),
        };
        foreach (var (mail, i) in receipts.Select((m, i) => (m, i)))
        {
            var text = ReceiptRules.Redact(mail.Text);
            lines.Add($"\nReceipt {i + 1}" + (mail.Sender.Length > 0 ? $" from {mail.Sender}" : "") + (mail.Date is { } d ? $", {d:yyyy-MM-dd}" : "")
                + (mail.Subject.Length > 0 ? $", subject \"{ReceiptRules.Redact(mail.Subject)}\"" : "") + ":");
            lines.Add(text.Length > MaxTextPerReceipt ? text[..MaxTextPerReceipt] : text);
        }
        return string.Join('\n', lines);
    }

    public static List<OrderLine> Parse(string json, IReadOnlyList<MailText> receipts)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("lines", out var array) || array.ValueKind != JsonValueKind.Array) return [];
        var found = new List<OrderLine>();
        foreach (var line in array.EnumerateArray().Take(10))
        {
            if (line.ValueKind != JsonValueKind.Object) continue;
            string? Read(string key, int max) => line.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                ? Listings.Clip(ReceiptRules.Redact(v.GetString()!.Trim()), max) : null;
            if (Read("item", 200) is not { } item) continue;
            var index = line.TryGetProperty("receipt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var n) ? n - 1 : 0;
            var mail = index >= 0 && index < receipts.Count ? receipts[index] : null;
            DateOnly? date = DateOnly.TryParseExact(Read("date", 10) ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
                : mail?.Date is { } md ? DateOnly.FromDateTime(md.UtcDateTime) : null;
            // A link only counts when it's really in that receipt, so a made-up one never gets saved.
            var given = Read("link", 1000);
            var link = given is { } l && mail is not null && (mail.Links.Contains(l) || mail.Text.Contains(l, StringComparison.Ordinal))
                && SafeFetch.IsWebUrl(l, out var uri) && uri.Scheme == "https" ? new UriBuilder(uri) { Query = "", Fragment = "" }.Uri.ToString()
                // The model often leaves the link out. Then use the receipt's product page, but only when it has just one.
                : given is null && mail is not null && ReceiptRules.ProductLinks(mail).Distinct().ToList() is [var only] ? only : null;
            var likely = line.TryGetProperty("likely", out var lk) && lk.ValueKind == JsonValueKind.True;
            var merchant = Read("merchant", 100) ?? (mail?.Sender is { Length: > 0 } s ? s : null);
            found.Add(new OrderLine(item, merchant, Read("brand", 100), Read("sku", 100), Read("color", 60), Read("size", IntakeHints.MaxSize),
                Read("price", 40), date, link, Read("reason", 200) ?? "Read from the receipt.", likely ? 10 : 5));
        }
        return found.OrderByDescending(f => f.Score).ToList();
    }
}
