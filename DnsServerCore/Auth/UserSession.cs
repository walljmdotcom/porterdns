/*
Technitium DNS Server
Copyright (C) 2026  Shreyas Zare (shreyas@technitium.com)

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <http://www.gnu.org/licenses/>.

*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Auth
{
    enum UserSessionType : byte
    {
        Unknown = 0,
        Standard = 1,
        ApiToken = 2,
        SingleUse = 4,
        Console = 8,
        ScopedToken = 16
    }

    enum ConsoleSignInMethod : byte
    {
        Unknown = 0,
        Local = 1,
        Keycloak = 2
    }

    class UserSession : IComparable<UserSession>
    {
        #region variables

        readonly string _token;
        UserSessionType _type;
        readonly string _tokenName;
        readonly User _user;
        DateTime _lastSeen;
        IPAddress _lastSeenRemoteAddress;
        string _lastSeenUserAgent;
        readonly DateTime _createdAt;
        readonly ConsoleSignInMethod _signInMethod;
        readonly DateTime? _expiresAt;
        readonly IReadOnlyDictionary<PermissionSection, PermissionFlag> _tokenPermissions;

        #endregion

        #region constructor

        public UserSession(UserSessionType type, string tokenName, User user, IPAddress remoteAddress, string lastSeenUserAgent)
        {
            if ((tokenName is not null) && (tokenName.Length > 255))
                throw new ArgumentOutOfRangeException(nameof(tokenName), "Token name length cannot exceed 255 characters.");

            if (remoteAddress.IsIPv4MappedToIPv6)
                remoteAddress = remoteAddress.MapToIPv4();

            Span<byte> tokenBytes = stackalloc byte[32];
            RandomNumberGenerator.Fill(tokenBytes);
            _token = Convert.ToHexString(tokenBytes).ToLowerInvariant();

            _type = type;
            _tokenName = tokenName;
            _user = user;
            _lastSeen = DateTime.UtcNow;
            _lastSeenRemoteAddress = remoteAddress;
            _lastSeenUserAgent = lastSeenUserAgent;

            if ((_lastSeenUserAgent is not null) && (_lastSeenUserAgent.Length > 255))
                _lastSeenUserAgent = _lastSeenUserAgent.Substring(0, 255);
        }

        public UserSession(string token, User user)
        {
            if (token is null)
                throw new ArgumentNullException(nameof(token));

            if (token.Length != 64)
                throw new ArgumentException("Token length must be 64 bytes");

            _token = token.ToLowerInvariant();
            _type = UserSessionType.ApiToken;
            _user = user;
        }

#nullable enable
        /// <summary>
        /// A console session, keyed by the hash of the ID in its cookie so the stored key can't sign anyone in.
        /// </summary>
        public UserSession(
            string tokenHash,
            User user,
            ConsoleSignInMethod signInMethod,
            IPAddress remoteAddress,
            string? userAgent
        )
            : this(UserSessionType.Console, null, user, remoteAddress, userAgent)
        {
            if (tokenHash.Length != 64)
                throw new ArgumentException("A console session key must be 64 hex characters.", nameof(tokenHash));

            _token = tokenHash;
            _createdAt = _lastSeen;
            _signInMethod = signInMethod;
        }

        /// <summary>
        /// An /api/v1 token, keyed by the hash of its secret. It holds at most <paramref name="permissions"/>, and
        /// never more than its maker holds at the time of use. It reads as unused until <see cref="UpdateLastSeen"/>.
        /// </summary>
        public UserSession(
            string tokenHash,
            string name,
            User maker,
            IReadOnlyDictionary<PermissionSection, PermissionFlag> permissions,
            DateTime? expiresAt
        )
        {
            if (tokenHash.Length != 64)
                throw new ArgumentException("A token key must be 64 hex characters.", nameof(tokenHash));

            if (name.Length is 0 or > 255)
                throw new ArgumentOutOfRangeException(nameof(name), "A token name must be 1 to 255 characters.");

            _token = tokenHash;
            _type = UserSessionType.ScopedToken;
            _tokenName = name;
            _user = maker;
            _createdAt = DateTime.UtcNow;
            _lastSeen = DateTime.UnixEpoch;
            _lastSeenRemoteAddress = IPAddress.Any;
            _expiresAt = expiresAt?.ToUniversalTime();
            _tokenPermissions = new Dictionary<PermissionSection, PermissionFlag>(permissions);
        }

        /// <summary>A session or token as porter.db stores it.</summary>
        /// <param name="tokenPermissions">An /api/v1 token's own permission set; null for every other kind.</param>
        internal UserSession(
            SessionRow row,
            User user,
            IReadOnlyDictionary<PermissionSection, PermissionFlag>? tokenPermissions
        )
        {
            _token = row.Token;
            _type = (UserSessionType)row.Type;
            _tokenName = row.Name;
            _user = user;
            _lastSeen = row.LastSeenAt.UtcDateTime;
            _lastSeenRemoteAddress = row.LastSeenAddress;
            _lastSeenUserAgent = row.LastSeenUserAgent;
            _createdAt = row.CreatedAt?.UtcDateTime ?? default;
            _signInMethod = (ConsoleSignInMethod)row.SignInMethod;
            _expiresAt = row.ExpiresAt?.UtcDateTime;
            _tokenPermissions = tokenPermissions;
        }

        /// <summary>Whether porter.db keeps when this session started: console sessions and /api/v1 tokens.</summary>
        internal bool RecordsCreatedAt => _type is UserSessionType.Console or UserSessionType.ScopedToken;
#nullable restore

        public UserSession(BinaryReader bR, IReadOnlyDictionary<string, User> users)
        {
            int version = bR.ReadByte();
            switch (version)
            {
                case 1:
                case 2:
                case 3:
                    _token = bR.BaseStream.ReadShortString();
                    _type = (UserSessionType)bR.ReadByte();

                    _tokenName = bR.BaseStream.ReadShortString();
                    if (_tokenName.Length == 0)
                        _tokenName = null;

                    users.TryGetValue(bR.BaseStream.ReadShortString().ToLowerInvariant(), out _user);

                    _lastSeen = bR.BaseStream.ReadDateTime();
                    _lastSeenRemoteAddress = IPAddressExtensions.ReadFrom(bR);

                    _lastSeenUserAgent = bR.BaseStream.ReadShortString();
                    if (_lastSeenUserAgent.Length == 0)
                        _lastSeenUserAgent = null;

                    if (version == 2)
                    {
                        _createdAt = bR.BaseStream.ReadDateTime();
                        _signInMethod = (ConsoleSignInMethod)bR.ReadByte();
                    }
                    else if (version == 3)
                    {
                        _createdAt = bR.BaseStream.ReadDateTime();

                        if (bR.ReadBoolean())
                            _expiresAt = bR.BaseStream.ReadDateTime();

                        int count = bR.ReadByte();
                        Dictionary<PermissionSection, PermissionFlag> permissions = new(count);

                        for (int i = 0; i < count; i++)
                            permissions[(PermissionSection)bR.ReadByte()] = (PermissionFlag)bR.ReadByte();

                        _tokenPermissions = permissions;
                    }

                    break;

                default:
                    throw new InvalidDataException("Invalid data or version not supported.");
            }
        }

        #endregion

        #region public

        public void UpdateLastSeen(IPAddress remoteAddress, string lastSeenUserAgent)
        {
            if (remoteAddress.IsIPv4MappedToIPv6)
                remoteAddress = remoteAddress.MapToIPv4();

            _lastSeen = DateTime.UtcNow;
            _lastSeenRemoteAddress = remoteAddress;
            _lastSeenUserAgent = lastSeenUserAgent;

            if ((_lastSeenUserAgent is not null) && (_lastSeenUserAgent.Length > 255))
                _lastSeenUserAgent = _lastSeenUserAgent.Substring(0, 255);
        }

        /// <param name="consoleIdleTimeoutSeconds">
        /// The sign-in settings' idle timeout, which console sessions use in place of the user's own timeout.
        /// </param>
        public bool HasExpired(int consoleIdleTimeoutSeconds)
        {
            if (_user is null)
                return true;

            switch (_type)
            {
                case UserSessionType.Standard:
                    if (_user.SessionTimeoutSeconds == 0)
                        return false;

                    return _lastSeen.AddSeconds(_user.SessionTimeoutSeconds) < DateTime.UtcNow;

                case UserSessionType.Console:
                    return _lastSeen.AddSeconds(consoleIdleTimeoutSeconds) < DateTime.UtcNow;

                case UserSessionType.ApiToken:
                    return false;

                case UserSessionType.ScopedToken:
                    return (_expiresAt is DateTime expiresAt) && (expiresAt <= DateTime.UtcNow);

                default:
                    return true;
            }
        }

        public void WriteTo(BinaryWriter bW)
        {
            // Only console sessions use version 2 and only /api/v1 tokens version 3, so a config with neither still
            // reads in upstream's server.
            bool isConsole = _type == UserSessionType.Console;
            bool isScopedToken = _type == UserSessionType.ScopedToken;

            bW.Write(isConsole ? (byte)2 : isScopedToken ? (byte)3 : (byte)1);
            bW.BaseStream.WriteShortString(_token);
            bW.Write((byte)_type);

            if (_tokenName is null)
                bW.Write((byte)0);
            else
                bW.BaseStream.WriteShortString(_tokenName);

            bW.BaseStream.WriteShortString(_user.Username);
            bW.BaseStream.WriteDateTime(_lastSeen);
            _lastSeenRemoteAddress.WriteTo(bW);

            if (_lastSeenUserAgent is null)
                bW.Write((byte)0);
            else
                bW.BaseStream.WriteShortString(_lastSeenUserAgent);

            if (isConsole)
            {
                bW.BaseStream.WriteDateTime(_createdAt);
                bW.Write((byte)_signInMethod);
            }
            else if (isScopedToken)
            {
                bW.BaseStream.WriteDateTime(_createdAt);
                bW.Write(_expiresAt is not null);

                if (_expiresAt is DateTime expiresAt)
                    bW.BaseStream.WriteDateTime(expiresAt);

                bW.Write(Convert.ToByte(_tokenPermissions.Count));

                foreach (KeyValuePair<PermissionSection, PermissionFlag> permission in _tokenPermissions)
                {
                    bW.Write((byte)permission.Key);
                    bW.Write((byte)permission.Value);
                }
            }
        }

        /// <summary>
        /// Whether an /api/v1 token's own set holds <paramref name="flag"/> on <paramref name="section"/>. Every other
        /// kind of session holds whatever its user holds.
        /// </summary>
        public bool TokenAllows(PermissionSection section, PermissionFlag flag)
        {
            if (_type != UserSessionType.ScopedToken)
                return true;

            return _tokenPermissions.TryGetValue(section, out PermissionFlag flags) && flags.HasFlag(flag);
        }

        public int CompareTo(UserSession other)
        {
            return other._lastSeen.CompareTo(_lastSeen);
        }

        #endregion

        #region properties

        public string Token
        { get { return _token; } }

        public UserSessionType Type
        { get { return _type; } }

        public string TokenName
        { get { return _tokenName; } }

        public User User
        { get { return _user; } }

        public DateTime LastSeen
        { get { return _lastSeen; } }

        public IPAddress LastSeenRemoteAddress
        { get { return _lastSeenRemoteAddress; } }

        public string LastSeenUserAgent
        { get { return _lastSeenUserAgent; } }

        /// <summary>When a console session signed in. Other sessions don't record it.</summary>
        public DateTime CreatedAt
        { get { return _createdAt; } }

        public ConsoleSignInMethod SignInMethod
        { get { return _signInMethod; } }

        /// <summary>When an /api/v1 token stops working, or null when it doesn't expire.</summary>
        public DateTime? ExpiresAt
        { get { return _expiresAt; } }

        /// <summary>An /api/v1 token's own permission set.</summary>
        public IReadOnlyDictionary<PermissionSection, PermissionFlag> TokenPermissions
        { get { return _tokenPermissions; } }

        /// <summary>Whether an /api/v1 token has been used since it was made.</summary>
        public bool HasBeenUsed
        { get { return _lastSeen > DateTime.UnixEpoch; } }

        #endregion
    }
}
