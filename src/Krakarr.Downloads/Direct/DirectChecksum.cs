using System.Buffers;
using System.Security.Cryptography;

namespace Krakarr.Downloads.Direct;

/// <summary>A checksum published next to a download. MD5 and SHA-1 only guard against damage, which is all they are used for here.</summary>
public static class DirectChecksum
{
    private static readonly (string Name, HashAlgorithmName Algorithm, int HexLength)[] Known =
    [
        ("md5", HashAlgorithmName.MD5, 32),
        ("sha1", HashAlgorithmName.SHA1, 40),
        ("sha256", HashAlgorithmName.SHA256, 64),
        ("sha512", HashAlgorithmName.SHA512, 128),
    ];

    /// <summary>"algorithm:hex" from plain hex (the length tells the algorithm) or a prefixed checksum; null when blank.</summary>
    /// <exception cref="ArgumentException">Not a checksum Krakarr can check.</exception>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().ToLowerInvariant();
        var separator = text.IndexOf(':');
        var name = separator < 0 ? null : text[..separator].Replace("-", string.Empty, StringComparison.Ordinal).Trim();
        var hex = text[(separator + 1)..].Trim();
        foreach (var known in Known)
        {
            if (hex.Length == known.HexLength && hex.All(char.IsAsciiHexDigit) && (name is null || name == known.Name)) return $"{known.Name}:{hex}";
        }

        throw new ArgumentException("The checksum must be an MD5, SHA-1, SHA-256 or SHA-512 in hexadecimal");
    }

    public static async Task<bool> MatchesAsync(string path, string checksum, CancellationToken ct)
    {
        var separator = checksum.IndexOf(':');
        var algorithm = Known.First(k => k.Name == checksum[..separator]).Algorithm;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(algorithm);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            int read;
            while ((read = await file.ReadAsync(buffer, ct)) > 0) hasher.AppendData(buffer, 0, read);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset()) == checksum[(separator + 1)..];
    }
}
