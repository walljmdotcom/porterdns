#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Security.OTP;

namespace DnsServerCore.Auth;

enum SignInOutcome : byte
{
    SignedIn,
    InvalidCredentials,
    InvalidTotp,
    TotpRequired,
    LockedOut,
    Disabled
}

/// <param name="User">The signed-in user, set only when <paramref name="Outcome"/> is SignedIn.</param>
/// <param name="AttemptsLeft">Failures the client address has left before it is locked out.</param>
/// <param name="RetryAfterSeconds">How long a locked-out address waits.</param>
readonly record struct SignInResult(SignInOutcome Outcome, User? User, int AttemptsLeft, int RetryAfterSeconds);

sealed partial class AuthManager
{
    public const int DefaultIdleTimeoutSeconds = 30 * 60;
    public const int MinIdleTimeoutSeconds = 60;
    public const int MaxIdleTimeoutSeconds = 7 * 24 * 60 * 60;

    const string SignInConfigFileName = "signin.config";

    // Codes from one 30-second step either side of now are accepted, so a clock off by up to a step still works.
    const int TotpStepsAccepted = 1;

    readonly ConditionalWeakTable<User, StrongBox<long>> _lastTotpSteps = new();
    readonly Lock _totpLock = new();

    int _idleTimeoutSeconds = DefaultIdleTimeoutSeconds;

    /// <summary>
    /// How long a console session lasts without a request. One value covers every user; API tokens never idle out.
    /// </summary>
    public int IdleTimeoutSeconds
    {
        get => _idleTimeoutSeconds;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, MinIdleTimeoutSeconds);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxIdleTimeoutSeconds);
            _idleTimeoutSeconds = value;
        }
    }

    /// <summary>
    /// Checks a local user's password, and their TOTP code when <paramref name="checkTotp"/> is set and they have
    /// one. Five failures from one address (one /64 for IPv6) lock it out for five minutes.
    /// </summary>
    /// <exception cref="ArgumentException">The username isn't a valid username.</exception>
    public async Task<SignInResult> SignInLocalAsync(
        string username,
        string password,
        string? totp,
        IPAddress remoteAddress,
        bool checkTotp,
        CancellationToken cancellationToken
    )
    {
        IPAddress network = GetClientNetwork(remoteAddress);

        if (IsNetworkBlocked(network) && _blockedNetworks.TryGetValue(network, out DateTime blockedUntil))
        {
            int retryAfterSeconds = (int)Math.Ceiling((blockedUntil - DateTime.UtcNow).TotalSeconds);
            return new SignInResult(SignInOutcome.LockedOut, null, 0, Math.Max(1, retryAfterSeconds));
        }

        User? user = GetUser(username);

        if ((user is null) || (user.Type is UserType.RemoteSSO or UserType.RemoteLDAP))
            return await FailSignInAsync(network, SignInOutcome.InvalidCredentials, cancellationToken);

        if (!user.PasswordHash.Equals(user.GetPasswordHashFor(password), StringComparison.Ordinal))
            return await FailSignInAsync(network, SignInOutcome.InvalidCredentials, cancellationToken);

        if (checkTotp && user.TOTPEnabled)
        {
            if (string.IsNullOrEmpty(totp))
                return new SignInResult(SignInOutcome.TotpRequired, null, 0, 0);

            if (!TryUseTotp(user, totp))
                return await FailSignInAsync(network, SignInOutcome.InvalidTotp, cancellationToken);
        }

        ResetFailedLoginAttempts(network);

        if (user.Disabled)
            return new SignInResult(SignInOutcome.Disabled, null, 0, 0);

        return new SignInResult(SignInOutcome.SignedIn, user, 0, 0);
    }

    /// <summary>
    /// Changes a signed-in local user's password after checking the current one, and ends their other sessions.
    /// API tokens keep working.
    /// </summary>
    public async Task<SignInResult> ChangeOwnPasswordAsync(
        UserSession session,
        string currentPassword,
        string newPassword,
        IPAddress remoteAddress,
        CancellationToken cancellationToken
    )
    {
        SignInResult result = await SignInLocalAsync(
            session.User.Username,
            currentPassword,
            null,
            remoteAddress,
            false,
            cancellationToken
        );

        if (result is { Outcome: SignInOutcome.SignedIn, User: User user })
        {
            user.ChangePassword(newPassword);
            EndSignedInSessions(user, session);
        }

        return result;
    }

    /// <summary>Ends every session the user signed in to, except <paramref name="keep"/>. API tokens stay.</summary>
    public void EndSignedInSessions(User user, UserSession? keep)
    {
        foreach (KeyValuePair<string, UserSession> entry in _sessions)
        {
            UserSession session = entry.Value;

            if ((session.Type == UserSessionType.ApiToken) || ReferenceEquals(session, keep))
                continue;

            if (user.Equals(session.User))
                _sessions.TryRemove(entry.Key, out _);
        }
    }

    public UserSession CreateConsoleSession(
        string tokenHash,
        User user,
        ConsoleSignInMethod signInMethod,
        IPAddress remoteAddress,
        string? userAgent
    )
    {
        if (user.Disabled)
            throw new DnsWebServiceException("User account is disabled. Please contact your administrator.");

        UserSession session = new(tokenHash, user, signInMethod, remoteAddress, userAgent);

        if (!_sessions.TryAdd(session.Token, session))
            throw new DnsWebServiceException("Error while creating session. Please try again.");

        user.LoggedInFrom(remoteAddress);

        return session;
    }

    public void LoadSignInConfig(Stream s)
    {
        lock (_saveLock)
        {
            ReadSignInConfigFrom(s);
            SaveSignInConfigFileInternal();
        }
    }

    private async Task<SignInResult> FailSignInAsync(
        IPAddress network,
        SignInOutcome outcome,
        CancellationToken cancellationToken
    )
    {
        MarkFailedLoginAttempt(network);

        if (HasLoginAttemptExceedLimit(network, MAX_LOGIN_ATTEMPTS))
            BlockNetwork(network, BLOCK_NETWORK_INTERVAL);

        int attempts = _failedLoginAttemptNetworks.TryGetValue(network, out int count) ? count : MAX_LOGIN_ATTEMPTS;

        await Task.Delay(1000, cancellationToken);

        return new SignInResult(outcome, null, Math.Max(0, MAX_LOGIN_ATTEMPTS - attempts), 0);
    }

    /// <summary>
    /// Accepts a code from the step before now, now, or the step after, once. A code from a step no later than the
    /// last one used is refused, so a used code can't be replayed and an older one can't follow a newer one.
    /// </summary>
    private bool TryUseTotp(User user, string totp)
    {
        AuthenticatorKeyUri keyUri = user.TOTPKeyUri;
        Authenticator authenticator = new(keyUri);

        DateTime now = DateTime.UtcNow;
        long nowStep = (long)Math.Floor((now - DateTime.UnixEpoch).TotalSeconds / keyUri.Period);
        long? matchedStep = null;

        for (int offset = -TotpStepsAccepted; offset <= TotpStepsAccepted; offset++)
        {
            string code = authenticator.GetTOTP(now.AddSeconds(offset * keyUri.Period));

            if (CodesMatch(code, totp))
                matchedStep = nowStep + offset;
        }

        if (matchedStep is not long step)
            return false;

        lock (_totpLock)
        {
            StrongBox<long> lastStep = _lastTotpSteps.GetValue(user, static _ => new StrongBox<long>(long.MinValue));
            if (step <= lastStep.Value)
                return false;

            lastStep.Value = step;
            return true;
        }
    }

    private static bool CodesMatch(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(
            MemoryMarshal.AsBytes(expected.AsSpan()),
            MemoryMarshal.AsBytes(actual.AsSpan())
        );

    private void LoadSignInConfigFile()
    {
        string configFile = Path.Combine(_configFolder, SignInConfigFileName);

        try
        {
            using FileStream stream = new(configFile, FileMode.Open, FileAccess.Read);
            ReadSignInConfigFrom(stream);
        }
        catch (FileNotFoundException)
        {
            // A config folder from upstream has no sign-in settings file, so the defaults apply.
        }
        catch (Exception ex)
        {
            _log.Write("DNS Server encountered an error while loading the sign-in config file: " + configFile, ex);
            throw;
        }
    }

    private void SaveSignInConfigFileInternal()
    {
        string tmpConfigFile = Path.Combine(_configFolder, "signin.tmp");
        string configFile = Path.Combine(_configFolder, SignInConfigFileName);

        using (FileStream stream = new(tmpConfigFile, FileMode.Create, FileAccess.Write))
        {
            using BinaryWriter writer = new(stream);
            writer.Write("SI"u8);
            writer.Write((byte)1); // version
            writer.Write(_idleTimeoutSeconds);
        }

        File.Move(tmpConfigFile, configFile, true);
    }

    private void ReadSignInConfigFrom(Stream s)
    {
        using BinaryReader reader = new(s, Encoding.ASCII, leaveOpen: true);

        if (!reader.ReadBytes(2).AsSpan().SequenceEqual("SI"u8))
            throw new InvalidDataException("DNS Server sign-in config file format is invalid.");

        int version = reader.ReadByte();
        if (version != 1)
            throw new InvalidDataException("DNS Server sign-in config version not supported.");

        IdleTimeoutSeconds = reader.ReadInt32();
    }
}
