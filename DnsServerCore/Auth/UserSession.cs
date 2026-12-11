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
        Web = 8,
        ScopedToken = 16
    }

    enum WebSignInMethod : byte
    {
        Unknown = 0,
        Local = 1,
        Keycloak = 2
    }

    class UserSession : IComparable<UserSession>
    {
        #region variables

        readonly string _token;
        readonly UserSessionType _type;
        readonly string _tokenName;
        readonly User _user;
        DateTime _lastSeen;
        IPAddress _lastSeenRemoteAddress;
        string _lastSeenUserAgent;
        readonly DateTime _createdAt;
        readonly WebSignInMethod _signInMethod;
        volatile TokenTerms _tokenTerms;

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
                _lastSeenUserAgent = _lastSeenUserAgent[..255];
        }

        public UserSession(string token, User user)
        {
            ArgumentNullException.ThrowIfNull(token);

            if (token.Length != 64)
                throw new ArgumentException("Token length must be 64 bytes");

            _token = token.ToLowerInvariant();
            _type = UserSessionType.ApiToken;
            _user = user;
        }

#nullable enable
        /// <summary>
        /// A web UI session, keyed by the hash of the ID in its cookie so the stored key can't sign anyone in.
        /// </summary>
        public UserSession(
            string tokenHash,
            User user,
            WebSignInMethod signInMethod,
            IPAddress remoteAddress,
            string? userAgent
        )
            : this(UserSessionType.Web, null, user, remoteAddress, userAgent)
        {
            if (tokenHash.Length != 64)
                throw new ArgumentException("A web UI session key must be 64 hex characters.", nameof(tokenHash));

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
            _user = maker;
            _createdAt = DateTime.UtcNow;
            _lastSeen = DateTime.UnixEpoch;
            _lastSeenRemoteAddress = IPAddress.Any;
            _tokenTerms = TokenTerms.Of(name, permissions, expiresAt);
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
            _user = user;
            _lastSeen = row.LastSeenAt.UtcDateTime;
            _lastSeenRemoteAddress = row.LastSeenAddress;
            _lastSeenUserAgent = row.LastSeenUserAgent;
            _createdAt = row.CreatedAt?.UtcDateTime ?? default;
            _signInMethod = (WebSignInMethod)row.SignInMethod;

            if (_type == UserSessionType.ScopedToken)
            {
                _tokenTerms = TokenTerms.Of(
                    row.Name ?? "",
                    tokenPermissions ?? new Dictionary<PermissionSection, PermissionFlag>(),
                    row.ExpiresAt?.UtcDateTime
                );
            }
            else
                _tokenName = row.Name;
        }

        /// <summary>Whether porter.db keeps when this session started: web UI sessions and /api/v1 tokens.</summary>
        internal bool RecordsCreatedAt => _type is UserSessionType.Web or UserSessionType.ScopedToken;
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
                        _signInMethod = (WebSignInMethod)bR.ReadByte();
                    }
                    else if (version == 3)
                    {
                        _createdAt = bR.BaseStream.ReadDateTime();

                        DateTime? expiresAt = null;
                        if (bR.ReadBoolean())
                            expiresAt = bR.BaseStream.ReadDateTime();

                        int count = bR.ReadByte();
                        Dictionary<PermissionSection, PermissionFlag> permissions = new(count);

                        for (int i = 0; i < count; i++)
                            permissions[(PermissionSection)bR.ReadByte()] = (PermissionFlag)bR.ReadByte();

                        _tokenTerms = TokenTerms.Of(_tokenName ?? "", permissions, expiresAt);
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
                _lastSeenUserAgent = _lastSeenUserAgent[..255];
        }

        /// <param name="webIdleTimeoutSeconds">
        /// The sign-in settings' idle timeout, which web UI sessions use in place of the user's own timeout.
        /// </param>
        public bool HasExpired(int webIdleTimeoutSeconds)
        {
            if (_user is null)
                return true;

            switch (_type)
            {
                case UserSessionType.Standard:
                    if (_user.SessionTimeoutSeconds == 0)
                        return false;

                    return _lastSeen.AddSeconds(_user.SessionTimeoutSeconds) < DateTime.UtcNow;

                case UserSessionType.Web:
                    return _lastSeen.AddSeconds(webIdleTimeoutSeconds) < DateTime.UtcNow;

                case UserSessionType.ApiToken:
                    return false;

                case UserSessionType.ScopedToken:
                    return (_tokenTerms.ExpiresAt is DateTime expiresAt) && (expiresAt <= DateTime.UtcNow);

                default:
                    return true;
            }
        }

        public void WriteTo(BinaryWriter bW)
        {
            // Only web UI sessions use version 2 and only /api/v1 tokens version 3, so a config with neither still
            // reads in upstream's server.
            bool isWeb = _type == UserSessionType.Web;
            bool isScopedToken = _type == UserSessionType.ScopedToken;

            bW.Write(isWeb ? (byte)2 : isScopedToken ? (byte)3 : (byte)1);
            bW.BaseStream.WriteShortString(_token);
            bW.Write((byte)_type);

            TokenTerms terms = _tokenTerms;
            string tokenName = terms is null ? _tokenName : terms.Name;

            if (tokenName is null)
                bW.Write((byte)0);
            else
                bW.BaseStream.WriteShortString(tokenName);

            bW.BaseStream.WriteShortString(_user.Username);
            bW.BaseStream.WriteDateTime(_lastSeen);
            _lastSeenRemoteAddress.WriteTo(bW);

            if (_lastSeenUserAgent is null)
                bW.Write((byte)0);
            else
                bW.BaseStream.WriteShortString(_lastSeenUserAgent);

            if (isWeb)
            {
                bW.BaseStream.WriteDateTime(_createdAt);
                bW.Write((byte)_signInMethod);
            }
            else if (isScopedToken)
            {
                bW.BaseStream.WriteDateTime(_createdAt);
                bW.Write(terms.ExpiresAt is not null);

                if (terms.ExpiresAt is DateTime expiresAt)
                    bW.BaseStream.WriteDateTime(expiresAt);

                bW.Write(Convert.ToByte(terms.Permissions.Count));

                foreach (KeyValuePair<PermissionSection, PermissionFlag> permission in terms.Permissions)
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

            return _tokenTerms.Permissions.TryGetValue(section, out PermissionFlag flags) && flags.HasFlag(flag);
        }

#nullable enable
        /// <summary>
        /// Gives an /api/v1 token a new name, permission set, and expiry, all at once, so a request using the token
        /// sees either the old three or the new three. The token's next request holds the new set.
        /// </summary>
        /// <exception cref="InvalidOperationException">This isn't an /api/v1 token.</exception>
        public void ReplaceTokenTerms(
            string name,
            IReadOnlyDictionary<PermissionSection, PermissionFlag> permissions,
            DateTime? expiresAt
        )
        {
            if (_type != UserSessionType.ScopedToken)
                throw new InvalidOperationException("Only an /api/v1 token has terms to replace.");

            if (name.Length is 0 or > 255)
                throw new ArgumentOutOfRangeException(nameof(name), "A token name must be 1 to 255 characters.");

            _tokenTerms = TokenTerms.Of(name, permissions, expiresAt);
        }
#nullable restore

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
        { get { return _tokenTerms is TokenTerms terms ? terms.Name : _tokenName; } }

        public User User
        { get { return _user; } }

        public DateTime LastSeen
        { get { return _lastSeen; } }

        public IPAddress LastSeenRemoteAddress
        { get { return _lastSeenRemoteAddress; } }

        public string LastSeenUserAgent
        { get { return _lastSeenUserAgent; } }

        /// <summary>When a web UI session signed in. Other sessions don't record it.</summary>
        public DateTime CreatedAt
        { get { return _createdAt; } }

        public WebSignInMethod SignInMethod
        { get { return _signInMethod; } }

        /// <summary>When an /api/v1 token stops working, or null when it doesn't expire.</summary>
        public DateTime? ExpiresAt
        { get { return _tokenTerms?.ExpiresAt; } }

        /// <summary>An /api/v1 token's own permission set, or null for every other kind of session.</summary>
        public IReadOnlyDictionary<PermissionSection, PermissionFlag> TokenPermissions
        { get { return _tokenTerms?.Permissions; } }

#nullable enable
        /// <summary>
        /// An /api/v1 token's name, permission set, and expiry, read together so an edit can't land between them, or
        /// null for every other kind of session.
        /// </summary>
        public TokenTerms? Terms
        { get { return _tokenTerms; } }
#nullable restore

        /// <summary>Whether an /api/v1 token has been used since it was made.</summary>
        public bool HasBeenUsed
        { get { return _lastSeen > DateTime.UnixEpoch; } }

        #endregion
    }

#nullable enable
    /// <summary>
    /// What an /api/v1 token's maker or an admin can change about it. It's replaced whole, never changed in place, so
    /// a reader on another thread can't see an expiry or permission set half written.
    /// </summary>
    sealed record TokenTerms(
        string Name,
        IReadOnlyDictionary<PermissionSection, PermissionFlag> Permissions,
        DateTime? ExpiresAt
    )
    {
        /// <summary>Terms holding their own copy of <paramref name="permissions"/>, with the expiry in UTC.</summary>
        public static TokenTerms Of(
            string name,
            IReadOnlyDictionary<PermissionSection, PermissionFlag> permissions,
            DateTime? expiresAt
        ) =>
            new(name, new Dictionary<PermissionSection, PermissionFlag>(permissions), expiresAt?.ToUniversalTime());
    }
#nullable restore
}
