using System.IO.Hashing;
using System.Text;

namespace Krakarr.Media.Tests;

/// <summary>Writes small RAR 5 archives with stored (uncompressed) files, as scene releases use. There is no free RAR packer to make fixtures with.</summary>
internal static class RarFixture
{
    private static readonly byte[] Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

    /// <summary>Repeatable bytes that differ from place to place, so parts in the wrong order show.</summary>
    public static byte[] Content(int length, int seed = 1)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++) bytes[i] = (byte)((i * ((2 * seed) + 1)) ^ (i >> 8));
        return bytes;
    }

    /// <summary>Writes one archive holding <paramref name="files"/>.</summary>
    public static void Write(string path, params (string Name, byte[] Content)[] files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = File.Create(path);
        output.Write([.. Signature, .. MainBlock(null)]);
        foreach (var (name, content) in files) output.Write(FileBlock(name, content, content.Length, Crc32.HashToUInt32(content), continued: false, continues: false));
        output.Write(End(more: false));
    }

    /// <summary>Writes a solid archive: its files can only be read in order.</summary>
    public static void WriteSolid(string path, params (string Name, byte[] Content)[] files)
    {
        using var output = File.Create(path);
        output.Write([.. Signature, .. MainBlock(null, solid: true)]);
        for (var i = 0; i < files.Length; i++)
        {
            var (name, content) = files[i];
            output.Write(FileBlock(name, content, content.Length, Crc32.HashToUInt32(content), false, false, i == 0 ? 0UL : 0x40));
        }

        output.Write(End(more: false));
    }

    /// <summary>Splits one file over the volumes <paramref name="paths"/>.</summary>
    public static void WriteVolumes(IReadOnlyList<string> paths, string name, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths[0])!);
        var size = (content.Length + paths.Count - 1) / paths.Count;
        for (var i = 0; i < paths.Count; i++)
        {
            var part = content.Skip(i * size).Take(size).ToArray();
            var last = i == paths.Count - 1;
            // A volume carries the checksum of its part, the last one that of the whole file.
            var crc = Crc32.HashToUInt32(last ? content : part);
            File.WriteAllBytes(paths[i], [.. Signature, .. MainBlock(i), .. FileBlock(name, part, content.Length, crc, continued: i > 0, continues: !last), .. End(!last)]);
        }
    }

    /// <summary>An archive whose file claims to be compressed with a dictionary of 128 KB shifted left by <paramref name="dictionary"/>.</summary>
    public static byte[] Compressed(int dictionary) =>
        [.. Signature, .. MainBlock(null), .. FileBlock("movie.mkv", new byte[64], 64, 0, false, false, (3UL << 7) | ((ulong)dictionary << 10)), .. End(false)];

    /// <summary>An archive with encrypted headers.</summary>
    public static byte[] Encrypted() => [.. Signature, .. Block([4, 0, 0, 0, 15, .. new byte[16]]), .. new byte[64]];

    private static byte[] MainBlock(int? volume, bool solid = false) => Block(volume switch
    {
        null => [1, 0, solid ? (byte)4 : (byte)0],
        0 => [1, 0, 1],
        { } n => [1, 0, 3, .. Vint((ulong)n)],
    });

    private static byte[] End(bool more) => Block([5, 0, more ? (byte)1 : (byte)0]);

    private static byte[] FileBlock(string name, byte[] part, long total, uint crc, bool continued, bool continues, ulong compression = 0)
    {
        var flags = 2UL | (continued ? 8UL : 0) | (continues ? 16UL : 0);
        var bytes = Encoding.UTF8.GetBytes(name);
        return
        [
            .. Block([2, .. Vint(flags), .. Vint((ulong)part.Length), 4, .. Vint((ulong)total), 0x20, .. BitConverter.GetBytes(crc), .. Vint(compression), 1, .. Vint((ulong)bytes.Length), .. bytes]),
            .. part,
        ];
    }

    private static byte[] Block(byte[] body)
    {
        byte[] sized = [.. Vint((ulong)body.Length), .. body];
        return [.. BitConverter.GetBytes(Crc32.HashToUInt32(sized)), .. sized];
    }

    private static byte[] Vint(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            bytes.Add(value == 0 ? b : (byte)(b | 0x80));
        }
        while (value != 0);
        return [.. bytes];
    }
}
