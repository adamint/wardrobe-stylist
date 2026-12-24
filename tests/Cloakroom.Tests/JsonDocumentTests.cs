using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

public class JsonDocumentTests
{
    // SQL Server's partial JSON updates use strict paths, so changing a property that an older saved document
    // doesn't have yet fails with error 13608. Runs against SQL Server when CLOAKROOM_TEST_SQL is set.
    [Fact]
    public async Task Older_json_documents_missing_a_property_can_still_be_changed()
    {
        var connection = Environment.GetEnvironmentVariable("CLOAKROOM_TEST_SQL");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connection), "Set CLOAKROOM_TEST_SQL to run against SQL Server.");
        var owner = Guid.NewGuid();
        CloakroomDb Open() => new(new DbContextOptionsBuilder<CloakroomDb>().UseSqlServer(connection).Options) { CurrentOwnerId = owner };

        await using (var setup = Open()) await setup.Database.EnsureCreatedAsync();

        var trip = new Trip
        {
            OwnerId = owner,
            Name = "Old trip",
            StartDate = new DateOnly(2027, 1, 1),
            EndDate = new DateOnly(2027, 1, 3),
            Stops = [new TripStop { Place = "Chicago", Days = 3, Latitude = 41.85, Longitude = -87.65 }],
            Entries = [new TripEntry { Kind = "garment", Label = "Coat" }],
        };
        await using (var db = Open())
        {
            db.Trips.Add(trip);
            await db.SaveChangesAsync();
            // Saved before TimeZone and Packed existed.
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                UPDATE [Trips] SET
                    [Stops] = N'[{"Activities":[],"Days":3,"Label":null,"Latitude":41.85,"Longitude":-87.65,"Place":"Chicago"}]',
                    [Entries] = JSON_MODIFY([Entries], '$[0].Packed', NULL)
                WHERE [Id] = {{trip.Id}}
                """);
        }

        await using (var db = Open())
        {
            var t = await db.Trips.SingleAsync(x => x.Id == trip.Id);
            t.Stops[0].TimeZone = "America/Chicago";
            t.Entries[0].Packed = true;
            await db.SaveChangesAsync();
        }

        await using (var db = Open())
        {
            var t = await db.Trips.SingleAsync(x => x.Id == trip.Id);
            Assert.Equal("America/Chicago", t.Stops[0].TimeZone);
            Assert.Equal("Chicago", t.Stops[0].Place);
            Assert.True(t.Entries[0].Packed);
            Assert.Equal("Coat", t.Entries[0].Label);
            db.Trips.Remove(t);
            await db.SaveChangesAsync();
        }
    }
}
