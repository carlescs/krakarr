using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Krakarr.Host.Auth.TwoFactor;

/// <summary>
/// Time-based one-time passwords (RFC 6238) with the parameters every authenticator app supports: HMAC-SHA-1, six
/// digits, a new code every 30 seconds.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public const int PeriodSeconds = 30;

    /// <summary>Codes this many steps before and after the current one are accepted, for clocks that are slightly off.</summary>
    private const int Drift = 1;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>A random 160-bit key, the length RFC 4226 recommends.</summary>
    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / PeriodSeconds;

    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
#pragma warning disable S4790 // many authenticator apps only do SHA-1, and as an HMAC it is still sound (collisions don't matter)
        HMACSHA1.HashData(secret, counter, hash);
#pragma warning restore S4790
        var offset = hash[^1] & 0x0F;
        var value = (BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7FFFFFFF) % 1_000_000;
        return value.ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>The time step <paramref name="code"/> belongs to, or null when it is wrong, expired or not after <paramref name="lastStep"/>.</summary>
    public static long? Verify(byte[] secret, string code, long lastStep, DateTimeOffset now)
    {
        var provided = Encoding.UTF8.GetBytes(code);
        var current = StepAt(now);
        long? match = null;
        for (var step = current - Drift; step <= current + Drift; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(provided, Encoding.UTF8.GetBytes(Code(secret, step))) && step > lastStep) match = step;
        }

        return match;
    }

    /// <summary>The address authenticator apps read from the QR code.</summary>
    public static string Uri(byte[] secret, string issuer, string account)
    {
        // A colon separates the two in the label, so the issuer can't contain one.
        var name = System.Uri.EscapeDataString(issuer.Replace(':', ' '));
        return $"otpauth://totp/{name}:{System.Uri.EscapeDataString(account)}?secret={ToBase32(secret)}&issuer={name}&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";
    }

    /// <summary>RFC 4648 base32 without padding.</summary>
    public static string ToBase32(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Base32Alphabet[(buffer >> bits) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0) text.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return text.ToString();
    }
}
