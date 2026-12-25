using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Cloakroom.Api;

public sealed class CloakroomOptions
{
    public string? AdminInviteCode { get; set; }
    public string? AdminEmail { get; set; }
    public long MaxUploadBytes { get; set; } = 25 * 1024 * 1024;
    public long StorageQuotaBytes { get; set; } = StorageLimit.DefaultQuotaBytes;
    // Matches the web front end's request limit, so an export that gets through it isn't turned away here.
    public long MaxImportBytes { get; set; } = 160L * 1024 * 1024;
    public int MaxQueuedJobsPerAccount { get; set; } = 40;
    public bool OptionalProcessingEnabled { get; set; } = true;
}

public static class Release
{
    public const int Current = 1;
    public sealed record Note(int Version, string Title, string[] Items);

    public static readonly Note[] Notes =
    [
        new(1, "Welcome to Cloakroom", new[]
        {
            "Your photos, outfits, trips and preferences are private to you.",
            "Add garments with your phone camera, or drag photos onto the wardrobe.",
            "You approve each catalog photo before it replaces your original.",
            "Connect ChatGPT to your wardrobe from Settings.",
        }),
    ];
}

public static class Secrets
{
    public static string NewToken(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string NewInviteCode()
    {
        const string alphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";
        Span<char> chars = stackalloc char[12];
        for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return $"{new string(chars[..4])}-{new string(chars[4..8])}-{new string(chars[8..])}";
    }

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string NormalizeCode(string code) => code.Trim().ToUpperInvariant().Replace(" ", "");

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class CurrentAccount
{
    public Guid Id { get; set; }
    public bool IsAdmin { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Via { get; set; } = "";
    public bool IsSignedIn => Id != Guid.Empty;
}

public sealed class AccountScopeMiddleware(RequestDelegate next)
{
    public const string AccountHeader = "X-Cloakroom-Account";

    public async Task InvokeAsync(HttpContext context, CurrentAccount current, CloakroomDb db)
    {
        var user = context.User;
        if (user.Identity?.IsAuthenticated == true && Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
        {
            current.Id = id;
            current.IsAdmin = user.HasClaim("admin", "true");
            current.Email = user.FindFirstValue(ClaimTypes.Email) ?? "";
            current.DisplayName = user.FindFirstValue(ClaimTypes.Name) ?? "";
            current.Via = user.Identity.AuthenticationType ?? "";
            db.CurrentOwnerId = id;
            System.Diagnostics.Activity.Current?.SetTag("cloakroom.via", current.Via);

            // Cookie sessions are browser requests. Require the custom header on writes so another site can't forge them.
            if (current.Via == CookieAuthenticationDefaults.AuthenticationScheme
                && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
                && context.Request.Path.StartsWithSegments("/api")
                && context.Request.Headers["X-Cloakroom"] != "1")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Missing request header." });
                return;
            }
        }

        // The app names the account a page was loaded for. If another tab has since signed in as someone else,
        // the cookie no longer matches, and the request must not land in the wrong wardrobe.
        if (context.Request.Headers.TryGetValue(AccountHeader, out var expected)
            && current.IsSignedIn && (!Guid.TryParse(expected.ToString(), out var named) || named != current.Id))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = "You're signed in as someone else in another tab. Reload to continue.", code = "account-mismatch" });
            return;
        }

        await next(context);
    }
}

public sealed class TokenAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, CloakroomDb db)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Scheme = "token";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var hash = Secrets.Hash(header["Bearer ".Length..].Trim());
        var now = DateTimeOffset.UtcNow;
        var token = await db.AccessTokens.FirstOrDefaultAsync(t => t.TokenHash == hash && t.Kind != "refresh");
        if (token is null || token.RevokedAt is not null || token.ExpiresAt < now)
        {
            return AuthenticateResult.Fail("Invalid token.");
        }

        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == token.AccountId);
        if (account is null || account.RevokedAt is not null)
        {
            return AuthenticateResult.Fail("Account revoked.");
        }

        if (token.LastUsedAt is null || now - token.LastUsedAt > TimeSpan.FromMinutes(5))
        {
            token.LastUsedAt = now;
            await db.SaveChangesAsync();
        }

        var identity = new ClaimsIdentity(Auth.ClaimsFor(account), Scheme);
        identity.AddClaim(new Claim("token_kind", token.Kind));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        var baseUrl = LinkBuilder.Origin(Request);
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{baseUrl}/.well-known/oauth-protected-resource\"";
        return Task.CompletedTask;
    }
}

public static class Auth
{
    public const string Policy = "signed-in";
    public const string AdminPolicy = "admin";

    public static IEnumerable<Claim> ClaimsFor(Account a) =>
    [
        new(ClaimTypes.NameIdentifier, a.Id.ToString()),
        new(ClaimTypes.Email, a.Email),
        new(ClaimTypes.Name, a.DisplayName),
        new("admin", a.IsAdmin ? "true" : "false"),
        new("stamp", a.SecurityStamp.ToString()),
    ];

    public static IServiceCollection AddCloakroomAuth(this IServiceCollection services)
    {
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = "smart";
                o.DefaultChallengeScheme = "smart";
            })
            .AddPolicyScheme("smart", "Cookie or bearer", o => o.ForwardDefaultSelector = ctx =>
                ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    || ctx.Request.Path.StartsWithSegments("/mcp")
                    ? TokenAuthHandler.Scheme
                    : CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "cloakroom";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = TimeSpan.FromDays(60);
                o.SlidingExpiration = true;
                o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
                o.Events.OnValidatePrincipal = async ctx =>
                {
                    // Revoking an account or signing out everywhere takes effect on the next request.
                    var db = ctx.HttpContext.RequestServices.GetRequiredService<CloakroomDb>();
                    var id = Guid.Parse(ctx.Principal!.FindFirstValue(ClaimTypes.NameIdentifier)!);
                    var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id);
                    if (account is null || account.RevokedAt is not null || ctx.Principal.FindFirstValue("stamp") != account.SecurityStamp.ToString())
                    {
                        ctx.RejectPrincipal();
                        await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    }
                };
            })
            .AddScheme<AuthenticationSchemeOptions, TokenAuthHandler>(TokenAuthHandler.Scheme, null);

        services.AddAuthorizationBuilder()
            .AddPolicy(Policy, p => p.RequireAuthenticatedUser())
            .AddPolicy(AdminPolicy, p => p.RequireAuthenticatedUser().RequireClaim("admin", "true"));

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
            // Each request can send an email, so asking for reset links is held to a few at a time.
            o.AddPolicy("forgot", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(15) }));
        });

        return services;
    }

    // Bearer tokens don't carry the security stamp, so ending every session also revokes ChatGPT connections,
    // personal tokens and any authorization code that hasn't been redeemed yet.
    // Joins the caller's transaction when there is one, so a password change and the sign-out commit together.
    public static Task RevokeTokensAsync(CloakroomDb db, Guid accountId) =>
        db.Database.CurrentTransaction is not null
            ? RevokeTokensInTransactionAsync(db, accountId)
            : db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await RevokeTokensInTransactionAsync(db, accountId);
                await tx.CommitAsync();
            });

    private static async Task RevokeTokensInTransactionAsync(CloakroomDb db, Guid accountId)
    {
        // Lock the account row first, as the OAuth token endpoint does before it issues tokens. A token exchange
        // in flight then either commits first, and its tokens are revoked below, or waits and finds its grant used.
        await LockAccountAsync(db, accountId);
        var now = DateTimeOffset.UtcNow;
        await db.AccessTokens.Where(t => t.AccountId == accountId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now));
        await db.OAuthCodes.Where(c => c.AccountId == accountId && !c.Used)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Used, true));
    }

    // Takes the account row's update lock for the rest of the transaction. Returns false when the account is gone,
    // or with requireActive when it's revoked, or with a stamp when the session it came from has been ended since.
    public static async Task<bool> LockAccountAsync(CloakroomDb db, Guid accountId, bool requireActive = false, int? stamp = null) =>
        await db.Accounts.Where(a => a.Id == accountId && (!requireActive || a.RevokedAt == null) && (stamp == null || a.SecurityStamp == stamp))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.SecurityStamp, a => a.SecurityStamp)) == 1;

    // Saves a new credential (a personal token or an authorization code) for the signed-in browser session, under the
    // account lock. If that session was ended in the meantime nothing is saved, so the credential can't outlive it.
    public static Task<bool> SaveForSessionAsync(CloakroomDb db, ClaimsPrincipal user, Guid accountId, Action add) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (!int.TryParse(user.FindFirstValue("stamp"), out var stamp)) return false;
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync();
            if (!await LockAccountAsync(db, accountId, requireActive: true, stamp: stamp)) return false;
            add();
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        });

    public static async Task SignInAsync(HttpContext http, Account account)
    {
        var identity = new ClaimsIdentity(ClaimsFor(account), CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = true });
    }

    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.UseRateLimiter();
        var hasher = new PasswordHasher<Account>();
        // Checked against when the email has no account, so a wrong email takes as long as a wrong password.
        var placeholder = new Account { Email = "", DisplayName = "" };
        var placeholderHash = hasher.HashPassword(placeholder, Secrets.NewToken());
        var api = app.MapGroup("/api");

        api.MapGet("/me", async (CurrentAccount current, CloakroomDb db) =>
        {
            if (!current.IsSignedIn) return Results.Ok(new { signedIn = false });
            var account = await db.Accounts.FirstAsync(a => a.Id == current.Id);
            return Results.Ok(new
            {
                signedIn = true,
                account.Id,
                account.Email,
                account.DisplayName,
                account.IsAdmin,
                account.City,
                account.Latitude,
                account.Longitude,
                account.TimeZone,
                whatsNew = account.LastSeenRelease < Release.Current
                    ? Release.Notes.Where(n => n.Version > account.LastSeenRelease).ToArray()
                    : [],
                release = Release.Current,
            });
        });

        api.MapPost("/auth/signup", async (SignUp req, CloakroomDb db, HttpContext http) =>
        {
            if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
                return Errors.Bad("Invite code, email and password are required.");
            if (PasswordRules.Check(req.Password) is { } weak) return Errors.Bad(weak);
            if (AccountFields.Check(req.Email, req.DisplayName) is { } invalid) return Errors.Bad(invalid);

            var codeHash = Secrets.Hash(Secrets.NormalizeCode(req.Code));
            var email = req.Email.Trim().ToLowerInvariant();
            var invite = await db.Invites.FirstOrDefaultAsync(i => i.CodeHash == codeHash);
            if (InviteProblem(invite, DateTimeOffset.UtcNow) is { } problem) return Errors.Bad(problem);
            if (!string.Equals(invite!.Email, email, StringComparison.OrdinalIgnoreCase))
                return Errors.Bad("That invite was sent to a different email address.");
            if (await db.Accounts.AnyAsync(a => a.Email == email))
                return Errors.Bad("An account already exists for that email. Sign in instead.");

            var account = new Account
            {
                Email = email,
                DisplayName = string.IsNullOrWhiteSpace(req.DisplayName) ? AccountFields.Clip(invite.DisplayName ?? email.Split('@')[0]) : req.DisplayName.Trim(),
                IsAdmin = invite.GrantsAdmin,
                LastSeenRelease = 0,
            };
            account.PasswordHash = hasher.HashPassword(account, req.Password);
            invite.AcceptedAt = DateTimeOffset.UtcNow;
            invite.AcceptedById = account.Id;
            db.Accounts.Add(account);
            db.CurrentOwnerId = account.Id;
            db.StyleProfiles.Add(new StyleProfile { OwnerId = account.Id });
            // Two sign-ups at once both pass the checks above. The invite's AcceptedAt is a concurrency token, so only one
            // claims it, and the email's unique index stops a second account; the other gets a clear answer, not an error page.
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Errors.Bad("That invite was just used. Sign in instead.", 409); }
            catch (DbUpdateException)
            {
                // Only a duplicate email gets the friendly answer. Anything else is a real fault and stays one.
                db.ChangeTracker.Clear();
                if (await db.Accounts.AnyAsync(a => a.Email == email))
                    return Errors.Bad("An account already exists for that email. Sign in instead.", 409);
                throw;
            }
            await SignInAsync(http, account);
            return Results.Ok(new { account.Id, account.DisplayName });
        }).RequireRateLimiting("auth");

        api.MapPost("/auth/signin", async (SignIn req, CloakroomDb db, HttpContext http) =>
        {
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Email == email);
            if (account is null)
            {
                hasher.VerifyHashedPassword(placeholder, placeholderHash, req.Password ?? "");
                return Errors.Bad("Email or password is incorrect.", 401);
            }
            var verified = hasher.VerifyHashedPassword(account, account.PasswordHash, req.Password ?? "") != PasswordVerificationResult.Failed;
            if (!verified || account.RevokedAt is not null)
            {
                return Errors.Bad("Email or password is incorrect.", 401);
            }

            await SignInAsync(http, account);
            return Results.Ok(new { account.Id, account.DisplayName });
        }).RequireRateLimiting("auth");

        api.MapGet("/auth/options", (ResetMailQueue resets) => Results.Ok(new { emailReset = resets.Enabled }));

        // The same answer whether or not the address has an account. The email itself goes out in the background.
        api.MapPost("/auth/forgot", (ForgotPassword req, ResetMailQueue resets, LinkBuilder links) =>
        {
            var reply = resets.Request(req.Email, links.BaseUrl);
            return reply.Status == 200 ? Results.Ok(new { message = reply.Message }) : Errors.Bad(reply.Message, reply.Status);
        }).RequireRateLimiting("forgot");

        // POST so the token stays out of query strings and logs.
        api.MapPost("/auth/reset/account", async (ResetPassword req, PasswordResetService resets) =>
            Results.Ok(new { email = await resets.EmailForAsync(req.Token) })).RequireRateLimiting("auth");

        api.MapPost("/auth/reset", async (ResetPassword req, PasswordResetService resets, HttpContext http) =>
        {
            var account = await resets.ResetAsync(req.Token, req.Password);
            await SignInAsync(http, account);
            return Results.Ok(new { account.Id, account.DisplayName });
        }).RequireRateLimiting("auth");

        api.MapPost("/auth/signout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        var me = api.MapGroup("").RequireAuthorization(Policy);

        me.MapPost("/auth/signout-everywhere", async (CurrentAccount current, CloakroomDb db, HttpContext http) =>
        {
            var account = await db.Accounts.FirstAsync(a => a.Id == current.Id);
            account.SecurityStamp++;
            await db.SaveChangesAsync();
            await RevokeTokensAsync(db, account.Id);
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        me.MapPatch("/me", async (ProfileUpdate req, CurrentAccount current, CloakroomDb db, WeatherService weather) =>
        {
            var account = await db.Accounts.FirstAsync(a => a.Id == current.Id);
            if (AccountFields.Check(null, req.DisplayName) is { } invalid) return Errors.Bad(invalid);
            if (!string.IsNullOrWhiteSpace(req.DisplayName)) account.DisplayName = req.DisplayName.Trim();
            if (req.City is not null)
            {
                if (string.IsNullOrWhiteSpace(req.City))
                {
                    account.City = null; account.Latitude = null; account.Longitude = null; account.TimeZone = null;
                }
                else
                {
                    // A place picked from the list arrives with its coordinates, so it's stored as is without another lookup.
                    var city = req.City.Trim();
                    if (city.Length > 120) return Errors.Bad("Keep the city under 120 characters.");
                    if (PlaceQueries.ValidCoordinates(req.Latitude, req.Longitude))
                    {
                        account.City = city; account.Latitude = req.Latitude; account.Longitude = req.Longitude;
                        account.TimeZone = ReminderService.ValidZone(req.TimeZone) ?? await weather.TimeZoneAtAsync(req.Latitude!.Value, req.Longitude!.Value);
                    }
                    else if (req.Latitude is not null || req.Longitude is not null)
                        return Errors.Bad("That place's location isn't valid. Pick it from the list again.");
                    else if (!(string.Equals(city, account.City, StringComparison.OrdinalIgnoreCase) && account.Latitude is not null))
                    {
                        var place = await weather.GeocodeAsync(city);
                        if (place is null) return Errors.Bad($"Couldn't find \"{city}\". Pick a place from the list.");
                        account.City = place.Label.Length > 120 ? place.Label[..120] : place.Label; account.Latitude = place.Latitude; account.Longitude = place.Longitude; account.TimeZone = place.TimeZone;
                    }
                }
            }
            if (req.SeenRelease is int seen) account.LastSeenRelease = Math.Max(account.LastSeenRelease, seen);
            await db.SaveChangesAsync();
            return Results.Ok(new { account.DisplayName, account.City, account.TimeZone });
        });

        me.MapPost("/me/password", async (PasswordChange req, CurrentAccount current, CloakroomDb db, HttpContext http) =>
        {
            var account = await db.Accounts.FirstAsync(a => a.Id == current.Id);
            if (hasher.VerifyHashedPassword(account, account.PasswordHash, req.Current ?? "") == PasswordVerificationResult.Failed)
                return Errors.Bad("Your current password is incorrect.");
            if (PasswordRules.Check(req.Next) is { } weak) return Errors.Bad(weak);
            // Worked out once, so a retried transaction doesn't bump the stamp twice.
            var passwordHash = hasher.HashPassword(account, req.Next!);
            var stamp = account.SecurityStamp + 1;
            // The new password and signing out everywhere else commit together, so a failure can't leave old sessions valid.
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await RevokeTokensAsync(db, account.Id);
                account.PasswordHash = passwordHash;
                account.SecurityStamp = stamp;
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            });
            await SignInAsync(http, account);
            return Results.NoContent();
        });

        // Personal access tokens are a fallback for MCP clients that can't do OAuth.
        me.MapGet("/tokens", async (CurrentAccount current, CloakroomDb db) =>
            await db.AccessTokens.Where(t => t.AccountId == current.Id && t.RevokedAt == null && t.Kind != "refresh")
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => new { t.Id, t.Name, t.Kind, t.ClientId, t.CreatedAt, t.LastUsedAt, t.ExpiresAt })
                .ToListAsync());

        me.MapPost("/tokens", async (NewToken req, HttpContext http, CurrentAccount current, CloakroomDb db) =>
        {
            if (current.Via != CookieAuthenticationDefaults.AuthenticationScheme) return Errors.Bad("Create tokens from the Cloakroom app.", 403);
            if (req.Name?.Trim().Length > 100) return Errors.Bad("Use a name of 100 characters or fewer.");
            var raw = "ckr_" + Secrets.NewToken();
            var saved = await SaveForSessionAsync(db, http.User, current.Id, () => db.AccessTokens.Add(new AccessToken
            {
                AccountId = current.Id,
                Kind = "pat",
                Name = string.IsNullOrWhiteSpace(req.Name) ? "Personal token" : req.Name.Trim(),
                TokenHash = Secrets.Hash(raw),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(Math.Clamp(req.Days ?? 90, 1, 365)),
            }));
            return saved ? Results.Ok(new { token = raw }) : Errors.Bad("You were signed out. Sign in again to create a token.", 401);
        });

        me.MapDelete("/tokens/{id:guid}", async (Guid id, CurrentAccount current, CloakroomDb db) =>
        {
            var token = await db.AccessTokens.FirstOrDefaultAsync(t => t.Id == id && t.AccountId == current.Id);
            if (token is null) return Results.NotFound();
            token.RevokedAt = DateTimeOffset.UtcNow;
            // Revoking an OAuth connection also revokes its refresh token.
            if (token.ClientId is not null)
            {
                await db.AccessTokens.Where(t => t.AccountId == current.Id && t.ClientId == token.ClientId && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow));
            }
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        var admin = api.MapGroup("/admin").RequireAuthorization(AdminPolicy);

        admin.MapGet("/invites", async (CloakroomDb db) =>
            await db.Invites.OrderByDescending(i => i.CreatedAt)
                .Select(i => new { i.Id, i.Email, i.DisplayName, i.CreatedAt, i.ExpiresAt, i.AcceptedAt, i.RevokedAt, i.GrantsAdmin })
                .ToListAsync());

        admin.MapPost("/invites", async (NewInvite req, CurrentAccount current, CloakroomDb db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Email) || !req.Email.Contains('@')) return Errors.Bad("Enter the person's email address.");
            if (AccountFields.Check(req.Email, req.DisplayName) is { } invalid) return Errors.Bad(invalid);
            var email = req.Email.Trim().ToLowerInvariant();
            var existing = await db.Accounts.Where(a => a.Email == email).Select(a => new { a.RevokedAt }).FirstOrDefaultAsync();
            // An invite can't be used for an email that already has an account, so a removed person needs Restore access instead.
            if (existing is not null)
                return Errors.Bad(existing.RevokedAt is null ? "That person already has an account." : "That person already has an account. Use Restore access to let them back in.");
            var code = Secrets.NewInviteCode();
            db.Invites.Add(new Invite
            {
                Email = email,
                DisplayName = req.DisplayName?.Trim(),
                CodeHash = Secrets.Hash(Secrets.NormalizeCode(code)),
                CreatedById = current.Id,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(14),
            });
            await db.SaveChangesAsync();
            return Results.Ok(new { code, email, expiresInDays = 14 });
        });

        admin.MapDelete("/invites/{id:guid}", async (Guid id, CloakroomDb db) =>
        {
            var invite = await db.Invites.FindAsync(id);
            if (invite is null) return Results.NotFound();
            invite.RevokedAt ??= DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        admin.MapGet("/accounts", async (CloakroomDb db) =>
            await db.Accounts.OrderBy(a => a.RevokedAt != null).ThenBy(a => a.CreatedAt)
                .Select(a => new { a.Id, a.Email, a.DisplayName, a.IsAdmin, a.CreatedAt, a.RevokedAt })
                .ToListAsync());

        admin.MapPost("/accounts/{id:guid}/revoke", async (Guid id, CurrentAccount current, CloakroomDb db) =>
        {
            if (id == current.Id) return Errors.Bad("You can't revoke your own access.");
            var account = await db.Accounts.FindAsync(id);
            if (account is null) return Results.NotFound();
            account.RevokedAt = DateTimeOffset.UtcNow;
            account.SecurityStamp++;
            await db.SaveChangesAsync();
            await RevokeTokensAsync(db, id);
            return Results.NoContent();
        });

        // A one-time link the admin sends the person themselves, for when they can't sign in.
        admin.MapPost("/accounts/{id:guid}/reset-link", async (Guid id, CurrentAccount current, PasswordResetService resets, LinkBuilder links) =>
        {
            var token = await resets.AdminLinkAsync(current, id);
            return Results.Ok(new { url = links.Reset(token), expiresInHours = (int)PasswordResetService.AdminLifetime.TotalHours });
        });

        admin.MapPost("/accounts/{id:guid}/restore", async (Guid id, CloakroomDb db) =>
        {
            var account = await db.Accounts.FindAsync(id);
            if (account is null) return Results.NotFound();
            account.RevokedAt = null;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    // Why an invite can't be used, or null when it can. A used code is the common case: the person already signed up.
    public static string? InviteProblem(Invite? invite, DateTimeOffset now) => invite switch
    {
        null => "That invite code isn't valid. Check it, or ask for a new one.",
        { AcceptedAt: not null } => "That invite code has already been used. If you already have an account, sign in instead.",
        { RevokedAt: not null } => "That invite was canceled. Ask for a new one.",
        _ when invite.ExpiresAt < now => "That invite has expired. Ask for a new one.",
        _ => null,
    };

    public sealed record SignUp(string? Code, string? Email, string? Password, string? DisplayName);
    public sealed record SignIn(string? Email, string? Password);
    public sealed record ProfileUpdate(string? DisplayName, string? City, int? SeenRelease, double? Latitude = null, double? Longitude = null, string? TimeZone = null);
    public sealed record PasswordChange(string? Current, string? Next);
    public sealed record NewToken(string? Name, int? Days);
    public sealed record NewInvite(string? Email, string? DisplayName);
    public sealed record ForgotPassword(string? Email);
    public sealed record ResetPassword(string? Token, string? Password);
}

// Account and invite text is checked against its column sizes up front, so a long name gets a clear answer instead of a
// database error that looks like something else.
public static class AccountFields
{
    public const int MaxEmail = 256;
    public const int MaxName = 100;

    public static string? Check(string? email, string? name)
    {
        if (email is not null && email.Trim().Length > MaxEmail) return $"Use an email address of {MaxEmail} characters or fewer.";
        if (name is not null && name.Trim().Length > MaxName) return $"Use a name of {MaxName} characters or fewer.";
        return null;
    }

    public static string Clip(string name) => name.Length > MaxName ? name[..MaxName] : name;
}

public static class Errors
{
    public static IResult Bad(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);
}

public sealed class LinkBuilder(IHttpContextAccessor accessor, IConfiguration? configuration = null)
{
    public string BaseUrl
    {
        get
        {
            if (PublicOrigin.From(configuration) is { } origin) return origin;
            var request = accessor.HttpContext?.Request;
            return request is null ? "" : $"{request.Scheme}://{request.Host}";
        }
    }

    // The public origin when one is set, otherwise the one this request came in on.
    public static string Origin(HttpRequest request) =>
        PublicOrigin.From(request.HttpContext.RequestServices?.GetService<IConfiguration>()) ?? $"{request.Scheme}://{request.Host}";

    // Every link must match a route in src/web/wwwroot/js/app.js. Unknown routes fall back to Today.
    public string Garment(Guid id) => $"{BaseUrl}/#/wardrobe/{id}";
    // The garment page shows the photo review while the garment is a draft.
    public string Review(Guid id) => Garment(id);
    public string AddGarment() => $"{BaseUrl}/#/wardrobe?add=1";
    public string Outfit(Guid id) => $"{BaseUrl}/#/outfits/{id}";
    public string Trip(Guid id) => $"{BaseUrl}/#/trips/{id}";
    public string Conversation(Guid id) => $"{BaseUrl}/#/stylist/{id}";
    public string Visualize() => $"{BaseUrl}/#/visualize";
    public string Visualization(Guid id) => $"{BaseUrl}/#/visualize/{id}";
    public string Shared(string type, Guid id) => $"{BaseUrl}/#/shared/{type}s/{id}";
    public string Media(Guid id) => $"{BaseUrl}/media/{id}";
    public string Reset(string token) => ResetAt(BaseUrl, token);
    // Reset emails are sent after the request has finished, so they take the base URL it came in on.
    public static string ResetAt(string baseUrl, string token) => $"{baseUrl}/#/reset?token={Uri.EscapeDataString(token)}";
}

public static class Bootstrap
{
    public static async Task InitializeAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CloakroomDb>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<CloakroomOptions>>().Value;
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Bootstrap");

        // Storage doesn't wait on the database, which can take most of a minute to resume.
        var storage = Task.WhenAll(
            scope.ServiceProvider.GetRequiredService<MediaStore>().EnsureContainerAsync(),
            scope.ServiceProvider.GetRequiredService<JobQueue>().EnsureQueueAsync());

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await SchemaUpgrades.EnsureAsync(db)) logger.LogInformation("Brought the database up to schema {Version}.", SchemaUpgrades.Version[..12]);
                break;
            }
            catch (Exception ex) when (attempt < 10)
            {
                logger.LogWarning(ex, "Database not ready yet (attempt {Attempt}).", attempt);
                await Task.Delay(TimeSpan.FromSeconds(3));
            }
        }

        await storage;

        if (await AccessoryMigration.ApplyAsync(db) is > 0 and var moved) logger.LogInformation("Filed {Count} accessories under a specific category.", moved);

        try
        {
            var catalog = await CatalogBackfill.ApplyAsync(scope.ServiceProvider);
            if (catalog is not { Unframed: 0, Approved: 0, Labeled: 0, Queued: 0 })
                logger.LogInformation("Catalog backfill: {Unframed} framed edits retired, {Approved} photos applied, {Labeled} pieces labeled, {Queued} redos queued.",
                    catalog.Unframed, catalog.Approved, catalog.Labeled, catalog.Queued);
        }
        catch (Exception ex)
        {
            // Nothing here is needed to serve requests, so a failure waits for the next start.
            logger.LogWarning(ex, "The catalog backfill didn't finish. It runs again on the next start.");
        }

        // The household admin signs up with the configured code. Once anyone has an account, the code stops working.
        if (!string.IsNullOrWhiteSpace(options.AdminInviteCode) && !string.IsNullOrWhiteSpace(options.AdminEmail)
            && !await db.Accounts.AnyAsync())
        {
            var hash = Secrets.Hash(Secrets.NormalizeCode(options.AdminInviteCode));
            var invite = await db.Invites.FirstOrDefaultAsync(i => i.CodeHash == hash);
            if (invite is null)
            {
                db.Invites.Add(new Invite
                {
                    CodeHash = hash,
                    Email = options.AdminEmail.Trim().ToLowerInvariant(),
                    GrantsAdmin = true,
                    ExpiresAt = DateTimeOffset.UtcNow.AddYears(1),
                });
                await db.SaveChangesAsync();
                logger.LogInformation("Created the household admin invite.");
            }
        }
    }
}

// Accessories used to share one "accessory" category. Each one saved that way moves to the category its name or
// notes name, like "tie" or "sunglasses". Ones that say nothing keep the generic category. Safe to run on every start.
public static class AccessoryMigration
{
    public static async Task<int> ApplyAsync(CloakroomDb db, CancellationToken ct = default)
    {
        var generic = await db.Garments.IgnoreQueryFilters().Where(g => g.Category == "accessory").ToListAsync(ct);
        var moved = 0;
        foreach (var g in generic)
        {
            if (Categories.SpecificAccessory(g.Name, g.Notes) is not { } specific) continue;
            g.Category = specific;
            moved++;
        }
        if (moved > 0) await db.SaveChangesAsync(ct);
        return moved;
    }
}

// EnsureCreated only builds a fresh database. These idempotent steps bring an existing one up to the current model.
public static class SchemaUpgrades
{
    private static readonly string[] Steps =
    [
        "IF COL_LENGTH('Garments', 'Fit') IS NULL ALTER TABLE [Garments] ADD [Fit] nvarchar(20) NULL",
        "IF COL_LENGTH('Garments', 'FitNotes') IS NULL ALTER TABLE [Garments] ADD [FitNotes] nvarchar(500) NULL",
        "IF COL_LENGTH('Trips', 'Stops') IS NULL ALTER TABLE [Trips] ADD [Stops] nvarchar(max) NULL CONSTRAINT [DF_Trips_Stops] DEFAULT N'[]' WITH VALUES",
        "IF COL_LENGTH('Trips', 'Days') IS NULL ALTER TABLE [Trips] ADD [Days] nvarchar(max) NULL CONSTRAINT [DF_Trips_Days] DEFAULT N'[]' WITH VALUES",
        "IF COL_LENGTH('StyleProfiles', 'Measurements') IS NULL ALTER TABLE [StyleProfiles] ADD [Measurements] nvarchar(max) NULL CONSTRAINT [DF_StyleProfiles_Measurements] DEFAULT N'[]' WITH VALUES",
        "IF COL_LENGTH('Garments', 'Measurements') IS NULL ALTER TABLE [Garments] ADD [Measurements] nvarchar(max) NULL CONSTRAINT [DF_Garments_Measurements] DEFAULT N'[]' WITH VALUES",
        """
        IF OBJECT_ID(N'[SizeEntries]') IS NULL
        BEGIN
            CREATE TABLE [SizeEntries] (
                [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_SizeEntries] PRIMARY KEY,
                [OwnerId] uniqueidentifier NOT NULL,
                [Category] nvarchar(40) NOT NULL,
                [Brand] nvarchar(100) NULL,
                [Size] nvarchar(40) NOT NULL,
                [Fit] nvarchar(20) NOT NULL,
                [Notes] nvarchar(500) NULL,
                [CreatedAt] datetimeoffset NOT NULL);
            CREATE INDEX [IX_SizeEntries_OwnerId_Category] ON [SizeEntries] ([OwnerId], [Category]);
        END
        """,
        "IF COL_LENGTH('Jobs', 'VisualizationId') IS NULL ALTER TABLE [Jobs] ADD [VisualizationId] uniqueidentifier NULL",
        """
        IF OBJECT_ID(N'[Visualizations]') IS NULL
        BEGIN
            CREATE TABLE [Visualizations] (
                [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_Visualizations] PRIMARY KEY,
                [OwnerId] uniqueidentifier NOT NULL,
                [PortraitAssetId] uniqueidentifier NOT NULL,
                [GarmentIds] nvarchar(max) NOT NULL,
                [Mode] nvarchar(20) NOT NULL,
                [Status] nvarchar(20) NOT NULL,
                [ResultAssetId] uniqueidentifier NULL,
                [RequestId] nvarchar(100) NOT NULL,
                [Notes] nvarchar(500) NULL,
                [CreatedAt] datetimeoffset NOT NULL);
            CREATE UNIQUE INDEX [IX_Visualizations_OwnerId_RequestId] ON [Visualizations] ([OwnerId], [RequestId]);
        END
        """,
        // Laundry became nullable. Runs once: trips never generated had no real answer yet, so they go back to unanswered.
        """
        IF COLUMNPROPERTY(OBJECT_ID(N'[Trips]'), 'Laundry', 'AllowsNull') = 0
        BEGIN
            ALTER TABLE [Trips] ALTER COLUMN [Laundry] bit NULL;
            EXEC(N'UPDATE [Trips] SET [Laundry] = NULL WHERE [Laundry] = 0 AND ([Entries] IS NULL OR [Entries] = N''[]'')');
        END
        """,
        "IF COL_LENGTH('Trips', 'RequestId') IS NULL ALTER TABLE [Trips] ADD [RequestId] nvarchar(100) NULL",
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Trips_OwnerId_RequestId' AND object_id = OBJECT_ID(N'[Trips]'))
            CREATE UNIQUE INDEX [IX_Trips_OwnerId_RequestId] ON [Trips] ([OwnerId], [RequestId]) WHERE [RequestId] IS NOT NULL;
        """,
        "IF COL_LENGTH('Garments', 'ImageSource') IS NULL ALTER TABLE [Garments] ADD [ImageSource] nvarchar(20) NOT NULL CONSTRAINT [DF_Garments_ImageSource] DEFAULT N'photo' WITH VALUES",
        "IF COL_LENGTH('Garments', 'ListingStatus') IS NULL ALTER TABLE [Garments] ADD [ListingStatus] nvarchar(20) NOT NULL CONSTRAINT [DF_Garments_ListingStatus] DEFAULT N'none' WITH VALUES",
        "IF COL_LENGTH('Garments', 'ListingNote') IS NULL ALTER TABLE [Garments] ADD [ListingNote] nvarchar(500) NULL",
        "IF COL_LENGTH('Garments', 'ListingAssetId') IS NULL ALTER TABLE [Garments] ADD [ListingAssetId] uniqueidentifier NULL",
        "IF COL_LENGTH('Garments', 'WebSearchKey') IS NULL ALTER TABLE [Garments] ADD [WebSearchKey] nvarchar(64) NULL",
        "IF COL_LENGTH('Media', 'SourceUrl') IS NULL ALTER TABLE [Media] ADD [SourceUrl] nvarchar(1000) NULL",
        "IF COL_LENGTH('Evidence', 'ImageUrl') IS NULL ALTER TABLE [Evidence] ADD [ImageUrl] nvarchar(1000) NULL",
        "IF COL_LENGTH('Evidence', 'Price') IS NULL ALTER TABLE [Evidence] ADD [Price] nvarchar(40) NULL",
        "IF COL_LENGTH('Visualizations', 'View') IS NULL ALTER TABLE [Visualizations] ADD [View] nvarchar(20) NULL",
        "IF COL_LENGTH('Visualizations', 'Fix') IS NULL ALTER TABLE [Visualizations] ADD [Fix] nvarchar(300) NULL",
        "IF COL_LENGTH('Jobs', 'Background') IS NULL ALTER TABLE [Jobs] ADD [Background] bit NOT NULL CONSTRAINT [DF_Jobs_Background] DEFAULT 0",
        """
        IF OBJECT_ID(N'[ApiUsage]') IS NULL
            CREATE TABLE [ApiUsage] (
                [Key] nvarchar(60) NOT NULL CONSTRAINT [PK_ApiUsage] PRIMARY KEY,
                [Count] int NOT NULL,
                [UpdatedAt] datetimeoffset NOT NULL);
        """,
        // Trip reminders were never delivered and are gone. The column was bit NOT NULL with no default, so inserts fail until it's dropped.
        """
        IF COL_LENGTH('Trips', 'Reminders') IS NOT NULL
        BEGIN
            DECLARE @default sysname = (SELECT d.name FROM sys.default_constraints d
                JOIN sys.columns c ON d.parent_object_id = c.object_id AND d.parent_column_id = c.column_id
                WHERE d.parent_object_id = OBJECT_ID(N'[Trips]') AND c.name = N'Reminders');
            DECLARE @drop nvarchar(300) = N'ALTER TABLE [Trips] DROP CONSTRAINT ' + QUOTENAME(@default);
            IF @default IS NOT NULL EXEC(@drop);
            EXEC(N'ALTER TABLE [Trips] DROP COLUMN [Reminders]');
        END
        """,
        // AI processing became on by default with an opt-out. Runs once, while AiOptOut is missing: every existing account
        // switches to on, and the old opt-in column (bit NOT NULL, no default) is dropped so inserts keep working.
        """
        IF COL_LENGTH('StyleProfiles', 'AiOptOut') IS NULL
        BEGIN
            ALTER TABLE [StyleProfiles] ADD [AiOptOut] bit NOT NULL CONSTRAINT [DF_StyleProfiles_AiOptOut] DEFAULT 0 WITH VALUES;
            IF COL_LENGTH('StyleProfiles', 'AllowAiProcessing') IS NOT NULL
            BEGIN
                DECLARE @aiDefault sysname = (SELECT d.name FROM sys.default_constraints d
                    JOIN sys.columns c ON d.parent_object_id = c.object_id AND d.parent_column_id = c.column_id
                    WHERE d.parent_object_id = OBJECT_ID(N'[StyleProfiles]') AND c.name = N'AllowAiProcessing');
                DECLARE @aiDrop nvarchar(300) = N'ALTER TABLE [StyleProfiles] DROP CONSTRAINT ' + QUOTENAME(@aiDefault);
                IF @aiDefault IS NOT NULL EXEC(@aiDrop);
                EXEC(N'ALTER TABLE [StyleProfiles] DROP COLUMN [AllowAiProcessing]');
            END
        END
        """,
    ];

    // A fingerprint of every step. The database keeps the last one it was brought up to, so a start with nothing new
    // to apply costs one query instead of dozens.
    public static string Version { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n;\n", All()))));

    // Whether anything was applied.
    public static async Task<bool> EnsureAsync(CloakroomDb db, CancellationToken ct = default)
    {
        if (await AppliedVersionAsync(db, ct) == Version) return false;
        await db.Database.EnsureCreatedAsync(ct);
        await ApplyAsync(db);
        await db.Database.ExecuteSqlRawAsync("""
            IF OBJECT_ID(N'[__CloakroomSchema]') IS NULL
                CREATE TABLE [__CloakroomSchema] ([Id] int NOT NULL CONSTRAINT [PK___CloakroomSchema] PRIMARY KEY, [Version] nvarchar(64) NOT NULL);
            UPDATE [__CloakroomSchema] SET [Version] = {0} WHERE [Id] = 1;
            IF @@ROWCOUNT = 0 INSERT INTO [__CloakroomSchema] ([Id], [Version]) VALUES (1, {0});
            """, [Version], ct);
        return true;
    }

    private static async Task<string?> AppliedVersionAsync(CloakroomDb db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        try
        {
            await db.Database.OpenConnectionAsync(ct);
        }
        // A database that doesn't exist yet: EnsureCreated makes it.
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 4060)
        {
            return null;
        }
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "IF OBJECT_ID(N'[__CloakroomSchema]') IS NOT NULL SELECT [Version] FROM [__CloakroomSchema] WHERE [Id] = 1";
            return await command.ExecuteScalarAsync(ct) as string;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static IEnumerable<string> All() => Steps.Concat(PackingListSchema.Steps).Concat(PasswordResetSchema.Steps).Concat(IntakeSchema.Steps).Concat(ReceiptSchema.Steps).Concat(RecentlyDeletedSchema.Steps).Concat(ReminderSchema.Steps).Concat(AiUsageSchema.Steps).Concat(CatalogSchema.Steps);

    public static async Task ApplyAsync(CloakroomDb db)
    {
        foreach (var step in All()) await db.Database.ExecuteSqlRawAsync(step);
    }
}
