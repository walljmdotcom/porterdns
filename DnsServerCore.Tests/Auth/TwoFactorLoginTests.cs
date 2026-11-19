using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// Two-factor sign-in with a time-based one-time password (TOTP) over the web service's HTTP API.
/// Each code is computed in the test from the secret the server hands out.
/// </summary>
public sealed class TwoFactorLoginTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public TwoFactorLoginTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task OnceEnabled_IsRequiredAtLogin()
    {
        string user = await _web.CreateUserAsync("totp-required");
        string secret = await EnableTwoFactorAsync(user);

        ApiReply withoutCode = await _web.LoginAsync(user, WebServiceHarness.UserPassword);
        ApiReply withCode = await _web.LoginAsync(
            user,
            WebServiceHarness.UserPassword,
            Totp.At(secret, DateTime.UtcNow)
        );

        Assert.Equal("2fa-required", withoutCode.Status);
        Assert.Equal(
            "A time-based one-time password (TOTP) is required for user: totp-required",
            withoutCode.ErrorMessage
        );
        withCode.EnsureOk();
        Assert.True(withCode.Root.GetProperty("totpEnabled").GetBoolean());
    }

    [Fact]
    public async Task InitAfterEnabling_GivesNoNewSecret()
    {
        string user = await _web.CreateUserAsync("totp-init-again");
        string secret = await EnableTwoFactorAsync(user);
        string token = (await _web.LoginAsync(user, WebServiceHarness.UserPassword, Totp.At(secret, DateTime.UtcNow)))
            .EnsureOk()
            .Token;

        ApiReply init = (await _web.CallAsync("/api/user/2fa/init", token)).EnsureOk();

        Assert.True(init.Response.GetProperty("totpEnabled").GetBoolean());
        Assert.False(init.Response.TryGetProperty("secret", out _));
    }

    [Fact]
    public async Task WrongCode_IsRefused()
    {
        string user = await _web.CreateUserAsync("totp-wrong");
        string secret = await EnableTwoFactorAsync(user);

        ApiReply login = await _web.LoginAsync(user, WebServiceHarness.UserPassword, Totp.Invalid(secret), Client(1));

        login.AssertError("Invalid time-based one-time password (TOTP) was attempted for user: totp-wrong");
    }

    [Fact]
    public async Task RightCodeWithAWrongPassword_IsRefused()
    {
        string user = await _web.CreateUserAsync("totp-wrong-password");
        string secret = await EnableTwoFactorAsync(user);

        ApiReply login = await _web.LoginAsync(user, "not-the-password", Totp.At(secret, DateTime.UtcNow), Client(2));

        login.AssertError("Invalid username or password for user: totp-wrong-password");
    }

    [Fact]
    public async Task EnableWithAWrongCode_LeavesItOff()
    {
        string user = await _web.CreateUserAsync("totp-enable-wrong");
        string token = await _web.SignInAsync(user);
        string secret = Secret((await _web.CallAsync("/api/user/2fa/init", token)).EnsureOk());

        ApiReply enable = await _web.CallAsync("/api/user/2fa/enable", token, ("totp", Totp.Invalid(secret)));

        enable.AssertError("Invalid time-based one-time password (TOTP) was attempted for user: totp-enable-wrong");
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword)).EnsureOk();
    }

    /// <summary>
    /// The server keeps no record of used codes and accepts codes up to ten 30-second steps either
    /// side of now, so a code works again and a code from four and a half minutes ago works.
    /// </summary>
    [Fact]
    public async Task AcceptsAUsedCodeAndCodesFromMinutesAgo_RecordsCurrentBehavior()
    {
        string user = await _web.CreateUserAsync("totp-replay");
        string secret = await EnableTwoFactorAsync(user);
        string code = Totp.At(secret, DateTime.UtcNow);

        (await _web.LoginAsync(user, WebServiceHarness.UserPassword, code)).EnsureOk();
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword, code)).EnsureOk();
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword, Totp.At(secret, DateTime.UtcNow.AddSeconds(-270))))
            .EnsureOk();
    }

    [Fact]
    public async Task AnAdminCanTurnItOffButNotOn()
    {
        string user = await _web.CreateUserAsync("totp-admin");
        await EnableTwoFactorAsync(user);

        (await _web.SetUserAsync(user, ("totpEnabled", "false"))).EnsureOk();
        ApiReply login = await _web.LoginAsync(user, WebServiceHarness.UserPassword);
        ApiReply turnOn = await _web.SetUserAsync(user, ("totpEnabled", "true"));

        login.EnsureOk();
        Assert.False(login.Root.GetProperty("totpEnabled").GetBoolean());
        turnOn.AssertError("Time-based one-time password (TOTP) can be enabled only by the user themselves.");
    }

    private static IPAddress Client(int host) =>
        IPAddress.Parse("198.51.100." + host.ToString(CultureInfo.InvariantCulture));

    private static string Secret(ApiReply init) =>
        init.Response.GetProperty("secret").GetString() ?? throw new InvalidOperationException("No secret.");

    /// <summary>Turns on two-factor sign-in for a user and returns the shared secret.</summary>
    private async Task<string> EnableTwoFactorAsync(string user)
    {
        string token = await _web.SignInAsync(user);

        ApiReply init = (await _web.CallAsync("/api/user/2fa/init", token)).EnsureOk();
        Assert.False(init.Response.GetProperty("totpEnabled").GetBoolean());
        string secret = Secret(init);

        (await _web.CallAsync("/api/user/2fa/enable", token, ("totp", Totp.At(secret, DateTime.UtcNow)))).EnsureOk();
        return secret;
    }
}

/// <summary>
/// RFC 6238 codes with the defaults authenticator apps use: HMAC-SHA1, six digits, 30-second steps.
/// Written apart from the server's own code, so a test fails if the server stops matching the RFC.
/// </summary>
file static class Totp
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int StepSeconds = 30;

    // The server accepts ten steps either side of now; one more covers a step boundary mid-test.
    private const int AcceptedSteps = 11;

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
