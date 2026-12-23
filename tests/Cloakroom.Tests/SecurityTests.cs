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
