#:sdk Microsoft.NET.Sdk.Web

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));
var app = builder.Build();

var items = new ConcurrentDictionary<int, WardrobeItem>();
var nextId = 0;
foreach (var seed in new[]
{
    new WardrobeItem(0, "White oxford shirt", Category.Top, "white", ["casual", "work"]),
    new WardrobeItem(0, "Navy crewneck sweater", Category.Top, "navy", ["casual"]),
    new WardrobeItem(0, "Dark selvedge jeans", Category.Bottom, "indigo", ["casual"]),
    new WardrobeItem(0, "Grey wool trousers", Category.Bottom, "grey", ["work", "formal"]),
    new WardrobeItem(0, "White leather sneakers", Category.Shoes, "white", ["casual"]),
    new WardrobeItem(0, "Brown derby shoes", Category.Shoes, "brown", ["work", "formal"]),
    new WardrobeItem(0, "Camel overcoat", Category.Outerwear, "camel", ["work", "formal", "casual"]),
})
{
    var id = Interlocked.Increment(ref nextId);
    items[id] = seed with { Id = id };
}

app.MapGet("/items", () => items.Values.OrderBy(i => i.Id).ToArray());

app.MapPost("/items", (WardrobeItem item) =>
{
    if (string.IsNullOrWhiteSpace(item.Name))
    {
        return Results.BadRequest("Name is required.");
    }

    var id = Interlocked.Increment(ref nextId);
    var created = item with { Id = id };
    items[id] = created;
    return Results.Created($"/items/{id}", created);
});

app.MapDelete("/items/{id:int}", (int id) =>
    items.TryRemove(id, out _) ? Results.NoContent() : Results.NotFound());

app.MapGet("/outfit", (string? occasion) =>
{
    occasion = string.IsNullOrWhiteSpace(occasion) ? "casual" : occasion.Trim().ToLowerInvariant();

    WardrobeItem? Pick(Category category) => items.Values
        .Where(i => i.Category == category && i.Occasions.Contains(occasion, StringComparer.OrdinalIgnoreCase))
        .OrderBy(_ => Random.Shared.Next())
        .FirstOrDefault();

    var pieces = new[] { Category.Top, Category.Bottom, Category.Shoes, Category.Outerwear }
        .Select(Pick)
        .OfType<WardrobeItem>()
        .ToList();

    return pieces.Count == 0
        ? Results.NotFound($"Nothing in the wardrobe is tagged '{occasion}'.")
        : Results.Ok(new Outfit(occasion, pieces));
});

app.MapGet("/health", () => Results.Ok());

app.Run();

enum Category { Top, Bottom, Shoes, Outerwear, Accessory }

record WardrobeItem(int Id, string Name, Category Category, string Color, string[] Occasions);

record Outfit(string Occasion, List<WardrobeItem> Pieces);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(WardrobeItem[]))]
[JsonSerializable(typeof(Outfit))]
partial class AppJsonContext : JsonSerializerContext;
