using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class ReceiptParsingTests
{
    private const string OrderEmail = """
        From: "Arket" <orders@arket.com>
        To: Adam Example <adam@example.com>
        Subject: =?UTF-8?Q?Your_order_has_been_dispatched?=
        Date: Tue, 14 May 2024 09:12:00 +0100
        MIME-Version: 1.0
        Content-Type: multipart/alternative; boundary="b1"

        --b1
        Content-Type: text/plain; charset=utf-8
        Content-Transfer-Encoding: quoted-printable

        Hello Adam,
        Your order 123456 is on its way.

        Linen overshirt
        Color: Light blue
        Size: M
        Style number: 1234567-002
        =C2=A365.00

        Wool socks
        Color: Gray
        Size: 39-41
        =C2=A38.00

        Delivery address: 1 High Street, London SW1A 1AA
        Paid with card 4111 1111 1111 1111
        --b1
        Content-Type: text/html; charset=utf-8
        Content-Transfer-Encoding: base64

        PHA+PGEgaHJlZj0iaHR0cHM6Ly93d3cuYXJrZXQuY29tL2VuX2diL3Byb2R1Y3QvbGluZW4tb3ZlcnNoaXJ0LTEyMzQ1NjcwMDIuaHRtbD91dG1fc291cmNlPWVtYWlsIj5MaW5lbiBvdmVyc2hpcnQ8L2E+PC9wPg==
        --b1--
        """;

    private static readonly ReceiptTarget Shirt = new("Light blue linen overshirt", "shirt", "light blue", "Arket", null, null);

    [Fact]
    public void An_order_email_is_decoded_without_keeping_the_senders_address()
    {
        var mail = MimeText.Parse(Encoding.UTF8.GetBytes(OrderEmail.Replace("\n", "\r\n")));

        Assert.Equal("Your order has been dispatched", mail.Subject);
        Assert.Equal("Arket", mail.Sender);
        Assert.Equal("arket.com", mail.SenderDomain);
        Assert.Contains("£65.00", mail.Text);
        Assert.Contains(mail.Links, l => l.Contains("linen-overshirt"));
        Assert.DoesNotContain("orders@arket.com", mail.Sender + mail.SenderDomain + mail.Subject);
        Assert.Equal(new DateOnly(2024, 5, 14), DateOnly.FromDateTime(mail.Date!.Value.UtcDateTime));
    }

    [Fact]
    public void Rules_pick_the_matching_line_with_its_size_color_and_style_code()
    {
        var mail = MimeText.Parse(Encoding.UTF8.GetBytes(OrderEmail));
        var lines = ReceiptRules.Extract(mail, Shirt);

        var line = Assert.Single(lines);
        Assert.Equal("Linen overshirt", line.Item);
        Assert.Equal("M", line.Size);
        Assert.Equal("Light blue", line.Color);
        Assert.Equal("1234567-002", line.Sku);
        Assert.Equal("£65.00", line.Price);
        Assert.Equal("Arket", line.Brand);
        Assert.Equal(new DateOnly(2024, 5, 14), line.Date);
        // The product page on the shop's own domain, without tracking parameters.
        Assert.Equal("https://www.arket.com/en_gb/product/linen-overshirt-1234567002.html", line.Link);
    }

    [Fact]
    public void Two_colors_of_one_product_on_an_order_are_two_lines_and_the_pieces_own_color_comes_first()
    {
        var mail = MimeText.FromText("Thanks for your order\nPonto Performance Short\nColor: Black\nSize: M\n$89.00\nPonto Performance Short\nColor: Light Taupe Heather\nSize: M\n$89.00")
            with { Subject = "Your Vuori order" };
        var shorts = new ReceiptTarget("Ponto Performance Short", "shorts", "light taupe heather", "Vuori", null, "M");

        var lines = ReceiptRules.Extract(mail, shorts);

        Assert.Equal(["Light Taupe Heather", "Black"], lines.Select(l => l.Color));
        Assert.Contains("not light taupe heather", lines[1].Reason);
        // A model's pick in another color ranks below one in this color, too.
        var ai = shorts.PreferOwnColor([lines[1] with { Score = 10 }, lines[0] with { Score = 8 }]);
        Assert.Equal("Light Taupe Heather", ai[0].Color);
    }

    [Fact]
    public void Nothing_is_found_in_mail_that_isnt_an_order()
    {
        var mail = MimeText.FromText("Linen overshirt\nColour: Light blue\nSize: M\nNew season styles just landed.");
        Assert.Empty(ReceiptRules.Extract(mail with { Subject = "Spring edit" }, Shirt));
    }

    [Fact]
    public void Redact_removes_email_addresses_card_numbers_and_postcodes()
    {
        var v = ReceiptRules.Redact("Sent to adam@example.com, card 4111 1111 1111 1111, SW1A 1AA. Linen shirt");
        Assert.DoesNotContain("@", v);
        Assert.DoesNotContain("4111", v);
        Assert.DoesNotContain("SW1A", v);
        Assert.Contains("Linen shirt", v);
    }

    [Fact]
    public void Ai_answers_only_keep_links_that_are_really_in_the_receipt()
    {
        var mail = new MailText("Your order", "Arket", "arket.com", new DateTimeOffset(2024, 5, 14, 0, 0, 0, TimeSpan.Zero),
            "Linen overshirt M", ["https://www.arket.com/p/123456?utm_source=email"]);
        var json = """
            {"lines": [
              {"receipt": 1, "item": "Linen overshirt", "size": "M", "link": "https://www.arket.com/p/123456?utm_source=email", "likely": true, "reason": "Same item"},
              {"receipt": 1, "item": "Linen pants", "link": "https://evil.example/p/1", "reason": "Made up link"},
              {"receipt": 1, "item": "Socks for adam@example.com", "link": null}
            ]}
            """;
        var lines = ReceiptAi.Parse(json, [mail]);

        Assert.Equal(3, lines.Count);
        Assert.Equal("https://www.arket.com/p/123456", lines[0].Link);
        Assert.Equal(10, lines[0].Score);
        Assert.Null(lines.Single(l => l.Item == "Linen pants").Link);
        Assert.DoesNotContain(lines, l => l.Item.Contains('@'));
        Assert.All(lines, l => Assert.Equal(new DateOnly(2024, 5, 14), l.Date));
    }

    [Fact]
    public void Ai_answers_without_a_link_use_the_receipts_only_product_page()
    {
        var json = """{"lines": [{"receipt": 1, "item": "Linen overshirt", "size": "M"}]}""";
        var one = new MailText("Your order", "Arket", "arket.com", null, "Linen overshirt M",
            ["https://www.arket.com/p/123456?utm_source=email", "https://www.arket.com/account/orders"]);
        var two = one with { Links = ["https://www.arket.com/p/123456", "https://www.arket.com/p/654321"] };

        Assert.Equal("https://www.arket.com/p/123456", ReceiptAi.Parse(json, [one]).Single().Link);
        Assert.Null(ReceiptAi.Parse(json, [two]).Single().Link);
    }

    [Fact]
    public void Ai_prompt_text_has_addresses_and_card_numbers_removed()
    {
        var mail = MimeText.FromText("Order for adam@example.com\nLinen overshirt\nCard 4111111111111111");
        var text = ReceiptAi.UserText(Shirt, [mail]);
        Assert.DoesNotContain("adam@example.com", text);
        Assert.DoesNotContain("4111111111111111", text);
        Assert.Contains("Linen overshirt", text);
    }

    [Theory]
    [InlineData("Hi Adam,", "Hi,")]
    [InlineData("Dear Adam Example:", "Dear:")]
    [InlineData("Hello Adam!", "Hello!")]
    [InlineData("Thanks for your order, Adam!", "Thanks for your order!")]
    [InlineData("Adam, thanks for shopping with us.", "thanks for shopping with us.")]
    [InlineData("Hi there,", "Hi there,")]
    public void Greetings_lose_the_persons_name(string value, string expected) => Assert.Equal(expected, ReceiptRules.Redact(value));

    [Fact]
    public void Street_addresses_are_removed_but_order_lines_stay()
    {
        var text = ReceiptRules.Redact("""
            Hi Adam,
            Shipping address
            Adam Example
            221B Baker Street
            London
            Linen overshirt
            Size: M
            £65.00

            Deliver to: 1600 Pennsylvania Avenue NW, Washington, DC 20500
            Flat 4, Rose Court
            Springfield, IL 62704
            Wool socks  Size: 39-41  £8.00
            """);

        Assert.DoesNotContain("Adam", text);
        Assert.DoesNotContain("Baker", text);
        Assert.DoesNotContain("Pennsylvania", text);
        Assert.DoesNotContain("Flat 4", text);
        Assert.DoesNotContain("Springfield", text);
        Assert.Contains("Linen overshirt\nSize: M\n£65.00", text);
        Assert.Contains("Wool socks Size: 39-41 £8.00", text);
    }

    [Fact]
    public void Ai_prompt_text_has_greeting_names_and_street_addresses_removed()
    {
        var mail = MimeText.Parse(Encoding.UTF8.GetBytes(OrderEmail));
        var text = ReceiptAi.UserText(Shirt, [mail]);
        Assert.DoesNotContain("Adam", text);
        Assert.DoesNotContain("High Street", text);
        Assert.Contains("Linen overshirt", text);
        Assert.Contains("Size: M", text);
    }

    [Fact]
    public void Text_is_read_from_plain_and_compressed_pdf_streams()
    {
        var plain = Pdf("BT /F1 12 Tf 72 712 Td (Order receipt) Tj T* (Linen overshirt  Size: M) Tj ET"u8.ToArray(), compress: false);
        var deflated = Pdf("BT [(Wool) -250 (socks)] TJ ET"u8.ToArray(), compress: true);

        Assert.True(PdfText.LooksLikePdf(plain));
        Assert.Contains("Linen overshirt", PdfText.Extract(plain));
        Assert.Contains("Size: M", PdfText.Extract(plain));
        Assert.Contains("Wool", PdfText.Extract(deflated));
        Assert.Contains("socks", PdfText.Extract(deflated));
    }

    private static byte[] Pdf(byte[] content, bool compress)
    {
        var body = content;
        if (compress)
        {
            using var buffer = new MemoryStream();
            using (var z = new System.IO.Compression.ZLibStream(buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) z.Write(content);
            body = buffer.ToArray();
        }
        using var pdf = new MemoryStream();
        pdf.Write(Encoding.ASCII.GetBytes($"%PDF-1.4\n1 0 obj\n<< /Length {body.Length}{(compress ? " /Filter /FlateDecode" : "")} >>\nstream\n"));
        pdf.Write(body);
        pdf.Write(Encoding.ASCII.GetBytes("\nendstream\nendobj\n%%EOF\n"));
        return pdf.ToArray();
    }

}

public class ReceiptServiceTests : IDisposable
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Mum = Guid.NewGuid();
    private readonly TestDb store = new();
    private readonly FakeBlobs blobs = new();

    public void Dispose() => store.Dispose();

    private (ReceiptService Service, CloakroomDb Db, FakeQueues Queues) Service(Guid owner)
    {
        var db = store.Open(owner);
        var current = new CurrentAccount { Id = owner };
        var queues = new FakeQueues();
        var options = Options.Create(new CloakroomOptions());
        var media = new MediaStore(blobs);
        var garments = new GarmentService(db, current, media, new JobQueue(queues), Links.None,
            new FakeHttpFactory(new FakeHandler(_ => null)), options, Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);
        return (new ReceiptService(db, current, media, new JobQueue(queues), garments, options, NullLogger<ReceiptService>.Instance), db, queues);
    }

    [Fact]
    public async Task A_receipt_is_queued_once_and_only_for_the_callers_own_garment()
    {
        var (service, db, queues) = Service(Adam);
        var mine = new Garment { OwnerId = Adam, Name = "Linen overshirt", Category = "shirt", Brand = "Arket" };
        db.Garments.Add(mine);
        await db.SaveChangesAsync();
        var mumDb = store.Open(Mum);
        var theirs = new Garment { OwnerId = Mum, Name = "Coat", Category = "coat" };
        mumDb.Garments.Add(theirs);
        await mumDb.SaveChangesAsync();

        await service.AddReceiptAsync(mine.Id, null, null, "Your order\nLinen overshirt\nSize: M", CancellationToken.None);
        var receipt = await db.ReceiptUploads.SingleAsync();
        Assert.Equal(("text", "queued"), (receipt.Source, receipt.Status));
        Assert.StartsWith($"{Adam:N}/receipt-upload/", receipt.UploadBlob);
        Assert.Equal("receipts", (await db.Jobs.SingleAsync(j => j.Id == receipt.JobId)).Kind);
        Assert.Single(queues.Queue.Sent);

        // A second one while the first is still being read is refused, and its upload doesn't linger.
        Assert.Equal(409, (await Assert.ThrowsAsync<ServiceException>(() => service.AddReceiptAsync(mine.Id, null, null, "Another order", CancellationToken.None))).Status);
        Assert.Equal([receipt.UploadBlob!], blobs.Stored.Keys);
        Assert.Equal(404, (await Assert.ThrowsAsync<ServiceException>(() => service.AddReceiptAsync(theirs.Id, null, null, "Order", CancellationToken.None))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ServiceException>(() => service.StatusAsync(theirs.Id))).Status);
        Assert.Empty(await store.Open(Mum).ReceiptUploads.ToListAsync());
    }

    [Fact]
    public async Task Only_emails_pdfs_screenshots_and_text_are_accepted()
    {
        var (service, db, _) = Service(Adam);
        var g = new Garment { OwnerId = Adam, Name = "Shirt", Category = "shirt" };
        db.Garments.Add(g);
        await db.SaveChangesAsync();

        var binary = new MemoryStream([0x00, 0x01, 0x02, 0xFF, 0xFE, 0x00, 0x10]);
        Assert.Equal(415, (await Assert.ThrowsAsync<ServiceException>(() => service.AddReceiptAsync(g.Id, binary, "thing.bin", null, CancellationToken.None))).Status);
        await Assert.ThrowsAsync<ServiceException>(() => service.AddReceiptAsync(g.Id, null, null, "   ", CancellationToken.None));

        await service.AddReceiptAsync(g.Id, new MemoryStream(Encoding.UTF8.GetBytes("From: Arket <orders@arket.com>\r\nSubject: Your order\r\n\r\nLinen overshirt\r\n")), "order.eml", null, CancellationToken.None);
        var receipt = await db.ReceiptUploads.SingleAsync();
        Assert.Equal(("file", "order.eml"), (receipt.Source, receipt.FileName));
        Assert.Equal("message/rfc822", blobs.Stored[receipt.UploadBlob!]);
    }

    [Fact]
    public async Task Picking_an_order_line_fills_the_size_and_keeps_the_garments_link()
    {
        var (_, db, queues) = Service(Adam);
        var current = new CurrentAccount { Id = Adam };
        var garments = new GarmentService(db, current, new MediaStore(blobs), new JobQueue(queues), Links.None,
            new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()), Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);
        var g = new Garment { OwnerId = Adam, Name = "Linen overshirt", Category = "shirt", RetailerUrl = "https://www.arket.com/p/1", MatchStatus = "possible" };
        var order = new Evidence { OwnerId = Adam, GarmentId = g.Id, Kind = "order", Title = "Linen overshirt — Arket, 14 May 2024", Size = "M", Sku = "1234567-002" };
        var other = new Evidence { OwnerId = Adam, GarmentId = g.Id, Kind = "order", Title = "Linen overshirt — Arket, 2 Jun 2023", Size = "L" };
        db.Garments.Add(g);
        db.Evidence.AddRange(order, other);
        await db.SaveChangesAsync();

        await garments.SelectMatchAsync(g.Id, order.Id);

        var fresh = await store.Open(Adam).Garments.SingleAsync();
        Assert.Equal("M", fresh.Size);
        Assert.Equal("1234567-002", fresh.StyleCode);
        Assert.Equal("https://www.arket.com/p/1", fresh.RetailerUrl);
        Assert.Equal("rejected", (await store.Open(Adam).Evidence.SingleAsync(e => e.Id == other.Id)).Status);
    }
}

// Blob storage in memory: name to content type.
internal sealed class FakeBlobs : BlobServiceClient
{
    public readonly Dictionary<string, string> Stored = [];
    public override BlobContainerClient GetBlobContainerClient(string blobContainerName) => new Container(this);

    private sealed class Container(FakeBlobs owner) : BlobContainerClient
    {
        public override BlobClient GetBlobClient(string blobName) => new Blob(owner, blobName);
    }

    private sealed class Blob(FakeBlobs owner, string name) : BlobClient
    {
        public override Task<Response<BlobContentInfo>> UploadAsync(Stream content, BlobUploadOptions options, CancellationToken cancellationToken = default)
        {
            owner.Stored[name] = options.HttpHeaders.ContentType;
            return Task.FromResult<Response<BlobContentInfo>>(null!);
        }

        public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption = default, BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue(owner.Stored.Remove(name), null!));
    }
}
