using System.Net;
using System.Text;

namespace Cloakroom.Tests;

public class ListingParsingTests
{
    [Fact]
    public void Json_ld_product_gives_name_brand_color_price_and_every_image()
    {
        const string html = """
            <html><head>
            <meta property="og:image" content="https://cdn.example.com/og.jpg">
            <script type="application/ld+json">
            { "@context": "https://schema.org", "@graph": [
              { "@type": "BreadcrumbList", "itemListElement": [] },
              { "@type": "Product", "name": "Mongolian Cashmere Crewneck Sweater", "brand": { "@type": "Brand", "name": "Quince" },
                "color": "Heather Gray", "material": "100% Mongolian cashmere", "sku": "W-SW-1",
                "image": ["/img/front.jpg", "https://cdn.example.com/back.jpg?v=2"],
                "offers": { "@type": "Offer", "price": "50.00", "priceCurrency": "USD" } }
            ] }
            </script></head></html>
            """;

        var info = ListingParser.Parse(html, "https://www.onequince.com/women/cashmere-crewneck");

        Assert.Equal("Mongolian Cashmere Crewneck Sweater", info.Name);
        Assert.Equal("Quince", info.Brand);
        Assert.Equal("Heather Gray", info.Color);
        Assert.Equal("$50.00", info.PriceText);
        Assert.Equal(["https://www.onequince.com/img/front.jpg", "https://cdn.example.com/back.jpg?v=2", "https://cdn.example.com/og.jpg"], info.Images);
    }

    [Fact]
    public void The_bought_colorways_photos_come_first_and_other_colorways_photos_are_left_out()
    {
        // The page's main photo is the default black; the person bought the green.
        const string html = """
            <script type="application/ld+json">
            { "@type": "ProductGroup", "name": "Ponto Short", "image": ["https://cdn.example.com/black-1.jpg"],
              "hasVariant": [
                { "@type": "Product", "color": "Black", "image": "https://cdn.example.com/black-1.jpg" },
                { "@type": "Product", "color": "Dark Heather Green", "image": ["https://cdn.example.com/green-1.jpg", "https://cdn.example.com/green-2.jpg"] } ] }
            </script>
            """;

        var info = ListingParser.Parse(html, "https://www.rei.com/product/1");

        Assert.Equal(["https://cdn.example.com/green-1.jpg", "https://cdn.example.com/green-2.jpg"], info.ImagesFor("green"));
        Assert.Equal(["https://cdn.example.com/black-1.jpg"], info.ImagesFor("black"));
        // No colorway to go by: the page's photos as they are, for the catalog step to check.
        Assert.Equal(["https://cdn.example.com/black-1.jpg"], info.ImagesFor(null));
        // A catalog redo only prefers photos when the page has the garment's colorway.
        Assert.Equal(["https://cdn.example.com/green-1.jpg", "https://cdn.example.com/green-2.jpg"], info.ColorwayImages("Forest green"));
        Assert.Null(info.ColorwayImages("red"));
        Assert.Null(info.ColorwayImages(null));
    }

    [Fact]
    public void Open_graph_fills_in_when_there_is_no_json_ld()
    {
        const string html = """
            <title>Fallback title</title>
            <meta property="og:title" content="Linen Shirt &amp; Co">
            <meta content="//cdn.shop.com/a.jpg" property="og:image">
            <meta property="og:image" content="https://cdn.shop.com/a.jpg?width=200">
            <meta property="product:price:amount" content="39.90"><meta property="product:price:currency" content="GBP">
            """;

        var info = ListingParser.Parse(html, "https://shop.com/products/linen-shirt");

        Assert.Equal("Linen Shirt & Co", info.Name);
        Assert.Equal(["https://cdn.shop.com/a.jpg"], info.Images);
        Assert.Equal("£39.90", info.PriceText);
    }

    [Fact]
    public void Shopify_product_json_and_js_both_parse()
    {
        const string json = """{ "product": { "title": "Oxford Shirt", "vendor": "Taylor Stitch", "images": [ { "src": "https://cdn.shopify.com/s/1.jpg" }, { "src": "https://cdn.shopify.com/s/2.jpg" } ], "variants": [ { "price": "128.00", "sku": "OX-1" } ] } }""";
        const string js = """{ "title": "Oxford Shirt", "vendor": "Taylor Stitch", "price": 12800, "images": ["//cdn.shopify.com/s/1.jpg"] }""";

        var fromJson = ListingParser.ParseShopify(json, "https://taylorstitch.com/products/oxford")!;
        var fromJs = ListingParser.ParseShopify(js, "https://taylorstitch.com/products/oxford")!;

        Assert.Equal("Oxford Shirt", fromJson.Name);
        Assert.Equal("Taylor Stitch", fromJson.Brand);
        Assert.Equal("$128.00", fromJson.PriceText);
        Assert.Equal("OX-1", fromJson.Sku);
        Assert.Equal(2, fromJson.Images.Count);
        Assert.Equal("$128.00", fromJs.PriceText);
        Assert.Equal(["https://cdn.shopify.com/s/1.jpg"], fromJs.Images);
        Assert.Equal("https://taylorstitch.com/products/oxford.json", ListingParser.ShopifyJsonUrl("https://taylorstitch.com/products/oxford/?variant=1"));
        Assert.Null(ListingParser.ShopifyJsonUrl("https://taylorstitch.com/collections/shirts"));
    }

    [Fact]
    public void Shopify_suggest_results_become_absolute_candidates()
    {
        const string json = """{ "resources": { "results": { "products": [ { "title": "Cashmere Crewneck", "url": "/products/cashmere-crewneck?_pos=1", "image": "https://cdn.shopify.com/c.jpg", "price": "50.00" }, { "title": "", "url": "/products/x" } ] } } }""";

        var results = ListingSearch.ParseSuggest(json, "onequince.com");

        var only = Assert.Single(results);
        Assert.Equal("https://onequince.com/products/cashmere-crewneck", only.Url);
        Assert.Equal("50.00", only.Price);
        Assert.Contains("resources%5Btype%5D=product", ListingSearch.SuggestUrl("onequince.com", "cashmere crewneck"));
        Assert.Empty(ListingSearch.ParseSuggest("not json", "onequince.com"));
    }

    [Fact]
    public void Wayback_urls_and_snapshot_timestamp()
    {
        Assert.Equal("https://archive.org/wayback/available?url=https%3A%2F%2Fshop.com%2Fp%3Fa%3D1", Wayback.AvailabilityUrl("https://shop.com/p?a=1"));
        Assert.Equal("https://web.archive.org/web/20210304050607id_/https://shop.com/p", Wayback.PageUrl("20210304050607", "https://shop.com/p"));
        Assert.Equal("https://web.archive.org/web/20210304050607im_/https://cdn.shop.com/a.jpg", Wayback.ImageUrl("20210304050607", "https://cdn.shop.com/a.jpg"));
        Assert.Equal("20210304050607", Wayback.ParseTimestamp("""{"archived_snapshots":{"closest":{"available":true,"status":"200","timestamp":"20210304050607"}}}"""));
        Assert.Null(Wayback.ParseTimestamp("""{"archived_snapshots":{}}"""));
    }

    [Fact]
    public void Score_prefers_titles_that_match_name_color_and_type()
    {
        var g = Wardrobe.Piece("Cashmere crewneck", "sweater", color: "gray", brand: "Quince");

        var right = ListingSearch.Score("Mongolian Cashmere Crewneck Sweater - Gray", g);
        var wrongType = ListingSearch.Score("Cashmere Crewneck Dress", g);
        var unrelated = ListingSearch.Score("Silk Pillowcase", g);

        Assert.True(right > 0.9, $"right {right}");
        Assert.True(wrongType < right);
        Assert.True(unrelated < 0.35, $"unrelated {unrelated}");
    }

    [Fact]
    public void Names_and_categories_come_from_product_links()
    {
        Assert.Equal("Mongolian cashmere crewneck sweater", Listings.NameFromUrl("https://www.onequince.com/products/mongolian-cashmere-crewneck-sweater?variant=123"));
        Assert.Equal("sweater", Listings.CategoryFromText("Mongolian cashmere crewneck sweater"));
        Assert.Equal("onequince.com/products/a", Listings.NormalizeUrl("https://WWW.onequince.com/products/A/?utm_campaign=spring&fbclid=1"));
    }

    [Fact]
    public void Display_prefers_a_chosen_shop_photo_over_approved_edits_and_the_original()
    {
        var original = Guid.NewGuid();
        var listing = Guid.NewGuid();
        var approved = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var g = Wardrobe.Piece("Shirt", "shirt");
        g.OriginalAssetId = original;
        g.ApprovedRevisionId = revision;
        g.ListingAssetId = listing;
        g.ImageSource = "listing";

        Assert.Equal(new GarmentDisplay.Choice(listing, listing.ToString(), true), GarmentDisplay.Choose(g, approved));

        // Using the original while the shop photo is chosen keeps the shop photo.
        g.UseOriginal = true;
        Assert.Equal(listing, GarmentDisplay.Choose(g, approved).AssetId);

        // Back to "photo": the original, because the person chose it over the edit.
        g.ImageSource = "photo";
        Assert.Equal(new GarmentDisplay.Choice(original, "original", false), GarmentDisplay.Choose(g, approved));

        g.UseOriginal = false;
        Assert.Equal(new GarmentDisplay.Choice(approved, revision.ToString(), false), GarmentDisplay.Choose(g, approved));
    }

    [Fact]
    public void Duplicates_match_by_link_or_by_shop_name_and_size()
    {
        var existing = Wardrobe.Piece("Cashmere crewneck", "sweater", size: "M");
        var evidence = new[] { new Evidence { Kind = "note", Retailer = "Quince", GarmentId = existing.Id, Status = "confirmed" },
                               new Evidence { Kind = "url", Url = "https://www.onequince.com/products/crew", GarmentId = existing.Id, Status = "confirmed" } };
        var keys = new[] { Listings.KeyFor(existing, evidence) };

        Assert.Equal(existing.Id, Listings.FindDuplicate(keys, "Someone else", "Other", null, "https://onequince.com/products/crew?utm_source=mail"));
        // A variant link is a different product choice, so it isn't the same piece by link alone.
        Assert.Null(Listings.FindDuplicate(keys, "Someone else", "Other", null, "https://onequince.com/products/crew?variant=2"));
        Assert.Equal(existing.Id, Listings.FindDuplicate(keys, "quince", "Cashmere Crewneck", "m", null));
        Assert.Null(Listings.FindDuplicate(keys, "Quince", "Cashmere crewneck", "L", null));
        Assert.Null(Listings.FindDuplicate(keys, "Everlane", "Cashmere crewneck", "M", null));
    }

    [Fact]
    public void Another_color_of_a_piece_already_here_is_a_new_piece_even_with_the_same_link()
    {
        var black = Wardrobe.Piece("Ponto Performance Short", "shorts", size: "M", color: "black");
        var evidence = new[] { new Evidence { Kind = "url", Url = "https://vuori.com/products/ponto-short", Retailer = "Vuori", GarmentId = black.Id, Status = "confirmed" } };
        var keys = new[] { Listings.KeyFor(black, evidence) };

        Assert.Null(Listings.FindDuplicate(keys, "Vuori", "Ponto Performance Short", "M", "https://vuori.com/products/ponto-short", "light taupe heather"));
        Assert.Null(Listings.FindDuplicate(keys, "Vuori", "Ponto Performance Short", "M", null, "Light Taupe Heather"));
        // The same color said more or less fully is the same piece, and so is one whose color isn't known.
        Assert.Equal(black.Id, Listings.FindDuplicate(keys, "Vuori", "Ponto Performance Short", "M", "https://vuori.com/products/ponto-short", "Black"));
        Assert.Equal(black.Id, Listings.FindDuplicate(keys, "Vuori", "Other", null, "https://vuori.com/products/ponto-short", null));
        Assert.False(Listings.DifferentColors("taupe heather", "Light taupe heather"));
        Assert.False(Listings.DifferentColors("heather grey", "Heather Gray"));
        Assert.True(Listings.DifferentColors("heather grey", "light taupe heather"));
    }

    [Fact]
    public void A_colorway_named_only_in_the_garments_name_picks_its_photos_and_color()
    {
        const string html = """
            <script type="application/ld+json">
            { "@type": "ProductGroup", "name": "Ponto Performance Short", "color": "Black", "image": ["https://cdn.example.com/black-1.jpg"],
              "hasVariant": [
                { "@type": "Product", "color": "Black", "image": "https://cdn.example.com/black-1.jpg" },
                { "@type": "Product", "color": "Light Taupe Heather", "image": "https://cdn.example.com/taupe-1.jpg" } ] }
            </script>
            """;
        var info = ListingParser.Parse(html, "https://vuori.com/products/ponto-short");
        var g = Wardrobe.Piece("Vuori Ponto Performance Short — Light taupe heather", "shorts");

        var colorway = info.VariantFor(Listings.ColorHints(g, []));
        Assert.Equal("Light Taupe Heather", colorway?.Color);
        Listings.ApplyLabels(g, info, colorway);
        Assert.Equal("light taupe heather", g.Color);

        // An order line the person confirmed says which colorway it is when the garment has no color yet.
        var bare = Wardrobe.Piece("Ponto Performance Short", "shorts");
        var order = new Evidence { Kind = "order", Status = "confirmed", Color = "Light taupe heather", GarmentId = bare.Id };
        Assert.Equal("Light Taupe Heather", info.VariantFor(Listings.ColorHints(bare, [order]))?.Color);

        // With nothing to go by, the page's default color is only one of its colorways, so it isn't applied.
        Assert.Null(info.VariantFor(Listings.ColorHints(bare, [])));
        Listings.ApplyLabels(bare, info);
        Assert.Null(bare.Color);
    }

    [Fact]
    public void Which_one_is_yours_names_each_options_color_and_size()
    {
        var black = new Evidence { Id = Guid.NewGuid(), Kind = "order", Title = "Ponto Performance Short — Vuori", Color = "Black", Size = "M" };
        var taupe = new Evidence { Id = Guid.NewGuid(), Kind = "order", Title = "Ponto Performance Short — Vuori", Color = "Light taupe heather", Size = "M" };
        var named = new Evidence { Id = Guid.NewGuid(), Kind = "url", Title = "Ponto Short in Black", Color = "black" };

        var (_, options) = Listings.CandidateQuestion([black, taupe, named]);

        Assert.Equal($"{black.Id}|Ponto Performance Short — Vuori · Black · size M", options[0]);
        Assert.Equal($"{taupe.Id}|Ponto Performance Short — Vuori · Light taupe heather · size M", options[1]);
        Assert.Equal($"{named.Id}|Ponto Short in Black", options[2]);
    }

    [Fact]
    public void Search_targets_prefer_the_persons_own_links_then_known_shops()
    {
        var g = Wardrobe.Piece("Crewneck", "sweater", brand: "Quince");
        Assert.Equal(new SearchTarget("onequince.com", true), Listings.Target(g, []));

        var fromOrder = new[] { new Evidence { Kind = "note", Retailer = "Everlane", Status = "confirmed" } };
        Assert.Equal(new SearchTarget("everlane.com", true), Listings.Target(Wardrobe.Piece("Tee", "t-shirt"), fromOrder));

        Assert.Equal(new SearchTarget("acmeknits.com", false), Listings.Target(Wardrobe.Piece("Tee", "t-shirt", brand: "Acme Knits"), []));
        Assert.Null(Listings.Target(Wardrobe.Piece("Tee", "t-shirt"), []));
    }

    [Fact]
    public void Search_results_never_count_as_the_persons_pick()
    {
        var g = Wardrobe.Piece("Crewneck", "sweater");
        var found = new Evidence { Kind = "url", Url = "https://shop.com/products/a", Status = "candidate", Notes = Listings.SearchNote + " on shop.com." };
        Assert.Null(Listings.PickSource(g, [found]).PageUrl);

        var given = new Evidence { Kind = "url", Url = "https://shop.com/products/b", Status = "candidate", Notes = "Link you gave." };
        Assert.Equal("https://shop.com/products/b", Listings.PickSource(g, [found, given]).PageUrl);
    }
}

// Answers requests from a lookup of url -> response, and records every request it saw.
internal sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage?> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Seen { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Seen.Add((request, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
        return respond(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public static HttpResponseMessage Text(string body, string type = "text/html") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };
}

internal sealed class FakeHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

public class ListingFetcherTests
{
    [Fact]
    public async Task A_gone_page_is_read_from_the_wayback_machine()
    {
        const string page = "https://www.onequince.com/products/old-crewneck";
        var handler = new FakeHandler(r => r.RequestUri!.ToString() switch
        {
            var u when u.StartsWith("https://archive.org/wayback/available") =>
                FakeHandler.Text("""{"archived_snapshots":{"closest":{"available":true,"timestamp":"20220101000000"}}}""", "application/json"),
            "https://web.archive.org/web/20220101000000id_/" + page =>
                FakeHandler.Text("""<meta property="og:title" content="Old Crewneck"><meta property="og:image" content="https://cdn.onequince.com/old.jpg">"""),
            _ => new HttpResponseMessage(HttpStatusCode.Gone),
        });
        var fetcher = new ListingFetcher(new FakeHttpFactory(handler));

        var info = await fetcher.FetchAsync(page, TestContext.Current.CancellationToken);

        Assert.NotNull(info);
        Assert.True(info.Archived);
        Assert.Equal("20220101000000", info.ArchiveTimestamp);
        Assert.Equal("Old Crewneck", info.Name);
        Assert.Equal(["https://cdn.onequince.com/old.jpg"], info.Images);
        Assert.Equal(page, info.Url);
        // The live page, then its Shopify JSON, before the archive.
        Assert.Contains(handler.Seen, s => s.Request.RequestUri!.ToString() == page + ".json");
    }

    [Fact]
    public async Task Images_are_sniffed_and_fall_back_to_the_archive_copy()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0];
        var handler = new FakeHandler(r => r.RequestUri!.ToString() switch
        {
            "https://cdn.shop.com/a.jpg" => FakeHandler.Text("<html>not an image</html>"),
            "https://web.archive.org/web/2020im_/https://cdn.shop.com/a.jpg" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) },
            _ => null,
        });
        var fetcher = new ListingFetcher(new FakeHttpFactory(handler));

        var image = await fetcher.DownloadImageAsync("https://cdn.shop.com/a.jpg", "2020", 1_000_000, TestContext.Current.CancellationToken);
        var none = await fetcher.DownloadImageAsync("https://cdn.shop.com/a.jpg", null, 1_000_000, TestContext.Current.CancellationToken);

        Assert.Equal("image/jpeg", image?.Type);
        Assert.Null(none);
        // An archived page means the shop didn't answer, so its image server isn't asked first.
        Assert.Equal("https://web.archive.org/web/2020im_/https://cdn.shop.com/a.jpg", handler.Seen[0].Request.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("chinos", "Ponto Shorts - Men's", "shorts")]
    [InlineData("pants", "Merino crew sweater", "sweater")]
    [InlineData("oxford shirt", "Oxford Cloth Button-Down Shirt", "oxford shirt")]
    [InlineData("shorts", "Baggies Shorts 5in", "shorts")]
    public void A_listing_title_corrects_a_category_of_another_kind_but_never_trades_it_for_a_vaguer_one(string current, string title, string expected)
    {
        var g = Wardrobe.Piece("Grey chinos from Uniqlo", current);
        Listings.ApplyLabels(g, new ListingInfo { Url = "https://example.com/p", Name = title });
        Assert.Equal(expected, g.Category);
    }
}
