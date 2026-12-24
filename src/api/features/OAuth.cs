using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

// A small OAuth 2.1 authorization server for MCP clients like ChatGPT: client ID metadata documents (CIMD) and
// dynamic client registration, authorization code with PKCE (S256 only), issuer identification (RFC 9207),
// refresh token rotation. Each family member consents for their own account.
public static class OAuth
{
    public const string Scope = "wardrobe";
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(60);

    private static string Base(HttpRequest r) => LinkBuilder.Origin(r);

    // CIMD client IDs are https URLs. Only ChatGPT's are fetched, so the server never requests arbitrary URLs.
    private static readonly string[] MetadataDocumentHosts = ["chatgpt.com"];

    public static bool IsMetadataDocumentId(string clientId) =>
        Uri.TryCreate(clientId, UriKind.Absolute, out var u) && u.Scheme == "https" && u.IsDefaultPort
        && MetadataDocumentHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase)
        && u.AbsolutePath.Length > 1 && u.Query.Length == 0 && u.Fragment.Length == 0 && u.UserInfo.Length == 0;

    // A CIMD URL can be longer than the stored client ID column, so it's stored under a hash.
    public static string StoredClientId(string clientId) =>
        IsMetadataDocumentId(clientId) ? "cimd_" + Secrets.Hash(clientId)[..40] : clientId;

    public static void MapOAuthEndpoints(this WebApplication app)
    {
        object ResourceMetadata(HttpRequest r) => new
        {
            resource = $"{Base(r)}/mcp",
            authorization_servers = new[] { Base(r) },
            scopes_supported = new[] { Scope },
            bearer_methods_supported = new[] { "header" },
            resource_name = "Cloakroom",
        };
        app.MapGet("/.well-known/oauth-protected-resource", (HttpRequest r) => Results.Json(ResourceMetadata(r)));
        app.MapGet("/.well-known/oauth-protected-resource/mcp", (HttpRequest r) => Results.Json(ResourceMetadata(r)));

        object ServerMetadata(HttpRequest r) => new
        {
            issuer = Base(r),
            authorization_endpoint = $"{Base(r)}/oauth/authorize",
            token_endpoint = $"{Base(r)}/oauth/token",
            registration_endpoint = $"{Base(r)}/oauth/register",
            client_id_metadata_document_supported = true,
            authorization_response_iss_parameter_supported = true,
            revocation_endpoint = $"{Base(r)}/oauth/revoke",
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            code_challenge_methods_supported = new[] { "S256" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            scopes_supported = new[] { Scope },
        };
        app.MapGet("/.well-known/oauth-authorization-server", (HttpRequest r) => Results.Json(ServerMetadata(r)));
        app.MapGet("/.well-known/openid-configuration", (HttpRequest r) => Results.Json(ServerMetadata(r)));

        app.MapPost("/oauth/register", async (RegistrationRequest req, CloakroomDb db) =>
        {
            var uris = req.redirect_uris ?? [];
            if (uris.Count == 0 || uris.Count > 10 || !uris.All(ValidRedirect))
                return Results.Json(new { error = "invalid_redirect_uri" }, statusCode: 400);
            var client = new OAuthClient
            {
                ClientId = "ckc_" + Secrets.NewToken(18),
                Name = string.IsNullOrWhiteSpace(req.client_name) ? "MCP client" : req.client_name.Trim()[..Math.Min(req.client_name.Trim().Length, 200)],
                RedirectUris = uris,
            };
            db.OAuthClients.Add(client);
            await db.SaveChangesAsync();
            return Results.Json(new
            {
                client_id = client.ClientId,
                client_name = client.Name,
                redirect_uris = client.RedirectUris,
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" },
                token_endpoint_auth_method = "none",
            }, statusCode: 201);
        }).RequireRateLimiting("auth");

        app.MapGet("/oauth/authorize", async (HttpContext http, CurrentAccount current, CloakroomDb db, IDataProtectionProvider dp) =>
        {
            var q = http.Request.Query;
            var client = await FindClientAsync(db, http.RequestServices, q["client_id"].ToString(), http.RequestAborted);
            var redirect = q["redirect_uri"].ToString();
            if (client is null || !client.RedirectUris.Contains(redirect))
                return Page("Can't connect", "<p>This connection request isn't valid. Start again from the app you're connecting.</p>", 400);
            if (q["response_type"] != "code" || q["code_challenge_method"] != "S256" || string.IsNullOrEmpty(q["code_challenge"]))
                return Results.Redirect(WithParams(redirect, ("error", "invalid_request"), ("state", q["state"]), ("iss", Base(http.Request))));
            if (!IsOurResource(q["resource"].ToString(), http.Request))
                return Results.Redirect(WithParams(redirect, ("error", "invalid_target"), ("state", q["state"]), ("iss", Base(http.Request))));

            if (!current.IsSignedIn)
            {
                var next = Uri.EscapeDataString(http.Request.Path + http.Request.QueryString);
                return Results.Redirect($"/#/signin?next={next}");
            }

            var protector = dp.CreateProtector("oauth-consent");
            var ticket = protector.Protect($"{current.Id}|{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}|{http.Request.QueryString}");
            var name = WebUtility.HtmlEncode(client.Name);
            var who = WebUtility.HtmlEncode(current.DisplayName);
            var email = WebUtility.HtmlEncode(current.Email);
            return Page("Connect to Cloakroom", $"""
                <p class="lede"><strong>{name}</strong> wants to use your Cloakroom wardrobe.</p>
                <ul class="scopes">
                  <li>See and update your garments, photos, outfits, trips and stylist conversations</li>
                  <li>Add photos and request catalog edits for your review</li>
                </ul>
                <p class="note">It can only reach {who}'s wardrobe ({email}). Not you? Cancel, sign out of Cloakroom and start again. You can disconnect it any time in Settings.</p>
                <form method="post" action="/oauth/authorize">
                  <input type="hidden" name="ticket" value="{WebUtility.HtmlEncode(ticket)}">
                  <button name="decision" value="deny" class="secondary">Cancel</button>
                  <button name="decision" value="allow" class="primary" autofocus>Allow</button>
                </form>
                """);
        });

        app.MapPost("/oauth/authorize", async (HttpContext http, CurrentAccount current, CloakroomDb db, IDataProtectionProvider dp) =>
        {
            if (!current.IsSignedIn) return Results.Redirect("/#/signin");
            var form = await http.Request.ReadFormAsync();
            string[] parts;
            try
            {
                parts = dp.CreateProtector("oauth-consent").Unprotect(form["ticket"].ToString()).Split('|', 3);
            }
            catch (CryptographicException)
            {
                return Page("Can't connect", "<p>This request expired. Start again from the app you're connecting.</p>", 400);
            }
            if (parts[0] != current.Id.ToString() || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - long.Parse(parts[1]) > 600)
                return Page("Can't connect", "<p>This request expired. Start again from the app you're connecting.</p>", 400);

            var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(parts[2]);
            var redirect = q["redirect_uri"].ToString();
            var clientId = StoredClientId(q["client_id"].ToString());
            var client = await db.OAuthClients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientId == clientId);
            if (client is null || !client.RedirectUris.Contains(redirect)) return Page("Can't connect", "<p>This request isn't valid.</p>", 400);
            if (form["decision"] != "allow") return Results.Redirect(WithParams(redirect, ("error", "access_denied"), ("state", q["state"]), ("iss", Base(http.Request))));

            var code = Secrets.NewToken();
            var saved = await Auth.SaveForSessionAsync(db, http.User, current.Id, () => db.OAuthCodes.Add(new OAuthCode
            {
                CodeHash = Secrets.Hash(code),
                ClientId = client.ClientId,
                AccountId = current.Id,
                RedirectUri = redirect,
                CodeChallenge = q["code_challenge"].ToString(),
                Scope = Scope,
                Resource = q["resource"].ToString(),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            }));
            if (!saved) return Results.Redirect("/#/signin");
            return Results.Redirect(WithParams(redirect, ("code", code), ("state", q["state"]), ("iss", Base(http.Request))));
        }).DisableAntiforgery();

        app.MapPost("/oauth/token", async (HttpRequest request, CloakroomDb db) =>
        {
            var form = await request.ReadFormAsync();
            var grant = form["grant_type"].ToString();
            var clientId = StoredClientId(form["client_id"].ToString());

            if (grant == "authorization_code")
            {
                var hash = Secrets.Hash(form["code"].ToString());
                var code = await db.OAuthCodes.AsNoTracking().FirstOrDefaultAsync(c => c.CodeHash == hash);
                if (code is null || code.Used || code.ExpiresAt < DateTimeOffset.UtcNow || code.ClientId != clientId || code.RedirectUri != form["redirect_uri"].ToString())
                    return TokenError("invalid_grant");
                // RFC 8707: a token request naming a resource must name the one the code was granted for.
                if (!SameResource(form["resource"].ToString(), code.Resource))
                    return TokenError("invalid_target");
                var verifier = form["code_verifier"].ToString();
                var challenge = Secrets.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                if (verifier.Length < 43 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(code.CodeChallenge)))
                    return TokenError("invalid_grant");
                // Consume the code in one conditional update so two concurrent redemptions can't both get tokens.
                return await IssueAsync(db, code.AccountId, clientId, async () =>
                    await db.OAuthCodes.Where(c => c.CodeHash == hash && !c.Used)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.Used, true)) == 1)
                    ?? TokenError("invalid_grant");
            }

            if (grant == "refresh_token")
            {
                if (!IsOurResource(form["resource"].ToString(), request))
                    return TokenError("invalid_target");
                var hash = Secrets.Hash(form["refresh_token"].ToString());
                var refresh = await db.AccessTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash && t.Kind == "refresh");
                if (refresh is null || refresh.ClientId != clientId || refresh.ExpiresAt < DateTimeOffset.UtcNow)
                    return TokenError("invalid_grant");
                if (refresh.RevokedAt is not null)
                {
                    await RevokeConnectionAsync(db, refresh.AccountId, clientId);
                    return TokenError("invalid_grant");
                }
                var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == refresh.AccountId);
                if (account is null || account.RevokedAt is not null) return TokenError("invalid_grant");
                // Rotate in one conditional update. Losing the race means the same refresh token was used twice,
                // or the connection was revoked while this request was in flight.
                var issued = await IssueAsync(db, refresh.AccountId, clientId, async () =>
                    await db.AccessTokens.Where(t => t.Id == refresh.Id && t.RevokedAt == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow)) == 1);
                if (issued is null)
                {
                    await RevokeConnectionAsync(db, refresh.AccountId, clientId);
                    return TokenError("invalid_grant");
                }
                return issued;
            }

            return TokenError("unsupported_grant_type");
        }).DisableAntiforgery();

        app.MapPost("/oauth/revoke", async (HttpRequest request, CloakroomDb db) =>
        {
            var form = await request.ReadFormAsync();
            var hash = Secrets.Hash(form["token"].ToString());
            await db.AccessTokens.Where(t => t.TokenHash == hash).ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow));
            return Results.Ok();
        }).DisableAntiforgery();
    }

    // RFC 8707 resource indicators. Clients may leave it out; when they name one, it has to be this server's MCP endpoint
    // (or the site itself), so a token can't be minted for some other audience.
    public static bool IsOurResource(string? resource, HttpRequest r)
    {
        if (string.IsNullOrEmpty(resource)) return true;
        var origin = Base(r).TrimEnd('/');
        var normalized = resource.TrimEnd('/');
        return string.Equals(normalized, origin + "/mcp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, origin, StringComparison.OrdinalIgnoreCase);
    }

    public static bool SameResource(string? requested, string? granted) =>
        string.IsNullOrEmpty(requested) || string.Equals(requested.TrimEnd('/'), (granted ?? "").TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    // A reused refresh token means it leaked. Revoke the whole connection.
    private static Task RevokeConnectionAsync(CloakroomDb db, Guid accountId, string clientId) =>
        db.AccessTokens.Where(t => t.AccountId == accountId && t.ClientId == clientId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow));

    // Consumes the grant and issues tokens in one transaction that holds the account row lock, the same lock
    // Auth.RevokeTokensAsync takes. Signing out everywhere, changing the password or revoking the account therefore
    // either finishes first, so the grant is already used or revoked and nothing is issued, or waits for these tokens
    // to commit and revokes them too. Null means the account or the grant is no longer valid.
    private static async Task<IResult?> IssueAsync(CloakroomDb db, Guid accountId, string clientId, Func<Task<bool>> consumeGrant)
    {
        var access = "cka_" + Secrets.NewToken();
        var refresh = "ckf_" + Secrets.NewToken();
        var client = await db.OAuthClients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientId == clientId);
        var issued = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync();
            if (!await Auth.LockAccountAsync(db, accountId, requireActive: true) || !await consumeGrant()) return false;
            db.AccessTokens.Add(new AccessToken { AccountId = accountId, Kind = "oauth", ClientId = clientId, Name = client?.Name ?? "MCP client", TokenHash = Secrets.Hash(access), ExpiresAt = DateTimeOffset.UtcNow.Add(AccessLifetime) });
            db.AccessTokens.Add(new AccessToken { AccountId = accountId, Kind = "refresh", ClientId = clientId, Name = client?.Name ?? "MCP client", TokenHash = Secrets.Hash(refresh), ExpiresAt = DateTimeOffset.UtcNow.Add(RefreshLifetime) });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        });
        if (!issued) return null;
        return Results.Json(new
        {
            access_token = access,
            token_type = "Bearer",
            expires_in = (int)AccessLifetime.TotalSeconds,
            refresh_token = refresh,
            scope = Scope,
        }, statusCode: 200);
    }

    // Registered clients come from the database. A CIMD client ID is fetched each time someone starts connecting,
    // so a changed document takes effect on the next connection; the stored row lets codes and tokens refer to it.
    private static async Task<OAuthClient?> FindClientAsync(CloakroomDb db, IServiceProvider services, string clientId, CancellationToken ct)
    {
        if (!IsMetadataDocumentId(clientId))
            return await db.OAuthClients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientId == clientId, ct);

        ClientMetadataDocument? doc;
        try
        {
            var http = services.GetRequiredService<IHttpClientFactory>().CreateClient("fetch");
            using var response = await http.GetAsync(clientId, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 64 * 1024) return null;
            doc = await response.Content.ReadFromJsonAsync<ClientMetadataDocument>(ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            return null;
        }
        var uris = doc?.redirect_uris ?? [];
        if (doc?.client_id != clientId || uris.Count == 0 || uris.Count > 10 || !uris.All(ValidRedirect)) return null;

        var stored = StoredClientId(clientId);
        var name = string.IsNullOrWhiteSpace(doc.client_name) ? "MCP client" : doc.client_name.Trim()[..Math.Min(doc.client_name.Trim().Length, 200)];
        var client = await db.OAuthClients.FirstOrDefaultAsync(c => c.ClientId == stored, ct);
        if (client is null) db.OAuthClients.Add(client = new OAuthClient { ClientId = stored });
        client.Name = name;
        client.RedirectUris = uris;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // Two connections started at once; the other request stored the same document.
            db.ChangeTracker.Clear();
            client = await db.OAuthClients.AsNoTracking().FirstAsync(c => c.ClientId == stored, ct);
        }
        return client;
    }

    private static IResult TokenError(string error) => Results.Json(new { error }, statusCode: 400);

    private static bool ValidRedirect(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Fragment.Length == 0
        && (u.Scheme == "https" || (u.Scheme == "http" && (u.IsLoopback || u.Host == "localhost")));

    private static string WithParams(string uri, params (string Key, Microsoft.Extensions.Primitives.StringValues Value)[] values)
    {
        var result = uri;
        foreach (var (key, value) in values)
        {
            if (Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(value)) continue;
            result = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(result, key, value.ToString());
        }
        return result;
    }

    private static IResult Page(string title, string body, int status = 200) => Results.Content($$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{{title}} · Cloakroom</title>
        <link rel="stylesheet" href="/app.css">
        </head><body class="consent"><main class="consent-card">
        <p class="monogram" aria-hidden="true">C</p>
        <h1>{{title}}</h1>
        <div class="rule" aria-hidden="true"></div>
        {{body}}
        </main></body></html>
        """, "text/html", Encoding.UTF8, status);

    public sealed record RegistrationRequest(string? client_name, List<string>? redirect_uris);

    public sealed record ClientMetadataDocument(string? client_id, string? client_name, List<string>? redirect_uris);
}
