using System.Buffers.Binary;

namespace Krakarr.Media.Files;

/// <summary>
/// Tells from the first headers of an archive whether it needs a password: RAR 4 and RAR 5 (encrypted headers or an
/// encrypted first file) and ZIP (encrypted first entry). Reads at most <see cref="MaxHeaderBytes"/> bytes.
/// </summary>
public static class ArchiveInspector
{
    public const int MaxHeaderBytes = 64 * 1024;

    private static ReadOnlySpan<byte> Rar4Signature => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
    private static ReadOnlySpan<byte> Rar5Signature => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];
    private const uint ZipLocalHeader = 0x04034b50;

    public static bool IsPasswordProtected(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            var buffer = new byte[(int)Math.Min(MaxHeaderBytes, stream.Length)];
            stream.ReadExactly(buffer);
            return IsPasswordProtected(buffer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Inspects the start of an archive (see <see cref="IsPasswordProtected(string)"/>). Unknown formats are not protected.</summary>
    public static bool IsPasswordProtected(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(Rar5Signature)) return Rar5Encrypted(data[Rar5Signature.Length..]);
        if (data.StartsWith(Rar4Signature)) return Rar4Encrypted(data[Rar4Signature.Length..]);
        if (data.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(data) == ZipLocalHeader)
        {
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x0001) != 0;
        }

        return false;
    }

    // RAR 4: blocks of HEAD_CRC(2) HEAD_TYPE(1) HEAD_FLAGS(2) HEAD_SIZE(2) [ADD_SIZE(4)].
    private static bool Rar4Encrypted(ReadOnlySpan<byte> data)
    {
        var offset = 0;
        while (offset + 7 <= data.Length)
        {
            var type = data[offset + 2];
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 3)..]);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 5)..]);
            if (size < 7) return false;
            switch (type)
            {
                case 0x73: // main header: MHD_PASSWORD means encrypted headers
                    if ((flags & 0x0080) != 0) return true;
                    break;
                case 0x74: // first file header: LHD_PASSWORD
                    return (flags & 0x0004) != 0;
            }

            long next = offset + size;
            if ((flags & 0x8000) != 0 && offset + 11 <= data.Length)
            {
                next += BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 7)..]);
            }

            if (next > data.Length) return false;
            offset = (int)next;
        }

        return false;
    }

    // RAR 5: blocks of CRC32(4) HeaderSize(vint) then HeaderSize bytes: Type, Flags, [ExtraSize], [DataSize], fields, extra area.
    private static bool HasFileEncryptionRecord(ReadOnlySpan<byte> data, long headerEnd, ulong extraSize)
    {
        if (extraSize == 0 || headerEnd > data.Length) return false;
        var extra = (int)(headerEnd - (long)extraSize);
        while (extra < headerEnd)
        {
            if (!ReadVint(data, ref extra, out var recordSize) || recordSize == 0) return false;
            var recordEnd = extra + (long)recordSize;
            if (!ReadVint(data, ref extra, out var recordType)) return false;
            if (recordType == 1) return true;
            extra = (int)recordEnd;
        }

        return false;
    }

    private static bool Rar5Encrypted(ReadOnlySpan<byte> data)
    {
        var offset = 0;
        while (offset + 4 < data.Length)
        {
            if (!ReadRar5Header(data, offset, out var type, out var headerEnd, out var extraSize, out var dataSize)) return false;

            switch (type)
            {
                case 4: // archive encryption header: everything after it is encrypted
                    return true;
                case 2: // first file header: look for a file encryption record (type 1) in its extra area
                    return HasFileEncryptionRecord(data, headerEnd, extraSize);
            }

            var next = headerEnd + (long)dataSize;
            if (next > data.Length || next <= offset) return false;
            offset = (int)next;
        }

        return false;
    }

    /// <summary>Reads the RAR5 block header at <paramref name="offset"/> (after its CRC32). False when it is cut short or malformed.</summary>
    private static bool ReadRar5Header(ReadOnlySpan<byte> data, int offset, out ulong type, out long headerEnd, out ulong extraSize, out ulong dataSize)
    {
        type = extraSize = dataSize = 0;
        headerEnd = 0;
        var pos = offset + 4;
        if (!ReadVint(data, ref pos, out var headerSize) || headerSize == 0) return false;
        headerEnd = pos + (long)headerSize;
        if (!ReadVint(data, ref pos, out type) || !ReadVint(data, ref pos, out var flags)) return false;
        if ((flags & 0x01) != 0 && !ReadVint(data, ref pos, out extraSize)) return false;
        return (flags & 0x02) == 0 || ReadVint(data, ref pos, out dataSize);
    }

    /// <summary>
    /// The largest dictionary (bytes) the compressed files of a RAR 5 volume ask for, which is what unpacking them keeps in
    /// memory; 0 for stored files, other formats (RAR 4 needs 4 MB at most) and unreadable ones. Reads only the headers.
    /// </summary>
    public static long Rar5DictionarySize(string path)
    {
        const int MaxBlocks = 1000;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
        var buffer = new byte[4096];
        if (stream.ReadAtLeast(buffer, Rar5Signature.Length, throwOnEndOfStream: false) < Rar5Signature.Length || !buffer.AsSpan().StartsWith(Rar5Signature)) return 0;

        long largest = 0;
        long position = Rar5Signature.Length;
        for (var i = 0; i < MaxBlocks && position < stream.Length; i++)
        {
            stream.Position = position;
            var data = buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
            if (!ReadRar5Header(data, 0, out var type, out var headerEnd, out _, out var dataSize)) break;
            if (type == 2) largest = Math.Max(largest, FileDictionarySize(data));
            // Sizes past the end of the file (or overflowing) come from a broken header.
            if (type == 5 || headerEnd <= 0 || headerEnd > stream.Length || dataSize > (ulong)stream.Length) break;
            position += headerEnd + (long)dataSize;
        }

        return largest;
    }

    // File header: ... FileFlags, UnpackedSize, Attributes, [mtime(4)], [CRC32(4)], CompressionInfo (bits 7-9 method, 10-14 dictionary).
    private static long FileDictionarySize(ReadOnlySpan<byte> data)
    {
        var pos = 4;
        if (!SkipVints(data, ref pos, 2) || !ReadVint(data, ref pos, out var flags)) return 0; // header size and type
        var sizes = ((flags & 0x01) != 0 ? 1 : 0) + ((flags & 0x02) != 0 ? 1 : 0); // extra area and data
        if (!SkipVints(data, ref pos, sizes) || !ReadVint(data, ref pos, out var fileFlags) || !SkipVints(data, ref pos, 2)) return 0;
        if ((fileFlags & 0x02) != 0) pos += 4;
        if ((fileFlags & 0x04) != 0) pos += 4;
        if (!ReadVint(data, ref pos, out var compression)) return 0;
        var stored = ((compression >> 7) & 0x07) == 0;
        return stored ? 0 : 128L * 1024 << (int)((compression >> 10) & 0x1F);
    }

    private static bool SkipVints(ReadOnlySpan<byte> data, ref int pos, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (!ReadVint(data, ref pos, out _)) return false;
        }

        return true;
    }

    private static bool ReadVint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && pos < data.Length; shift += 7)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
        }

        return false;
    }
}
