using System.Buffers.Binary;

// Phone photos carry EXIF: GPS position, the time taken, the device. None of it helps Cloakroom, and the location
// is private, so uploads drop it before they're stored. A JPEG keeps only its orientation, so it still shows upright,
// and its color profile.
public static class PhotoMetadata
{
    public static byte[] Strip(byte[] bytes, string contentType)
    {
        try
        {
            return contentType switch
            {
                "image/jpeg" => StripJpeg(bytes),
                "image/png" => StripPng(bytes),
                "image/webp" => StripWebp(bytes),
                _ => bytes,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidDataException)
        {
            // A file this can't walk is left as it came; decoding it later decides whether it's usable.
            return bytes;
        }
    }

    private static readonly byte[] ExifId = "Exif\0\0"u8.ToArray();

    private static byte[] StripJpeg(byte[] b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return b;
        using var output = new MemoryStream(b.Length);
        output.Write(b, 0, 2);
        ushort orientation = 1;
        var exifAt = -1;
        var i = 2;
        while (i < b.Length)
        {
            if (b[i] != 0xFF) throw new InvalidDataException();
            while (i < b.Length && b[i] == 0xFF) i++;
            var marker = b[i++];
            // Start of scan: the image data runs to the end, so copy the rest as it is.
            if (marker == 0xDA)
            {
                InsertOrientation(output, ref exifAt, orientation);
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                output.Write(b, i, b.Length - i);
                return output.ToArray();
            }
            if (marker is >= 0xD0 and <= 0xD7 or 0x01)
            {
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                continue;
            }
            var length = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i, 2));
            if (length < 2 || i + length > b.Length) throw new InvalidDataException();
            var payload = b.AsSpan(i + 2, length - 2);
            var drop = marker switch
            {
                0xE1 => true, // EXIF and XMP
                0xED => true, // IPTC
                0xFE => true, // comments
                _ => false,
            };
            if (marker == 0xE1 && payload.StartsWith(ExifId))
            {
                orientation = ReadOrientation(payload[6..].ToArray());
                if (exifAt < 0) exifAt = (int)output.Position;
            }
            if (!drop)
            {
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                output.Write(b, i, length);
            }
            i += length;
        }
        return b;
    }

    // The orientation goes back where the EXIF block was, ahead of the image data.
    private static void InsertOrientation(MemoryStream output, ref int at, ushort orientation)
    {
        if (at < 0 || orientation is < 2 or > 8) return;
        var tail = output.ToArray()[at..];
        output.SetLength(at);
        output.Position = at;
        output.Write(OrientationSegment(orientation));
        output.Write(tail);
        at = -1;
    }

    public static byte[] OrientationSegment(ushort orientation)
    {
        // APP1 "Exif\0\0", a big-endian TIFF header and one IFD with a single Orientation entry.
        byte[] tiff =
        [
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08,
            0x00, 0x01,
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        ];
        var length = 2 + ExifId.Length + tiff.Length;
        var segment = new byte[2 + length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)length);
        ExifId.CopyTo(segment, 4);
        tiff.CopyTo(segment, 4 + ExifId.Length);
        return segment;
    }

    public static ushort ReadOrientation(ReadOnlySpan<byte> span) => ReadOrientation(span.ToArray());

    private static ushort ReadOrientation(byte[] tiff)
    {
        if (tiff.Length < 8) return 1;
        var little = tiff[0] == 'I' && tiff[1] == 'I';
        if (!little && !(tiff[0] == 'M' && tiff[1] == 'M')) return 1;
        uint U32(int at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(at));
        ushort U16(int at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(at));
        var ifd = (int)U32(4);
        if (ifd < 8 || ifd + 2 > tiff.Length) return 1;
        var count = U16(ifd);
        for (var e = 0; e < count; e++)
        {
            var at = ifd + 2 + e * 12;
            if (at + 12 > tiff.Length) break;
            if (U16(at) == 0x0112 && U16(at + 2) == 3) return U16(at + 8);
        }
        return 1;
    }

    private static readonly HashSet<string> PngDropped = ["eXIf", "tEXt", "zTXt", "iTXt", "tIME"];

    private static byte[] StripPng(byte[] b)
    {
        if (b.Length < 8) return b;
        using var output = new MemoryStream(b.Length);
        output.Write(b, 0, 8);
        var i = 8;
        while (i + 12 <= b.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i, 4));
            if (length < 0 || i + 12 + length > b.Length) throw new InvalidDataException();
            var type = System.Text.Encoding.ASCII.GetString(b, i + 4, 4);
            if (!PngDropped.Contains(type)) output.Write(b, i, 12 + length);
            i += 12 + length;
            if (type == "IEND") break;
        }
        return output.ToArray();
    }

    private static byte[] StripWebp(byte[] b)
    {
        if (b.Length < 12) return b;
        using var output = new MemoryStream(b.Length);
        output.Write(b, 0, 12);
        var i = 12;
        while (i + 8 <= b.Length)
        {
            var type = System.Text.Encoding.ASCII.GetString(b, i, 4);
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i + 4, 4));
            var padded = size + (size & 1);
            if (size < 0 || i + 8 + size > b.Length) throw new InvalidDataException();
            var take = Math.Min(8 + padded, b.Length - i);
            if (type is not ("EXIF" or "XMP "))
            {
                var start = (int)output.Position;
                output.Write(b, i, take);
                // VP8X flags say which optional chunks follow, so clear the ones that were dropped.
                if (type == "VP8X" && size >= 1) output.GetBuffer()[start + 8] &= unchecked((byte)~0x0C);
            }
            i += take;
        }
        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)(result.Length - 8));
        return result;
    }
}
