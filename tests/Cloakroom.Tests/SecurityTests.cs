using Microsoft.AspNetCore.Http;

namespace Cloakroom.Tests;

public class MediaPolicyTests
{
    [Theory]
    [InlineData("text/html")]
    [InlineData("image/svg+xml")]
    [InlineData("application/javascript")]
    [InlineData("application/pdf")]
    [InlineData(null)]
    public void Active_or_unknown_types_download_as_attachments(string? contentType)
    {
        var response = new DefaultHttpContext().Response;
        MediaPolicy.Apply(response, contentType);

        Assert.Equal("application/octet-stream", response.ContentType);
        Assert.Equal("attachment", response.Headers.ContentDisposition.ToString());
        Assert.Equal("nosniff", response.Headers.XContentTypeOptions.ToString());
        Assert.Contains("sandbox", response.Headers.ContentSecurityPolicy.ToString());
    }

    [Theory]
    [InlineData("162.158.1.2", "203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:162.158.1.2", "198.51.100.1, 203.0.113.7", "203.0.113.7")]
    [InlineData("203.0.113.9", "198.51.100.1", null)]
    [InlineData("162.158.1.2", "", null)]
    public void Rate_limits_count_the_visitor_behind_Cloudflare_not_Cloudflare(string hop, string forwardedFor, string? expected) =>
        Assert.Equal(expected, Cloudflare.ClientBehind(System.Net.IPAddress.Parse(hop), forwardedFor)?.ToString());

    [Fact]
    public void Raster_images_stay_inline_with_their_normalized_type()
    {
        var response = new DefaultHttpContext().Response;
        MediaPolicy.Apply(response, "Image/PNG; charset=utf-8");

        Assert.Equal("image/png", response.ContentType);
        Assert.Empty(response.Headers.ContentDisposition.ToString());
        Assert.Equal("nosniff", response.Headers.XContentTypeOptions.ToString());
    }

    [Fact]
    public void Heic_is_inline_in_the_app_but_not_sent_to_chatgpt()
    {
        Assert.True(MediaPolicy.IsInline("image/heic"));
        Assert.False(MediaPolicy.IsWebImage("image/heic"));
        Assert.True(MediaPolicy.IsWebImage("image/webp"));
    }
}

public class BoundedReadTests
{
    [Fact]
    public async Task Bodies_over_the_limit_are_refused()
    {
        using var content = new StreamContent(new MemoryStream(new byte[200_000]));
        Assert.Null(await BoundedRead.ReadAsync(content, 100_000, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Bodies_at_the_limit_are_read_from_the_start()
    {
        var bytes = Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray();
        using var content = new StreamContent(new MemoryStream(bytes));
        using var read = await BoundedRead.ReadAsync(content, bytes.Length, TestContext.Current.CancellationToken);

        Assert.NotNull(read);
        Assert.Equal(0, read.Position);
        Assert.Equal(bytes, read.ToArray());
    }
}

public class ClientMetadataDocumentTests
{
    [Theory]
    [InlineData("https://chatgpt.com/oauth/client.json", true)]
    [InlineData("https://chatgpt.com/oauth/abc123/client.json", true)]
    [InlineData("http://chatgpt.com/oauth/client.json", false)]
    [InlineData("https://chatgpt.com.evil.example/oauth/client.json", false)]
    [InlineData("https://evil.example/oauth/client.json", false)]
    [InlineData("https://chatgpt.com:8443/oauth/client.json", false)]
    [InlineData("https://chatgpt.com/", false)]
    [InlineData("https://chatgpt.com/oauth/client.json?x=1", false)]
    [InlineData("ckc_abc", false)]
    public void Only_ChatGPT_documents_are_fetched(string clientId, bool fetched) =>
        Assert.Equal(fetched, Cloakroom.Api.OAuth.IsMetadataDocumentId(clientId));

    [Fact]
    public void Document_URLs_fit_the_stored_client_ID()
    {
        var stored = Cloakroom.Api.OAuth.StoredClientId("https://chatgpt.com/oauth/" + new string('a', 200) + "/client.json");
        Assert.StartsWith("cimd_", stored);
        Assert.True(stored.Length <= 64);
        Assert.Equal("ckc_abc", Cloakroom.Api.OAuth.StoredClientId("ckc_abc"));
    }
}

public class InviteProblemTests
{
    private static readonly DateTimeOffset Now = new(2025, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static Invite Invite() => new() { CodeHash = "h", Email = "a@example.com", ExpiresAt = Now.AddDays(1) };

    [Fact]
    public void Each_invite_state_gets_its_own_message()
    {
        Assert.Null(Cloakroom.Api.Auth.InviteProblem(Invite(), Now));
        Assert.Contains("isn't valid", Cloakroom.Api.Auth.InviteProblem(null, Now));
        var used = Invite(); used.AcceptedAt = Now.AddHours(-1); used.RevokedAt = Now;
        Assert.Contains("already been used", Cloakroom.Api.Auth.InviteProblem(used, Now));
        Assert.Contains("sign in", Cloakroom.Api.Auth.InviteProblem(used, Now));
        var revoked = Invite(); revoked.RevokedAt = Now;
        Assert.Contains("canceled", Cloakroom.Api.Auth.InviteProblem(revoked, Now));
        var expired = Invite(); expired.ExpiresAt = Now.AddMinutes(-1);
        Assert.Contains("expired", Cloakroom.Api.Auth.InviteProblem(expired, Now));
    }
}
