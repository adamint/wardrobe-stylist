using System.ComponentModel.DataAnnotations;

namespace Cloakroom;

// A named packing list a person reuses across trips, like "Beach weekend" or "Work travel".
public sealed class PackingList : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(100)] public string Name { get; set; } = "";
    public List<PackingListItem> Items { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    [ConcurrencyCheck] public int Version { get; set; }
}

public sealed class PackingListItem : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public Guid PackingListId { get; set; }
    [MaxLength(200)] public string Label { get; set; } = "";
    public int? Quantity { get; set; }
    // Only added to trips that include this activity. Null means every trip.
    [MaxLength(60)] public string? Activity { get; set; }
    // Set when the item is a wardrobe piece, so applying the list packs that garment.
    public Guid? GarmentId { get; set; }
    public int Order { get; set; }
    [ConcurrencyCheck] public int Version { get; set; }
}

// Idempotent steps that bring an existing database up to the packing list model.
public static class PackingListSchema
{
    public static readonly string[] Steps =
    [
        """
        IF OBJECT_ID(N'[PackingLists]') IS NULL
        BEGIN
            CREATE TABLE [PackingLists] (
                [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_PackingLists] PRIMARY KEY,
                [OwnerId] uniqueidentifier NOT NULL,
                [Name] nvarchar(100) NOT NULL,
                [CreatedAt] datetimeoffset NOT NULL,
                [UpdatedAt] datetimeoffset NOT NULL,
                [Version] int NOT NULL);
            CREATE INDEX [IX_PackingLists_OwnerId_Name] ON [PackingLists] ([OwnerId], [Name]);
        END
        """,
        """
        IF OBJECT_ID(N'[PackingListItems]') IS NULL
        BEGIN
            CREATE TABLE [PackingListItems] (
                [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_PackingListItems] PRIMARY KEY,
                [OwnerId] uniqueidentifier NOT NULL,
                [PackingListId] uniqueidentifier NOT NULL
                    CONSTRAINT [FK_PackingListItems_PackingLists_PackingListId] REFERENCES [PackingLists] ([Id]) ON DELETE CASCADE,
                [Label] nvarchar(200) NOT NULL,
                [Quantity] int NULL,
                [Activity] nvarchar(60) NULL,
                [GarmentId] uniqueidentifier NULL,
                [Order] int NOT NULL,
                [Version] int NOT NULL);
            CREATE INDEX [IX_PackingListItems_PackingListId] ON [PackingListItems] ([PackingListId]);
            CREATE INDEX [IX_PackingListItems_OwnerId] ON [PackingListItems] ([OwnerId]);
        END
        """,
    ];
}
