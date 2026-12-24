using System.Text.Encodings.Web;
using System.Threading.Channels;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public static class PasswordRules
{
    public const int MinLength = 10;

    public static string? Check(string? password) =>
        (password ?? "").Length < MinLength ? $"Use a password with at least {MinLength} characters." : null;
}

// Reset links come two ways. The household admin can always make one and send it however they like, and when an
// email sender is set up, people can ask for one themselves from the sign-in page.
public sealed class PasswordResetService(CloakroomDb db, Func<CloakroomDb, Guid, Task> revokeTokens)
{
    public static readonly TimeSpan EmailLifetime = TimeSpan.FromHours(1);
    // Admin links go by text or chat and may sit unread for a while, so they last a day.
    public static readonly TimeSpan AdminLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan EmailCooldown = TimeSpan.FromMinutes(5);
    public const int MaxEmailsPerDay = 5;

    private static readonly PasswordHasher<Account> Hasher = new();

    public PasswordResetService(CloakroomDb db) : this(db, Auth.RevokeTokensAsync) { }

    public async Task<string> AdminLinkAsync(CurrentAccount current, Guid accountId)
    {
        if (!current.IsAdmin) throw new ServiceException("Only the household admin can make reset links.", 403);
        if (accountId == current.Id) throw new ServiceException("Change your own password in Settings.");
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId)
            ?? throw new ServiceException("That account couldn't be found.", 404);
        if (account.RevokedAt is not null) throw new ServiceException("Restore their access before making a reset link.");
        var (reset, token) = NewLink(account, current.Id, AdminLifetime);
        // A new link replaces any the account already has, so only the latest one works.
        await InTransactionAsync(async () =>
        {
            await RevokeOpenLinksAsync(account.Id, reset.CreatedAt, except: null);
            await db.SaveChangesAsync();
        });
        return token;
    }

    // Returns whether an email went out. Nothing here reaches the person who asked, so unknown addresses,
    // revoked accounts and the cooldown all look the same from outside.
    public async Task<bool> EmailLinkAsync(string email, string baseUrl, IResetMailer mailer, CancellationToken ct = default)
    {
        var address = email.Trim().ToLowerInvariant();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Email == address && a.RevokedAt == null, ct);
        if (account is null) return false;

        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-1);
        var recent = await db.PasswordResets.Where(r => r.AccountId == account.Id && r.CreatedById == null && r.CreatedAt > since)
            .Select(r => r.CreatedAt).ToListAsync(ct);
        if (recent.Count >= MaxEmailsPerDay || recent.Any(c => c > now - EmailCooldown)) return false;

        var (reset, token) = NewLink(account, null, EmailLifetime);
        await db.SaveChangesAsync(ct);
        try
        {
            await mailer.SendAsync(account.Email, account.DisplayName, LinkBuilder.ResetAt(baseUrl, token), EmailLifetime, ct);
        }
        catch (Exception sendError)
        {
            // Nothing went out, so this attempt doesn't count towards the cooldown and older links keep working.
            db.PasswordResets.Remove(reset);
            try { await db.SaveChangesAsync(CancellationToken.None); }
            catch (Exception cleanupError) { throw new AggregateException(sendError, cleanupError); }
            throw;
        }

        // Only once the email is on its way does the new link replace the older ones.
        await RevokeOpenLinksAsync(account.Id, DateTimeOffset.UtcNow, except: reset.Id, ct);
        await db.SaveChangesAsync(ct);
        return true;
    }

    // The account a working link is for, so the reset page can tell password managers which login the new password belongs to.
    // Whoever holds the link can already take the account over, so showing them its email gives nothing away.
    public async Task<string> EmailForAsync(string? token) => (await ValidAsync(token)).Account.Email;

    private async Task<(PasswordReset Reset, Account Account)> ValidAsync(string? token)
    {
        var invalid = new ServiceException("That reset link isn't valid any more. Ask for a new one.");
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) throw invalid;
        var hash = Secrets.Hash(token.Trim());
        // Read without tracking: the claim in ResetAsync decides whether the link still works, not this early look.
        var reset = await db.PasswordResets.AsNoTracking().FirstOrDefaultAsync(r => r.TokenHash == hash);
        if (reset is null || reset.UsedAt is not null || reset.RevokedAt is not null || reset.ExpiresAt <= DateTimeOffset.UtcNow) throw invalid;
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == reset.AccountId);
        if (account is null || account.RevokedAt is not null) throw invalid;
        return (reset, account);
    }

    public async Task<Account> ResetAsync(string? token, string? password)
    {
        var (reset, account) = await ValidAsync(token);
        var now = DateTimeOffset.UtcNow;
        var invalid = new ServiceException("That reset link isn't valid any more. Ask for a new one.");
        if (PasswordRules.Check(password) is { } weak) throw new ServiceException(weak);

        // Worked out once, so a retried transaction doesn't bump the stamp twice.
        var passwordHash = Hasher.HashPassword(account, password!);
        var stamp = account.SecurityStamp + 1;

        // One transaction: if any step fails, the link still works, the password is unchanged and nobody is signed out.
        await InTransactionAsync(async () =>
        {
            if (!await ClaimAsync(reset.Id, now)) throw invalid;
            // A new password signs out every other browser and connected app, as changing it in Settings does.
            await revokeTokens(db, account.Id);
            await RevokeOpenLinksAsync(account.Id, now, except: reset.Id);
            account.PasswordHash = passwordHash;
            account.SecurityStamp = stamp;
            await db.SaveChangesAsync();
        });
        return account;
    }

    private (PasswordReset Reset, string Token) NewLink(Account account, Guid? createdById, TimeSpan lifetime)
    {
        var now = DateTimeOffset.UtcNow;
        var token = Secrets.NewToken();
        var reset = new PasswordReset
        {
            TokenHash = Secrets.Hash(token),
            AccountId = account.Id,
            CreatedById = createdById,
            CreatedAt = now,
            ExpiresAt = now + lifetime,
        };
        db.PasswordResets.Add(reset);
        return (reset, token);
    }

    // Marks the link used only if it's still unused, unrevoked and in date, in a single statement on SQL Server,
    // so of two resets racing on one link, or a reset racing a newer link, only one can win.
    private async Task<bool> ClaimAsync(Guid id, DateTimeOffset now)
    {
        if (db.Database.IsRelational())
        {
            return await db.PasswordResets
                .Where(r => r.Id == id && r.UsedAt == null && r.RevokedAt == null && r.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedAt, now)) == 1;
        }

        // The in-memory test database can't run ExecuteUpdate. The row is read fresh here and saved with the rest.
        var row = await db.PasswordResets.FirstOrDefaultAsync(r => r.Id == id);
        if (row is null || row.UsedAt is not null || row.RevokedAt is not null || row.ExpiresAt <= now) return false;
        row.UsedAt = now;
        return true;
    }

    private async Task RevokeOpenLinksAsync(Guid accountId, DateTimeOffset now, Guid? except, CancellationToken ct = default)
    {
        var open = db.PasswordResets.Where(r => r.AccountId == accountId && r.Id != except && r.UsedAt == null && r.RevokedAt == null);
        if (db.Database.IsRelational())
        {
            // Set-based, so a link being used at the same moment doesn't turn this into a concurrency failure.
            await open.ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAt, now), ct);
            return;
        }
        foreach (var link in await open.ToListAsync(ct)) link.RevokedAt = now;
    }

    // The in-memory test database has no transactions, so there the work runs as is.
    private Task InTransactionAsync(Func<Task> work) =>
        db.Database.IsRelational()
            ? db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await work();
                await tx.CommitAsync();
            })
            : work();
}

public interface IResetMailer
{
    Task SendAsync(string to, string displayName, string link, TimeSpan validFor, CancellationToken ct);
}

public sealed record ResetMessage(string Subject, string Text, string Html);

public static class ResetEmail
{
    public static ResetMessage Compose(string displayName, string link, TimeSpan validFor)
    {
        var expiry = validFor.TotalHours <= 1 ? "an hour" : $"{validFor.TotalHours:0} hours";
        var text = $"""
            Hi {displayName},

            Someone asked to reset the password for your Cloakroom account. Use this link to choose a new one:

            {link}

            It works once and expires in {expiry}.

            If you didn't ask for this, you can ignore it. Your password stays the same.
            """;
        var name = HtmlEncoder.Default.Encode(displayName);
        var href = HtmlEncoder.Default.Encode(link);
        var html = $"""
            <p>Hi {name},</p>
            <p>Someone asked to reset the password for your Cloakroom account. Use this link to choose a new one:</p>
            <p><a href="{href}">Choose a new password</a></p>
            <p>It works once and expires in {expiry}.</p>
            <p>If you didn't ask for this, you can ignore it. Your password stays the same.</p>
            """;
        return new("Reset your Cloakroom password", text, html);
    }
}

// Azure Communication Services Email, through the shared sender in src/shared/Email.cs.
public sealed class AcsResetMailer(IEmailSender sender) : IResetMailer
{
    public async Task SendAsync(string to, string displayName, string link, TimeSpan validFor, CancellationToken ct)
    {
        var mail = ResetEmail.Compose(displayName, link, validFor);
        await sender.SendAsync(new OutgoingEmail(to, mail.Subject, mail.Text, mail.Html), ct);
    }
}

// Local runs only, when no sender is set up: the link goes to the api's logs so the flow can be tried locally.
public sealed class DevLogResetMailer(ILogger<DevLogResetMailer> logger) : IResetMailer
{
    public Task SendAsync(string to, string displayName, string link, TimeSpan validFor, CancellationToken ct)
    {
        logger.LogInformation("Password reset link for {Email} (local run, not emailed): {Link}", to, link);
        return Task.CompletedTask;
    }
}

public sealed record ResetRequest(string Email, string BaseUrl);
public sealed record ForgotReply(int Status, string Message);

// Requests are answered straight away and emailed in the background, so how long the answer takes doesn't
// say whether the address has an account.
public sealed class ResetMailQueue
{
    public const string Sent = "If there's a Cloakroom account for that address, we've emailed it a link to choose a new password.";
    public const string Unavailable = "Email resets aren't set up for this Cloakroom. Ask the household admin for a reset link.";

    private readonly Channel<ResetRequest> channel = Channel.CreateBounded<ResetRequest>(
        new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public ResetMailQueue(IServiceProvider services) : this(services.GetService<IResetMailer>() is not null) { }

    internal ResetMailQueue(bool enabled) => Enabled = enabled;

    public bool Enabled { get; }
    public ChannelReader<ResetRequest> Reader => channel.Reader;

    public ForgotReply Request(string? email, string baseUrl)
    {
        if (!Enabled) return new(400, Unavailable);
        var address = (email ?? "").Trim();
        if (address.Length is 0 or > AccountFields.MaxEmail || !address.Contains('@')) return new(400, "Enter your email address.");
        // A full queue drops the request. The answer stays the same either way.
        channel.Writer.TryWrite(new(address, baseUrl));
        return new(200, Sent);
    }
}

public sealed class ResetMailWorker(ResetMailQueue queue, IResetMailer mailer, IServiceScopeFactory scopes, ILogger<ResetMailWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<PasswordResetService>().EmailLinkAsync(request.Email, request.BaseUrl, mailer, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Couldn't send a password reset email.");
            }
        }
    }
}

public static class PasswordResetSetup
{
    public static IServiceCollection AddPasswordResets(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddScoped<PasswordResetService>();
        services.AddSingleton<ResetMailQueue>();

        switch (EmailSetup.Mode(configuration, environment))
        {
            case EmailMode.Acs:
                services.AddCloakroomEmail(configuration, environment);
                services.AddSingleton<IResetMailer>(sp => new AcsResetMailer(sp.GetRequiredService<IEmailSender>()));
                break;
            // Local runs only: the link goes to the api's log so "Forgot password?" can be tried without Azure.
            case EmailMode.Log:
                services.AddSingleton<IResetMailer, DevLogResetMailer>();
                break;
            default:
                return services;
        }

        services.AddHostedService<ResetMailWorker>();
        return services;
    }
}

public static class PasswordResetSchema
{
    public static readonly string[] Steps =
    [
        """
        IF OBJECT_ID(N'[PasswordResets]') IS NULL
        BEGIN
            CREATE TABLE [PasswordResets] (
                [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_PasswordResets] PRIMARY KEY,
                [TokenHash] nvarchar(128) NOT NULL,
                [AccountId] uniqueidentifier NOT NULL,
                [CreatedById] uniqueidentifier NULL,
                [CreatedAt] datetimeoffset NOT NULL,
                [ExpiresAt] datetimeoffset NOT NULL,
                [UsedAt] datetimeoffset NULL,
                [RevokedAt] datetimeoffset NULL);
            CREATE UNIQUE INDEX [IX_PasswordResets_TokenHash] ON [PasswordResets] ([TokenHash]);
            CREATE INDEX [IX_PasswordResets_AccountId] ON [PasswordResets] ([AccountId]);
        END
        """,
    ];
}
