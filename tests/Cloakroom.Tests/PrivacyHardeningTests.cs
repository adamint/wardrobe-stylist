using System.Buffers.Binary;
using Microsoft.AspNetCore.Http;
using Xunit;

public class PrivacyHardeningTests
{
    // A JPEG with JFIF, an EXIF block holding orientation 6 and a GPS pointer, an ICC profile, XMP, a comment, then the scan.
    private static byte[] PhoneJpeg()
    {
        using var s = new MemoryStream();
        s.Write([0xFF, 0xD8]);
        Segment(s, 0xE0, "JFIF\0"u8.ToArray().Concat(new byte[9]).ToArray());
        var tiff = new List<byte> { (byte)'I', (byte)'I', 0x2A, 0x00, 0x08, 0, 0, 0, 0x02, 0x00 };
        tiff.AddRange([0x12, 0x01, 0x03, 0x00, 0x01, 0, 0, 0, 0x06, 0x00, 0, 0]);
        tiff.AddRange([0x25, 0x88, 0x04, 0x00, 0x01, 0, 0, 0, 0x26, 0, 0, 0]);
        tiff.AddRange([0, 0, 0, 0]);
        tiff.AddRange("GPS 40.7128 N 74.0060 W"u8.ToArray());
        Segment(s, 0xE1, "Exif\0\0"u8.ToArray().Concat(tiff).ToArray());
        Segment(s, 0xE2, "ICC_PROFILE\0profile"u8.ToArray());
        Segment(s, 0xE1, "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta/>"u8.ToArray());
        Segment(s, 0xFE, "taken at home"u8.ToArray());
        s.Write([0xFF, 0xDA, 0x00, 0x02, 0x11, 0x22, 0x33, 0xFF, 0xD9]);
        return s.ToArray();
    }

    private static void Segment(Stream s, byte marker, byte[] payload)
    {
        s.Write([0xFF, marker]);
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(payload.Length + 2));
        s.Write(length);
        s.Write(payload);
    }

    private static bool Contains(byte[] haystack, string text) =>
        haystack.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(text)) >= 0;

    [Fact]
    public void Jpeg_drops_location_and_comments_but_keeps_orientation_profile_and_image()
    {
        var stripped = PhotoMetadata.Strip(PhoneJpeg(), "image/jpeg");
        Assert.False(Contains(stripped, "GPS"));
        Assert.False(Contains(stripped, "xmpmeta"));
        Assert.False(Contains(stripped, "taken at home"));
        Assert.True(Contains(stripped, "ICC_PROFILE"));
        Assert.True(Contains(stripped, "JFIF"));
        var exif = stripped.AsSpan().IndexOf("Exif\0\0"u8);
        Assert.True(exif > 0);
        Assert.Equal(6, PhotoMetadata.ReadOrientation(stripped.AsSpan(exif + 6)));
        Assert.Equal(new byte[] { 0xFF, 0xDA, 0x00, 0x02, 0x11, 0x22, 0x33, 0xFF, 0xD9 }, stripped[^9..]);
        Assert.Equal(PhotoMetadata.Strip(stripped, "image/jpeg"), stripped);
    }

    [Fact]
    public void Png_drops_text_and_exif_chunks()
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var c = new byte[12 + data.Length];
            BinaryPrimitives.WriteUInt32BigEndian(c, (uint)data.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(c, 4);
            data.CopyTo(c, 8);
            return c;
        }
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }
            .Concat(Chunk("IHDR", new byte[13])).Concat(Chunk("tEXt", "Location\0home"u8.ToArray()))
            .Concat(Chunk("eXIf", "MM\0*GPS"u8.ToArray())).Concat(Chunk("IDAT", [1, 2, 3])).Concat(Chunk("IEND", [])).ToArray();
        var stripped = PhotoMetadata.Strip(png, "image/png");
        Assert.False(Contains(stripped, "Location"));
        Assert.False(Contains(stripped, "GPS"));
        Assert.True(Contains(stripped, "IDAT"));
        Assert.True(Contains(stripped, "IEND"));
    }

    [Fact]
    public void Unreadable_files_are_left_alone()
    {
        var junk = new byte[] { 0xFF, 0xD8, 0x00, 0x01, 0x02 };
        Assert.Equal(junk, PhotoMetadata.Strip(junk, "image/jpeg"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("https://cloakroom.example/mcp", true)]
    [InlineData("https://cloakroom.example/mcp/", true)]
    [InlineData("https://cloakroom.example", true)]
    [InlineData("https://elsewhere.example/mcp", false)]
    [InlineData("https://cloakroom.example/api", false)]
    public void Oauth_resource_must_be_this_server(string? resource, bool ok)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("cloakroom.example");
        Assert.Equal(ok, OAuth.IsOurResource(resource, http.Request));
    }

    [Fact]
    public void Token_resource_must_match_the_grant()
    {
        Assert.True(OAuth.SameResource(null, "https://a.example/mcp"));
        Assert.True(OAuth.SameResource("https://a.example/mcp/", "https://a.example/mcp"));
        Assert.False(OAuth.SameResource("https://b.example/mcp", "https://a.example/mcp"));
    }
}
