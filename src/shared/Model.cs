using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom;

public interface IOwned
{
    Guid OwnerId { get; set; }
}

// Names of the query filters on garments and media, for IgnoreQueryFilters([...]).
public static class QueryFilters
{
    public const string Owner = "owner";
    public const string Deleted = "deleted";
}

public enum GarmentStatus { Draft, Active, Archived }
public enum RevisionStatus { Pending, Ready, Approved, Discarded, Superseded, Failed }
public enum JobStatus { Queued, Running, Succeeded, Failed }

public sealed class Account
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    [MaxLength(256)] public required string Email { get; set; }
    [MaxLength(100)] public required string DisplayName { get; set; }
    [MaxLength(400)] public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
    [MaxLength(120)] public string? City { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    [MaxLength(64)] public string? TimeZone { get; set; }
    public int LastSeenRelease { get; set; }
    public int SecurityStamp { get; set; }
}

public sealed class Invite
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    [MaxLength(128)] public required string CodeHash { get; set; }
    [MaxLength(256)] public required string Email { get; set; }
    [MaxLength(100)] public string? DisplayName { get; set; }
    public Guid? CreatedById { get; set; }
    public bool GrantsAdmin { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public Guid? AcceptedById { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class Garment : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(200)] public string Name { get; set; } = "";
    [MaxLength(40)] public string Category { get; set; } = "unknown";
    [MaxLength(60)] public string? Color { get; set; }
    [MaxLength(60)] public string? Pattern { get; set; }
    [MaxLength(40)] public string? Formality { get; set; }
    public List<string> Seasons { get; set; } = [];
    public List<string> Occasions { get; set; } = [];
    [MaxLength(100)] public string? Brand { get; set; }
    [MaxLength(100)] public string? Fabric { get; set; }
    [MaxLength(40)] public string? Size { get; set; }
    // How the piece fits: "good", "small" or "large". A good fit makes its size verified evidence for the sizing engine.
    [MaxLength(20)] public string? Fit { get; set; }
    [MaxLength(500)] public string? FitNotes { get; set; }
    // The garment's own flat measurements for the size owned, as on the shop's size chart (see GarmentMeasures).
    public List<GarmentMeasurement> Measurements { get; set; } = [];
    [MaxLength(100)] public string? StyleCode { get; set; }
    [MaxLength(2000)] public string? Notes { get; set; }
    public GarmentStatus Status { get; set; } = GarmentStatus.Draft;

    // Labels the person has confirmed. Reprocessing only suggests changes to these; everything else is filled in.
    public List<string> ConfirmedFields { get; set; } = [];
    public List<LabelSuggestion> Suggestions { get; set; } = [];
    // Labels filled in automatically from a listing, receipt or the photo, with what they replaced, so each can be undone.
    public List<AutoFill> AutoFilled { get; set; } = [];
    // No catalog photo could be made (no image model, over the month's allowance): the next redo should make one.
    public bool CatalogNeeded { get; set; }

    public Guid? OriginalAssetId { get; set; }
    public Guid? DisplayAssetId { get; set; }
    public Guid? ThumbnailAssetId { get; set; }
    public Guid? ApprovedRevisionId { get; set; }
    public bool UseOriginal { get; set; }
    [MaxLength(40)] public string Presentation { get; set; } = "flat";

    // "photo" shows the person's own photo (or its approved catalog edit); "listing" shows ListingAssetId, a shop photo.
    [MaxLength(20)] public string ImageSource { get; set; } = "photo";
    // none, searching, found, question or not-found. Stops lookups from repeating when nothing has changed.
    [MaxLength(20)] public string ListingStatus { get; set; } = "none";
    [MaxLength(500)] public string? ListingNote { get; set; }
    public Guid? ListingAssetId { get; set; }
    // Brand, name and color as they were at the last web search, so the paid search never repeats for the same garment.
    [MaxLength(64)] public string? WebSearchKey { get; set; }

    [MaxLength(30)] public string MatchStatus { get; set; } = "unchecked";
    [MaxLength(500)] public string? MatchReason { get; set; }
    [MaxLength(1000)] public string? RetailerUrl { get; set; }
    [MaxLength(300)] public string? RetailerTitle { get; set; }
    [MaxLength(500)] public string? PendingQuestion { get; set; }
    public List<string> PendingOptions { get; set; } = [];
    // What the person said when adding the piece, kept as hints for labeling.
    [MaxLength(1000)] public string? IntakeDetails { get; set; }
    // "answered" or "dismissed" once the "What size is it?" question is settled, so it isn't asked again.
    [MaxLength(20)] public string? SizeQuestion { get; set; }

    [MaxLength(64)] public string? ContentHash { get; set; }
    public Guid? PossibleDuplicateOfId { get; set; }

    public int WearCount { get; set; }
    public DateTimeOffset? LastWornAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    [ConcurrencyCheck] public int Version { get; set; }

    // Recently deleted: set when the person deletes the piece. It stays restorable for RecentlyDeleted.RetentionDays.
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public sealed class LabelSuggestion
{
    [MaxLength(40)] public string Field { get; set; } = "";
    [MaxLength(200)] public string Value { get; set; } = "";
    [MaxLength(40)] public string Source { get; set; } = "";
    public double Confidence { get; set; }
}

public sealed class AutoFill
{
    [MaxLength(40)] public string Field { get; set; } = "";
    [MaxLength(200)] public string Value { get; set; } = "";
    // What the field held before, as JSON-free text; lists are comma-joined. Null when it was empty.
    [MaxLength(500)] public string? Previous { get; set; }
    [MaxLength(40)] public string Source { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class MediaAsset : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public Guid? GarmentId { get; set; }
    [MaxLength(30)] public required string Kind { get; set; }
    [MaxLength(300)] public required string BlobName { get; set; }
    [MaxLength(100)] public required string ContentType { get; set; }
    public long Size { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    [MaxLength(64)] public string? Sha256 { get; set; }
    [MaxLength(64)] public string? View { get; set; }
    // Where a shop photo was downloaded from.
    [MaxLength(1000)] public string? SourceUrl { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    // Recently deleted: only portraits are deleted this way. A deleted garment's photos stay as they are and hide with it.
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public sealed class PhotoRevision : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public Guid GarmentId { get; set; }
    public int Number { get; set; }
    [MaxLength(1000)] public string Instruction { get; set; } = "";
    [MaxLength(40)] public string Presentation { get; set; } = "flat";
    public RevisionStatus Status { get; set; } = RevisionStatus.Pending;
    public Guid? AssetId { get; set; }
    public Guid? JobId { get; set; }
    [MaxLength(500)] public string? Error { get; set; }
    [MaxLength(500)] public string? Notes { get; set; }
    // How the photo was made: CatalogMethod.Generated, Shop or Cleanup. Null for versions made before this was recorded.
    [MaxLength(20)] public string? Method { get; set; }
    // The shop photo this version cuts out, when it was made because that photo became the piece's picture.
    public Guid? SourceAssetId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DecidedAt { get; set; }
}

public sealed class Job : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(30)] public required string Kind { get; set; }
    public Guid? GarmentId { get; set; }
    public Guid? RevisionId { get; set; }
    public Guid? VisualizationId { get; set; }
    [MaxLength(100)] public required string RequestId { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public int Attempts { get; set; }
    [MaxLength(500)] public string? Error { get; set; }
    // What the worker is doing right now, for a progress bar: a short stage and a percent.
    [MaxLength(60)] public string? Stage { get; set; }
    public int? Progress { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    // Sent to the background queue: work nobody is waiting on, like catalog backfills.
    public bool Background { get; set; }
}

public sealed class Evidence : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public Guid GarmentId { get; set; }
    [MaxLength(30)] public required string Kind { get; set; }
    [MaxLength(1000)] public string? Url { get; set; }
    [MaxLength(300)] public string? Title { get; set; }
    [MaxLength(100)] public string? Retailer { get; set; }
    [MaxLength(100)] public string? Sku { get; set; }
    [MaxLength(60)] public string? Color { get; set; }
    [MaxLength(40)] public string? Size { get; set; }
    public DateOnly? OrderDate { get; set; }
    public Guid? AssetId { get; set; }
    [MaxLength(1000)] public string? Notes { get; set; }
    [MaxLength(1000)] public string? ImageUrl { get; set; }
    [MaxLength(40)] public string? Price { get; set; }
    [MaxLength(30)] public string Status { get; set; } = "candidate";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Outfit : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(200)] public string Name { get; set; } = "";
    [MaxLength(60)] public string? Occasion { get; set; }
    public bool Favorite { get; set; }
    [MaxLength(30)] public string Source { get; set; } = "manual";
    public List<OutfitSlot> Items { get; set; } = [];
    [MaxLength(1000)] public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    [ConcurrencyCheck] public int Version { get; set; }
}

public sealed class OutfitSlot
{
    public Guid GarmentId { get; set; }
    [MaxLength(30)] public string Slot { get; set; } = "";
    public bool Locked { get; set; }
    public int Order { get; set; }
}

public sealed class WearEvent : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public Guid? OutfitId { get; set; }
    [MaxLength(200)] public string OutfitName { get; set; } = "";
    public DateOnly Date { get; set; }
    public List<WornItem> Items { get; set; } = [];
    public int? Rating { get; set; }
    [MaxLength(1000)] public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class WornItem
{
    public Guid? GarmentId { get; set; }
    [MaxLength(200)] public string Name { get; set; } = "";
    [MaxLength(30)] public string Slot { get; set; } = "";
}

public sealed class DismissedSuggestion : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(400)] public required string Key { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Trip : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(200)] public string Name { get; set; } = "";
    [MaxLength(200)] public string Destination { get; set; } = "";
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public List<string> Activities { get; set; } = [];
    [MaxLength(100)] public string? DressCode { get; set; }
    [MaxLength(40)] public string? Walking { get; set; }
    [MaxLength(40)] public string? Luggage { get; set; }
    // Null until the person answers, so an explicit "no" isn't asked again.
    public bool? Laundry { get; set; }
    [MaxLength(500)] public string? WeatherSummary { get; set; }
    // Set by the client so a retried create returns the same trip.
    [MaxLength(100)] public string? RequestId { get; set; }
    public List<TripStop> Stops { get; set; } = [];
    public List<TripDay> Days { get; set; } = [];
    public List<TripEntry> Entries { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    [ConcurrencyCheck] public int Version { get; set; }
}

// One place on the trip, in order. Days at each stop add up to the trip's length.
public sealed class TripStop
{
    [MaxLength(200)] public string Place { get; set; } = "";
    public int Days { get; set; } = 1;
    public List<string> Activities { get; set; } = [];
    [MaxLength(200)] public string? Label { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    // IANA zone from the geocoder, e.g. "Asia/Tokyo". Null on stops looked up before it was stored.
    [MaxLength(64)] public string? TimeZone { get; set; }
}

public sealed class TripDay
{
    public int Day { get; set; }
    public DateOnly Date { get; set; }
    [MaxLength(200)] public string Place { get; set; } = "";
    [MaxLength(300)] public string Summary { get; set; } = "";
    public bool IsForecast { get; set; }
    public double? High { get; set; }
    public double? Low { get; set; }
    public double? PrecipChance { get; set; }
}

public sealed class TripEntry
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    [MaxLength(30)] public string Kind { get; set; } = "garment";
    [MaxLength(200)] public string Label { get; set; } = "";
    public Guid? GarmentId { get; set; }
    public int? Day { get; set; }
    [MaxLength(200)] public string? Event { get; set; }
    [MaxLength(300)] public string? Reason { get; set; }
    public bool Pinned { get; set; }
    public bool Manual { get; set; }
    public bool Packed { get; set; }
}

public sealed class GapDecision : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(200)] public required string Key { get; set; }
    [MaxLength(30)] public required string Decision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class StyleProfile : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public List<string> LikedColors { get; set; } = [];
    public List<string> AvoidedColors { get; set; } = [];
    public List<string> Palette { get; set; } = [];
    [MaxLength(500)] public string? PaletteNotes { get; set; }
    public List<string> Notes { get; set; } = [];
    // AI labeling, stylist replies and previews are on unless the person turns them off. No profile yet means on.
    public bool AiOptOut { get; set; }
    public bool AutoCheckReceipts { get; set; }
    public List<Measurement> Measurements { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Measurement
{
    [MaxLength(40)] public string Name { get; set; } = "";
    [MaxLength(60)] public string Value { get; set; } = "";
}

public sealed class GarmentMeasurement
{
    [MaxLength(40)] public string Name { get; set; } = "";
    [MaxLength(60)] public string Value { get; set; } = "";
    // "listing" when read from the shop's size chart; null when the person entered it.
    [MaxLength(20)] public string? Source { get; set; }
}

// A size someone knows fits (or doesn't), without a garment in the wardrobe to back it.
public sealed class SizeEntry : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(40)] public string Category { get; set; } = "";
    [MaxLength(100)] public string? Brand { get; set; }
    [MaxLength(40)] public string Size { get; set; } = "";
    [MaxLength(20)] public string Fit { get; set; } = "good";
    [MaxLength(500)] public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

// A preview of selected pieces with a portrait the person uploaded. Kept apart from garment photography.
public sealed class Visualization : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public Guid PortraitAssetId { get; set; }
    public List<Guid> GarmentIds { get; set; } = [];
    [MaxLength(20)] public string Mode { get; set; } = "board";
    // The angle the preview shows the person from (PortraitViews.Angles). Null on previews made before angles existed.
    [MaxLength(20)] public string? View { get; set; }
    [MaxLength(20)] public string Status { get; set; } = "queued";
    public Guid? ResultAssetId { get; set; }
    [MaxLength(100)] public required string RequestId { get; set; }
    [MaxLength(500)] public string? Notes { get; set; }
    // What the person said was off about an earlier try-on, when this one draws it again.
    [MaxLength(300)] public string? Fix { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Conversation : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(200)] public string Title { get; set; } = "New conversation";
    public List<Guid> ContextGarmentIds { get; set; } = [];
    public List<ChatMessage> Messages { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ChatMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    [MaxLength(20)] public string Role { get; set; } = "user";
    public string Text { get; set; } = "";
    // Serialized structured results (garment cards, looks, comparisons, packing lists).
    public string? Cards { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Share : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    [MaxLength(20)] public required string ResourceType { get; set; }
    public Guid ResourceId { get; set; }
    public Guid GranteeId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class OAuthClient
{
    [Key, MaxLength(64)] public required string ClientId { get; set; }
    [MaxLength(200)] public string Name { get; set; } = "";
    public List<string> RedirectUris { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class OAuthCode
{
    [Key, MaxLength(128)] public required string CodeHash { get; set; }
    [MaxLength(64)] public required string ClientId { get; set; }
    public Guid AccountId { get; set; }
    [MaxLength(1000)] public required string RedirectUri { get; set; }
    [MaxLength(200)] public required string CodeChallenge { get; set; }
    [MaxLength(200)] public string Scope { get; set; } = "";
    [MaxLength(500)] public string? Resource { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public bool Used { get; set; }
}

public sealed class AccessToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    [MaxLength(128)] public required string TokenHash { get; set; }
    public Guid AccountId { get; set; }
    [MaxLength(20)] public required string Kind { get; set; }
    [MaxLength(64)] public string? ClientId { get; set; }
    [MaxLength(100)] public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

// A one-time link to choose a new password. Only a hash of the link's secret is kept.
public sealed class PasswordReset
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    [MaxLength(128)] public required string TokenHash { get; set; }
    public Guid AccountId { get; set; }
    // The admin who made the link, or null when the person asked for it by email.
    public Guid? CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

// A receipt someone added to a garment: a file or pasted text, read in the background. Records what was read and found.
public sealed class ReceiptUpload : IOwned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public Guid GarmentId { get; set; }
    public Guid? JobId { get; set; }
    // "file" or "text".
    [MaxLength(20)] public string Source { get; set; } = "file";
    // "queued", "running", "done" or "failed".
    [MaxLength(20)] public string Status { get; set; } = "queued";
    public int Found { get; set; }
    [MaxLength(500)] public string? Summary { get; set; }
    // The file or text waiting to be read. Deleted as soon as it's been read.
    [MaxLength(300)] public string? UploadBlob { get; set; }
    [MaxLength(200)] public string? FileName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}

// Counters for paid outside services, one row per service and calendar month (for example "webiq:2026-12"). Not owned by an account.
public sealed class ApiUsage
{
    [Key, MaxLength(60)] public string Key { get; set; } = "";
    // Two workers counting at once conflict instead of both writing the same next number.
    [ConcurrencyCheck] public int Count { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class CloakroomDb(DbContextOptions<CloakroomDb> options) : DbContext(options), IDataProtectionKeyContext
{
    // Every owned set is filtered to the signed-in account. Unscoped access requires IgnoreQueryFilters,
    // which only the worker and share checks use.
    public Guid CurrentOwnerId { get; set; }

    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<Garment> Garments => Set<Garment>();
    public DbSet<MediaAsset> Media => Set<MediaAsset>();
    public DbSet<PhotoRevision> Revisions => Set<PhotoRevision>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Evidence> Evidence => Set<Evidence>();
    public DbSet<Outfit> Outfits => Set<Outfit>();
    public DbSet<WearEvent> WearEvents => Set<WearEvent>();
    public DbSet<DismissedSuggestion> Dismissed => Set<DismissedSuggestion>();
    public DbSet<Trip> Trips => Set<Trip>();
    public DbSet<PackingList> PackingLists => Set<PackingList>();
    public DbSet<PackingListItem> PackingListItems => Set<PackingListItem>();
    public DbSet<GapDecision> GapDecisions => Set<GapDecision>();
    public DbSet<StyleProfile> StyleProfiles => Set<StyleProfile>();
    public DbSet<SizeEntry> SizeEntries => Set<SizeEntry>();
    public DbSet<Visualization> Visualizations => Set<Visualization>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Share> Shares => Set<Share>();
    public DbSet<OAuthClient> OAuthClients => Set<OAuthClient>();
    public DbSet<OAuthCode> OAuthCodes => Set<OAuthCode>();
    public DbSet<AccessToken> AccessTokens => Set<AccessToken>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<ApiUsage> ApiUsage => Set<ApiUsage>();
    public DbSet<PasswordReset> PasswordResets => Set<PasswordReset>();
    public DbSet<ReminderSettings> ReminderSettings => Set<ReminderSettings>();
    public DbSet<ReminderSend> ReminderSends => Set<ReminderSend>();
    public DbSet<ReminderState> ReminderStates => Set<ReminderState>();
    public DbSet<ReceiptUpload> ReceiptUploads => Set<ReceiptUpload>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Account>().HasIndex(a => a.Email).IsUnique();
        b.Entity<Invite>().HasIndex(i => i.CodeHash).IsUnique();
        // Accepting an invite only succeeds while it's still unaccepted, so two signups racing on one code can't both win.
        b.Entity<Invite>().Property(i => i.AcceptedAt).IsConcurrencyToken();
        b.Entity<AccessToken>().HasIndex(t => t.TokenHash).IsUnique();
        b.Entity<PasswordReset>(e =>
        {
            e.HasIndex(r => r.TokenHash).IsUnique();
            e.HasIndex(r => r.AccountId);
            // Using a link only succeeds while it's still unused, so two resets racing on one link can't both win.
            e.Property(r => r.UsedAt).IsConcurrencyToken();
        });

        b.Entity<Garment>(e =>
        {
            e.HasIndex(g => new { g.OwnerId, g.Status });
            e.HasIndex(g => new { g.OwnerId, g.ContentHash });
            e.OwnsMany(g => g.Suggestions, o => o.ToJson());
            e.OwnsMany(g => g.AutoFilled, o => o.ToJson());
            e.OwnsMany(g => g.Measurements, o => o.ToJson());
            e.Property(g => g.ImageSource).HasDefaultValue("photo");
            e.Property(g => g.ListingStatus).HasDefaultValue("none");
        });
        b.Entity<MediaAsset>().HasIndex(m => new { m.OwnerId, m.GarmentId });
        b.Entity<PhotoRevision>().HasIndex(r => new { r.GarmentId, r.Number }).IsUnique();
        // Every status change is conditional on the status it was read with. A version discarded while the worker
        // rendered it can't then be published as ready, and a publication can't overwrite a discard.
        b.Entity<PhotoRevision>().Property(r => r.Status).IsConcurrencyToken();
        b.Entity<Job>().HasIndex(j => new { j.OwnerId, j.RequestId }).IsUnique();
        b.Entity<Evidence>().HasIndex(e => e.GarmentId);
        b.Entity<Outfit>().OwnsMany(o => o.Items, o => o.ToJson());
        b.Entity<WearEvent>(e =>
        {
            e.HasIndex(w => new { w.OwnerId, w.Date });
            e.OwnsMany(w => w.Items, o => o.ToJson());
        });
        b.Entity<DismissedSuggestion>().HasIndex(d => new { d.OwnerId, d.Key }).IsUnique();
        b.Entity<Trip>(e =>
        {
            e.OwnsMany(t => t.Entries, o => o.ToJson());
            e.OwnsMany(t => t.Stops, o => o.ToJson());
            e.OwnsMany(t => t.Days, o => o.ToJson());
            e.HasIndex(t => new { t.OwnerId, t.RequestId }).IsUnique().HasFilter("[RequestId] IS NOT NULL");
        });
        b.Entity<GapDecision>().HasIndex(d => new { d.OwnerId, d.Key }).IsUnique();
        b.Entity<StyleProfile>(e =>
        {
            e.HasIndex(p => p.OwnerId).IsUnique();
            e.OwnsMany(p => p.Measurements, o => o.ToJson());
        });
        b.Entity<SizeEntry>().HasIndex(x => new { x.OwnerId, x.Category });
        b.Entity<Visualization>().HasIndex(x => new { x.OwnerId, x.RequestId }).IsUnique();
        b.Entity<Conversation>().OwnsMany(c => c.Messages, o => o.ToJson());
        b.Entity<Share>().HasIndex(s => new { s.GranteeId, s.ResourceType });

        // Recently deleted: garments and portraits are hidden by a second, separately named filter, so reading past the
        // owner filter (shares) still never sees a deleted piece. Only RecentlyDeleted ignores QueryFilters.Deleted.
        b.Entity<Garment>().HasQueryFilter(QueryFilters.Owner, x => x.OwnerId == CurrentOwnerId).HasQueryFilter(QueryFilters.Deleted, x => x.DeletedAt == null);
        b.Entity<MediaAsset>().HasQueryFilter(QueryFilters.Owner, x => x.OwnerId == CurrentOwnerId).HasQueryFilter(QueryFilters.Deleted, x => x.DeletedAt == null);
        b.Entity<PhotoRevision>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<Job>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<Evidence>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<Outfit>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<WearEvent>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<DismissedSuggestion>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<Trip>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<PackingList>(e =>
        {
            e.HasIndex(l => new { l.OwnerId, l.Name });
            e.HasMany(l => l.Items).WithOne().HasForeignKey(i => i.PackingListId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        });
        b.Entity<PackingListItem>(e =>
        {
            e.HasIndex(i => i.OwnerId);
            e.HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        });
        b.Entity<GapDecision>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<StyleProfile>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<SizeEntry>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<Visualization>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<Conversation>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        b.Entity<Share>().HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        ReminderModel.Configure(b);
        b.Entity<ReceiptUpload>(e =>
        {
            e.HasIndex(s => new { s.OwnerId, s.GarmentId });
            e.HasQueryFilter(x => x.OwnerId == CurrentOwnerId);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RewriteChangedJsonDocuments();
        StampOwnership();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RewriteChangedJsonDocuments();
        StampOwnership();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // SQL Server updates a changed item inside a JSON column with a strict path, which fails (error 13608) when the
    // saved document predates the property. Swapping in copies of the items makes EF write the whole document instead.
    private void RewriteChangedJsonDocuments()
    {
        ChangeTracker.DetectChanges();
        foreach (var entry in ChangeTracker.Entries().Where(e => !e.Metadata.IsOwned() && e.State is EntityState.Modified or EntityState.Unchanged).ToList())
        {
            foreach (var navigation in entry.Collections.Where(n => n.Metadata.TargetEntityType.IsMappedToJson()))
            {
                if (navigation.CurrentValue is not System.Collections.IList items || items.Count == 0) continue;
                if (!items.Cast<object>().Any(item => Entry(item).State == EntityState.Modified)) continue;
                var copies = (System.Collections.IList)Activator.CreateInstance(items.GetType())!;
                foreach (var item in items)
                    copies.Add(System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(item, item.GetType()), item.GetType()));
                navigation.CurrentValue = copies;
            }
        }
    }

    // New owned rows default to the current account, and nothing can be written into another account.
    private void StampOwnership()
    {
        foreach (var entry in ChangeTracker.Entries<IOwned>())
        {
            if (entry.State == EntityState.Added && entry.Entity.OwnerId == Guid.Empty)
            {
                entry.Entity.OwnerId = CurrentOwnerId;
            }

            if (entry.State is EntityState.Added or EntityState.Modified
                && CurrentOwnerId != Guid.Empty
                && entry.Entity.OwnerId != CurrentOwnerId)
            {
                throw new InvalidOperationException("Cross-account write rejected.");
            }

            if (entry.State == EntityState.Modified && entry.Properties.Any(p => p.Metadata.Name == "Version"))
            {
                entry.Property("Version").CurrentValue = (int)entry.Property("Version").OriginalValue! + 1;
            }
        }
    }
}

public sealed record JobMessage(Guid JobId, Guid OwnerId);

public static class Blobs
{
    public const string Container = "media";
    public const string JobQueue = "jobs";
    // Catalog backfills and recoveries go here, so a try-on or anything else someone is waiting on never sits behind them.
    public const string BackgroundQueue = "jobs-background";
}

public static class Slots
{
    public static readonly string[] Core = ["top", "bottom", "shoes"];
    public static readonly string[] All = ["top", "layer", "bottom", "dress", "suit", "outerwear", "shoes", "accessory", "bag", "swim"];

    // Longer names first so "running shoes" wins over "shoes" when reading free text.
    public static readonly string[] KnownCategories =
    [
        "long sleeve shirt", "running shirt", "running shorts", "running tights", "running jacket", "running shoes",
        "bike jersey", "bike shorts", "hiking boots", "athletic shorts", "athletic top", "rain jacket", "suit jacket", "suit pants",
        "t-shirt", "tee", "shirt", "polo", "blouse", "jersey", "top",
        "sweater", "knitwear", "fleece", "hoodie", "sweatshirt", "cardigan",
        "trousers", "slacks", "pants", "chinos", "jeans", "shorts", "skirt", "sweatpants", "joggers", "leggings", "tights",
        "dress", "jumpsuit", "suit", "swimsuit", "swimwear",
        "jacket", "coat", "blazer", "vest", "parka",
        "sneakers", "boots", "loafers", "heels", "sandals", "shoes",
        "bag", "belt", "tie", "bow tie", "pocket square", "scarf", "hat", "cap", "beanie", "gloves", "watch", "watch band", "sunglasses", "glasses",
        "necklace", "bracelet", "earrings", "ring", "cufflinks", "jewelry", "socks",
    ];

    private static readonly System.Text.RegularExpressions.Regex KnownWord = new(
        $@"\b(?:{string.Join("|", KnownCategories.Select(System.Text.RegularExpressions.Regex.Escape))})s?\b",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Free-text categories like "hiking pants" or "shirt dress" take the slot of their last known garment word,
    // since English puts the noun last.
    public static string ForCategory(string category)
    {
        var c = (category ?? "").Trim().ToLowerInvariant();
        if (Exact(c) is { } slot) return slot;
        var last = KnownWord.Matches(c).LastOrDefault();
        return last is null ? "accessory" : Exact(last.Value) ?? Exact(last.Value.TrimEnd('s')) ?? "accessory";
    }

    private static string? Exact(string category) => category switch
    {
        "shirt" or "long sleeve shirt" or "t-shirt" or "tee" or "polo" or "blouse" or "top" or "jersey" or "bike jersey"
            or "running shirt" or "athletic top" => "top",
        "sweater" or "knitwear" or "fleece" or "hoodie" or "sweatshirt" or "cardigan" => "layer",
        "pants" or "trousers" or "trouser" or "slacks" or "chinos" or "jeans" or "shorts" or "skirt" or "sweatpants" or "joggers" or "leggings" or "tights"
            or "athletic shorts" or "running shorts" or "running tights" or "bike shorts" or "suit pants" or "bottom" => "bottom",
        "dress" or "jumpsuit" => "dress",
        // A suit is one piece in the wardrobe: it covers the pants and the jacket.
        "suit" => "suit",
        "swimwear" or "swimsuit" => "swim",
        "jacket" or "coat" or "blazer" or "vest" or "parka" or "rain jacket" or "running jacket" or "suit jacket" or "outerwear" => "outerwear",
        "shoes" or "shoe" or "sneakers" or "sneaker" or "boots" or "loafers" or "heels" or "sandals" or "running shoes" or "hiking boots" => "shoes",
        "bag" => "bag",
        "belt" or "tie" or "bow tie" or "pocket square" or "scarf" or "hat" or "cap" or "beanie" or "gloves" or "watch" or "watch band" or "sunglasses"
            or "glasses" or "necklace" or "bracelet" or "earrings" or "ring" or "cufflinks" or "jewelry" or "socks" or "accessory" => "accessory",
        _ => null,
    };
}

// Category names are stored lower case and in American English. A couple of common singular forms are folded in, so
// "tee" and "sneaker" file the same way as "t-shirt" and "sneakers". Mirrors normalizeCategory in js/slots.js.
public static class Categories
{
    private static readonly Dictionary<string, string> Exact = new() { ["tee"] = "t-shirt", ["sneaker"] = "sneakers" };

    public static string Normalize(string? category)
    {
        var c = (category ?? "").Trim().ToLowerInvariant();
        return Exact.TryGetValue(c, out var exact) ? exact : c;
    }

    public static bool Same(string? a, string? b) => Normalize(a) == Normalize(b);

    // Other words for the specific accessory categories.
    private static readonly Dictionary<string, string> AccessoryAliases = new()
    {
        ["eyeglasses"] = "glasses", ["spectacles"] = "glasses", ["reading glasses"] = "glasses", ["shades"] = "sunglasses",
        ["necktie"] = "tie", ["mittens"] = "gloves", ["glove"] = "gloves", ["toque"] = "beanie", ["fedora"] = "hat",
        ["panama"] = "hat", ["baseball cap"] = "cap", ["trucker"] = "cap", ["snapback"] = "cap", ["scarves"] = "scarf",
        ["earring"] = "earrings", ["cufflink"] = "cufflinks", ["pendant"] = "necklace", ["chain"] = "necklace", ["locket"] = "necklace", ["choker"] = "necklace",
        ["signet"] = "ring", ["wedding band"] = "ring", ["engagement ring"] = "ring", ["studs"] = "earrings", ["hoops"] = "earrings",
        ["watchband"] = "watch band", ["watch strap"] = "watch band", ["watch bracelet"] = "watch band", ["nato strap"] = "watch band",
        ["sport loop"] = "watch band", ["sport band"] = "watch band", ["solo loop"] = "watch band", ["milanese loop"] = "watch band",
        ["bangle"] = "bracelet", ["sock"] = "socks", ["backpack"] = "bag", ["tote"] = "bag", ["purse"] = "bag", ["handbag"] = "bag",
    };

    private static readonly System.Text.RegularExpressions.Regex AccessoryWord = new(
        $@"\b(?:{string.Join("|", Slots.KnownCategories.Where(k => Slots.ForCategory(k) is "accessory" or "bag").Concat(AccessoryAliases.Keys)
            .OrderByDescending(k => k.Length).Select(System.Text.RegularExpressions.Regex.Escape))})s?\b",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // "Leather band for Apple Watch" ends on "watch" but is a band.
    public static readonly System.Text.RegularExpressions.Regex BandForWatch = new(
        @"\b(?:band|strap|loop|bracelet)s?\b.*\bfor\b.*\bwatch",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // The specific accessory a name or note describes, like "tie" for "Navy grenadine tie" or "sunglasses" for
    // "Ray-Ban shades", or null when nothing says. The last accessory word wins: a "watch strap belt" is a belt.
    public static string? SpecificAccessory(params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (BandForWatch.IsMatch(text ?? "")) return "watch band";
            var last = AccessoryWord.Matches((text ?? "").ToLowerInvariant()).LastOrDefault()?.Value;
            if (last is null) continue;
            foreach (var word in new[] { last, last.TrimEnd('s') })
            {
                if (AccessoryAliases.TryGetValue(word, out var alias)) return alias;
                if (word != "accessory" && Slots.KnownCategories.Contains(word) && Slots.ForCategory(word) is "accessory" or "bag") return word;
            }
        }
        return null;
    }
}
