using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// RFC 6238 codes with the defaults authenticator apps use: HMAC-SHA1, six digits, 30-second steps.
/// Written apart from the server's own code, so a test fails if the server stops matching the RFC.
/// </summary>
internal static class Totp
{
    public const int StepSeconds = 30;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    // The server accepts one step either side of now; one more covers a step boundary mid-test.
    private const int AcceptedSteps = 2;

    public static string At(string base32Secret, DateTime utc)
    {
        byte[] key = FromBase32(base32Secret);
        long counter = (long)Math.Floor((utc - DateTime.UnixEpoch).TotalSeconds / StepSeconds);

        Span<byte> message = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(message, counter);

        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, message, hash);

        int offset = hash[^1] & 0xF;
        int code = BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7FFFFFFF;
        return (code % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>The code for the step <paramref name="steps"/> away from the current one.</summary>
    public static string Step(string base32Secret, int steps) =>
        At(base32Secret, DateTime.UtcNow.AddSeconds(steps * StepSeconds));

    /// <summary>A well-formed code the server will not accept now.</summary>
    public static string Invalid(string base32Secret)
    {
        DateTime now = DateTime.UtcNow;
        HashSet<string> accepted = [];
        for (int step = -AcceptedSteps; step <= AcceptedSteps; step++)
            accepted.Add(At(base32Secret, now.AddSeconds(step * StepSeconds)));

        for (int hours = 1; ; hours++)
        {
            string code = At(base32Secret, now.AddHours(-hours));
            if (!accepted.Contains(code))
                return code;
        }
    }

    /// <summary>
    /// Waits for the next step when fewer than ten seconds of this one remain, so a code computed now names the
    /// same step on the server when it arrives, even after a failed sign-in's one-second delay.
    /// </summary>
    public static async Task AwayFromAStepBoundaryAsync()
    {
        double intoStep = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds % StepSeconds;
        if (StepSeconds - intoStep < 10)
            await Task.Delay(TimeSpan.FromSeconds(StepSeconds - intoStep + 0.5), TestContext.Current.CancellationToken);
    }

    private static byte[] FromBase32(string text)
    {
        List<byte> bytes = [];
        int buffer = 0;
        int bits = 0;

        foreach (char c in text.TrimEnd('='))
        {
            int value = Base32Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (value < 0)
                throw new FormatException("Not base32: " + text);

            buffer = (buffer << 5) | value;
            bits += 5;

            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        return [.. bytes];
    }
}
