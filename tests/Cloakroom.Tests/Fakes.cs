using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

internal static class Wardrobe
{
    public static Garment Piece(string name, string category, string? color = null, string? pattern = null, string? brand = null,
        string? size = null, string? fit = null, string? formality = null, Guid? owner = null) => new()
    {
        Name = name, Category = category, Color = color, Pattern = pattern, Brand = brand, Size = size, Fit = fit,
        Formality = formality, Status = GarmentStatus.Active, OwnerId = owner ?? Guid.Empty,
    };

    public static WeatherContext Mild => new(18, 10, 0.1, 10, "Mild", true, "Test forecast");
    public static WeatherContext Cold => new(2, -4, 0.1, 10, "Cold", true, "Test forecast");
}

// One in-memory database per test. Owner filters apply exactly as in production; SQL translation is covered by tests/smoke.py.
internal sealed class TestDb : IDisposable
{
    private readonly string name = Guid.NewGuid().ToString();

    public CloakroomDb Open(Guid owner)
    {
        var options = new DbContextOptionsBuilder<CloakroomDb>().UseInMemoryDatabase(name).Options;
        return new CloakroomDb(options) { CurrentOwnerId = owner };
    }

    public void Dispose()
    {
        using var db = Open(Guid.Empty);
        db.Database.EnsureDeleted();
    }
}

internal static class Links
{
    public static LinkBuilder None => new(new HttpContextAccessor());
}

// Weather whose place search finds every typed place at Lisbon, for tests that save trips without looking at the forecast.
internal static class AnyPlace
{
    public static WeatherService Weather(CloakroomDb db, Guid owner) =>
        new(new FakeHttpFactory(new FakeHandler(_ => FakeHandler.Text(
            """{"results":[{"name":"Lisbon","admin1":"Lisbon","country":"Portugal","country_code":"PT","latitude":38.72,"longitude":-9.13,"timezone":"Europe/Lisbon","population":517802,"feature_code":"PPLC"}]}""",
            "application/json"))), db, new CurrentAccount { Id = owner }, Microsoft.Extensions.Logging.Abstractions.NullLogger<WeatherService>.Instance);
}
