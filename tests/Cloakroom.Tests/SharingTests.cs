using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

public class SharingTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Mum = Guid.NewGuid();

    private static ShareService Service(CloakroomDb db, Guid me) => new(db, new CurrentAccount { Id = me }, Links.None);

    private static JsonElement[] Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web).EnumerateArray().ToArray();

    [Fact]
    public void The_share_picker_lists_each_person_once_and_shows_email_only_when_names_match()
    {
        var people = ShareService.Household([
            ("Mum", "mum@example.com"), ("Mum", "MUM@example.com "), ("mum", "parent-1@example.com"), ("Dad", "dad@example.com"), ("", "gran@example.com"),
        ]);

        Assert.Equal(["Dad", "gran@example.com", "Mum (mum@example.com)", "mum (parent-1@example.com)"], people.Select(p => p.Label));
    }

    [Fact]
    public async Task The_picker_leaves_out_revoked_and_unfinished_accounts()
    {
        using var store = new TestDb();
        using (var db = store.Open(Adam))
        {
            db.Accounts.AddRange(
                new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam", PasswordHash = "x" },
                new Account { Id = Mum, Email = "mum@example.com", DisplayName = "Mum", PasswordHash = "x" },
                new Account { Email = "old@example.com", DisplayName = "Mum", PasswordHash = "x", RevokedAt = DateTimeOffset.UtcNow },
                new Account { Email = "pending@example.com", DisplayName = "Dad" });
            await db.SaveChangesAsync();

            var people = await Service(db, Adam).HouseholdAsync();

            Assert.Equal(["Mum"], people.Select(p => p.Label));
        }
    }

    [Fact]
    public async Task Share_lists_carry_the_item_name_newest_first_and_skip_deleted_items()
    {
        using var store = new TestDb();
        var beach = Guid.NewGuid();
        var trip = Guid.NewGuid();
        var gone = Guid.NewGuid();
        using (var db = store.Open(Adam))
        {
            db.Accounts.AddRange(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" }, new Account { Id = Mum, Email = "mum@example.com", DisplayName = "Mum" });
            db.Outfits.Add(new Outfit { Id = beach, OwnerId = Adam, Name = "Beach weekend" });
            db.Trips.Add(new Trip { Id = trip, OwnerId = Adam, Name = "Lisbon" });
            db.Shares.AddRange(
                new Share { OwnerId = Adam, GranteeId = Mum, ResourceType = "outfit", ResourceId = beach, CreatedAt = DateTimeOffset.UtcNow.AddDays(-2) },
                new Share { OwnerId = Adam, GranteeId = Mum, ResourceType = "trip", ResourceId = trip, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1) },
                new Share { OwnerId = Adam, GranteeId = Mum, ResourceType = "outfit", ResourceId = gone });
            await db.SaveChangesAsync();

            var mine = Json(await Service(db, Adam).MineAsync());
            Assert.Equal(["Lisbon", "Beach weekend"], mine.Select(s => s.GetProperty("name").GetString()));
            Assert.Equal("Mum", mine[0].GetProperty("grantee").GetString());
        }
        using (var db = store.Open(Mum))
        {
            var withMe = Json(await Service(db, Mum).WithMeAsync());
            Assert.Equal(["Lisbon", "Beach weekend"], withMe.Select(s => s.GetProperty("name").GetString()));
            Assert.Equal("Adam", withMe[0].GetProperty("from").GetString());
        }
    }

    [Fact]
    public async Task A_shared_trip_checklist_copies_into_the_grantees_own_list_without_the_owners_clothes()
    {
        using var store = new TestDb();
        var trip = Guid.NewGuid();
        using (var db = store.Open(Adam))
        {
            db.Trips.Add(new Trip { Id = trip, OwnerId = Adam, Name = "Lisbon", Entries = [
                new TripEntry { Kind = "garment", Label = "Adam's linen shirt", GarmentId = Guid.NewGuid() },
                new TripEntry { Kind = "checklist", Label = "Sunscreen" },
                new TripEntry { Kind = "checklist", Label = "Socks ×5" },
                new TripEntry { Kind = "missing", Label = "Swim shorts" },
            ] });
            await db.SaveChangesAsync();
        }
        using (var db = store.Open(Mum))
        {
            var denied = await Assert.ThrowsAsync<ServiceException>(() => Service(db, Mum).CopySharedTripAsync(trip, null));
            Assert.Equal(404, denied.Status);
        }
        using (var db = store.Open(Adam))
        {
            db.Shares.Add(new Share { OwnerId = Adam, GranteeId = Mum, ResourceType = "trip", ResourceId = trip });
            await db.SaveChangesAsync();
        }
        using (var db = store.Open(Mum))
        {
            await Service(db, Mum).CopySharedTripAsync(trip, " Summer trips ");

            var list = await db.Set<PackingList>().Include(l => l.Items).SingleAsync();
            Assert.Equal((Mum, "Summer trips"), (list.OwnerId, list.Name));
            Assert.Equal([("Sunscreen", (int?)null), ("Socks", 5)], list.Items.OrderBy(i => i.Order).Select(i => (i.Label, i.Quantity)));
            Assert.All(list.Items, i => Assert.Null(i.GarmentId));
        }
        using (var db = store.Open(Adam))
        {
            Assert.Empty(await db.Set<PackingList>().ToListAsync());
        }
    }
}
