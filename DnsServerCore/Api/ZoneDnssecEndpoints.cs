#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Dnssec;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="Type">ksk or zsk.</param>
/// <param name="KeySize">Bits, for RSA keys; null for the others.</param>
/// <param name="State">generated, published, ready, active, retired, dead, removed, or revoked.</param>
/// <param name="Retiring">Set to retire once its successor takes over.</param>
/// <param name="RolloverDays">ZSKs: days after activation that a successor is made; 0 for never.</param>
/// <param name="NextStateAt">When a published or retired key moves on, or null.</param>
internal sealed record DnssecKeyResponse(
    int KeyTag,
    string Type,
    string Algorithm,
    int? KeySize,
    string State,
    bool Retiring,
    int RolloverDays,
    DateTime StateChangedAt,
    DateTime? NextStateAt,
    DateTime? NextRolloverAt
);

/// <param name="Status">unsigned, nsec, or nsec3.</param>
/// <param name="Keys">The zone's private keys; empty for zones other than primary.</param>
internal sealed record DnssecResponse(
    string Status,
    int? Nsec3Iterations,
    int? Nsec3SaltLength,
    uint? DnskeyTtl,
    IReadOnlyList<DnssecKeyResponse> Keys
);

/// <param name="Proof">nsec (the default) or nsec3.</param>
/// <param name="KskPem">A PEM private key to sign with instead of a new KSK.</param>
internal sealed record DnssecSignRequest(
    string? Algorithm,
    long? KeySize,
    string? Proof,
    long? Nsec3Iterations,
    long? Nsec3SaltLength,
    long? ZskRolloverDays,
    long? DnskeyTtl,
    string? KskPem,
    string? ZskPem
);

internal sealed record DnssecPropertiesRequest(
    string? Proof,
    long? Nsec3Iterations,
    long? Nsec3SaltLength,
    long? DnskeyTtl
);

/// <param name="Type">ksk or zsk.</param>
/// <param name="Pem">A PEM private key to add instead of generating one.</param>
internal sealed record DnssecKeyRequest(
    string? Type,
    string? Algorithm,
    long? KeySize,
    long? RolloverDays,
    string? Pem
);

internal sealed record DnssecKeyUpdateRequest(long? RolloverDays);

/// <param name="Record">The DS record's data as the parent zone's file would hold it.</param>
internal sealed record DsDigestResponse(string DigestType, string Digest, string Record);

/// <param name="State">The KSK's state, or null for a key this server holds no private key for.</param>
internal sealed record DsKeyResponse(
    int KeyTag,
    string Algorithm,
    string? State,
    bool Retiring,
    string PublicKey,
    IReadOnlyList<DsDigestResponse> Digests
);

/// <summary>
/// DNSSEC under /api/v1/zones/{name}/dnssec. Reading the status and DS records needs view on the zone. Every change
/// needs delete on the zone, as upstream asks, since a wrong one takes the zone off the internet for validating
/// resolvers. Only primary zones are signed here.
/// </summary>
internal sealed class ZoneDnssecEndpoints
{
    private const int MaxNsec3Iterations = 50;
    private const int MaxNsec3SaltLength = 32;
    private const int MaxZskRolloverDays = 365;
    private const int DefaultZskRolloverDays = 30;
    private const uint DefaultDnskeyTtl = 3600;

    private const string Refused = "The zone refused the change in its current DNSSEC state.";

    private readonly IApiHost _host;

    private ZoneDnssecEndpoints(IApiHost host)
    {
        _host = host;
    }

    private AuthZoneManager Zones => _host.DnsServer.AuthZoneManager;

    public static void Map(RouteGroupBuilder zones, IApiHost host)
    {
        ZoneDnssecEndpoints endpoints = new(host);
        zones.MapGet("/{name}/dnssec", endpoints.Get);
        zones.MapPut("/{name}/dnssec", endpoints.ReplaceAsync);
        zones.MapPost("/{name}/dnssec/sign", endpoints.SignAsync);
        zones.MapPost("/{name}/dnssec/unsign", endpoints.UnsignAsync);
        zones.MapGet("/{name}/dnssec/ds", endpoints.DelegationSigners);
        zones.MapPost("/{name}/dnssec/keys", endpoints.AddKeyAsync);
        zones.MapPost("/{name}/dnssec/keys/publish", endpoints.PublishAsync);
        zones.MapPatch("/{name}/dnssec/keys/{keyTag}", endpoints.UpdateKeyAsync);
        zones.MapDelete("/{name}/dnssec/keys/{keyTag}", endpoints.DeleteKeyAsync);
        zones.MapPost("/{name}/dnssec/keys/{keyTag}/activate", endpoints.ActivateAsync);
        zones.MapPost("/{name}/dnssec/keys/{keyTag}/rollover", endpoints.RolloverAsync);
        zones.MapPost("/{name}/dnssec/keys/{keyTag}/retire", endpoints.RetireAsync);
    }

    private IResult Get(HttpContext context, string name) =>
        ApiJson.Ok(Describe(ZoneAccess.Require(_host, context, name, PermissionFlag.View)));

    private async Task<IResult> SignAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = RequirePrimary(context, name);
        DnssecSignRequest body = await ApiJson.ReadBodyAsync<DnssecSignRequest>(context.Request, cancellationToken);
        FieldErrors errors = new();

        DnssecAlgorithm algorithm = ReadAlgorithm(body.Algorithm, body.KeySize, "algorithm", "keySize", errors);
        (bool nsec3, ushort iterations, byte saltLength) = ReadProof(
            body.Proof ?? "nsec",
            body.Nsec3Iterations,
            body.Nsec3SaltLength,
            errors
        );
        ushort rolloverDays = (ushort)errors.Number(
            body.ZskRolloverDays ?? DefaultZskRolloverDays,
            "zskRolloverDays",
            0,
            MaxZskRolloverDays
        );
        uint dnskeyTtl = errors.Ttl(body.DnskeyTtl ?? DefaultDnskeyTtl, "dnskeyTtl");

        if (errors.Any)
            return errors.ToProblem();

        if (zone.ApexZone.DnssecStatus != AuthZoneDnssecStatus.Unsigned)
            return ApiProblem.Conflict("The zone is signed. Unsign it first, or change its keys.");

        DnssecPrivateKey? ksk = MakeKey(
            algorithm,
            DnssecPrivateKeyType.KeySigningKey,
            body.KeySize,
            body.KskPem,
            "kskPem",
            errors
        );
        DnssecPrivateKey? zsk = MakeKey(
            algorithm,
            DnssecPrivateKeyType.ZoneSigningKey,
            body.KeySize,
            body.ZskPem,
            "zskPem",
            errors
        );

        if (errors.Any || (ksk is null) || (zsk is null))
            return errors.ToProblem();

        zsk.RolloverDays = rolloverDays;
        Apply(
            context,
            zone,
            () => Zones.SignPrimaryZone(zone.Name, ksk, zsk, dnskeyTtl, nsec3, iterations, saltLength)
        );

        return await DoneAsync(
            context,
            zone,
            "signed with " + RecordDataCodec.EnumName(algorithm) + (nsec3 ? " and NSEC3" : "")
        );
    }

    private async Task<IResult> UnsignAsync(HttpContext context, string name)
    {
        AuthZoneInfo zone = RequireSigned(context, name);
        Apply(context, zone, () => Zones.UnsignPrimaryZone(zone.Name));
        return await DoneAsync(context, zone, "unsigned");
    }

    /// <summary>Changes the proof of non-existence, its NSEC3 parameters, and the DNSKEY TTL.</summary>
    private async Task<IResult> ReplaceAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = RequirePrimary(context, name);
        DnssecPropertiesRequest body =
            await ApiJson.ReadBodyAsync<DnssecPropertiesRequest>(context.Request, cancellationToken);
        FieldErrors errors = new();

        if (body.Proof is null)
            errors.Add("proof", FieldErrors.Required);

        (bool nsec3, ushort iterations, byte saltLength) = ReadProof(
            body.Proof ?? "nsec",
            body.Nsec3Iterations,
            body.Nsec3SaltLength,
            errors
        );

        uint dnskeyTtl = 0;
        if (body.DnskeyTtl is null)
            errors.Add("dnskeyTtl", FieldErrors.Required);
        else
            dnskeyTtl = errors.Ttl(body.DnskeyTtl, "dnskeyTtl");

        if (errors.Any)
            return errors.ToProblem();

        AuthZoneDnssecStatus status = zone.ApexZone.DnssecStatus;
        if (status == AuthZoneDnssecStatus.Unsigned)
            return ApiProblem.Conflict("The zone isn't signed. Sign it first.");

        if ((DnskeyTtlOf(zone) != dnskeyTtl) && KeysOf(zone).Any(static key =>
            key.State is not (DnssecPrivateKeyState.Ready or DnssecPrivateKeyState.Active)))
        {
            return ApiProblem.Conflict("The DNSKEY TTL can change only once every key is ready or active.");
        }

        bool wasNsec3 = status == AuthZoneDnssecStatus.SignedWithNSEC3;
        Apply(context, zone, () =>
        {
            if (nsec3 && !wasNsec3)
            {
                Zones.ConvertPrimaryZoneToNSEC3(zone.Name, iterations, saltLength);
            }
            else if (!nsec3 && wasNsec3)
            {
                Zones.ConvertPrimaryZoneToNSEC(zone.Name);
            }
            else if (nsec3 && ((Nsec3ParamOf(zone) is not DnsNSEC3PARAMRecordData param)
                || (param.Iterations != iterations) || (param.Salt.Length != saltLength)))
            {
                Zones.UpdatePrimaryZoneNSEC3Parameters(zone.Name, iterations, saltLength);
            }

            if (DnskeyTtlOf(zone) != dnskeyTtl)
                Zones.UpdatePrimaryZoneDnsKeyTtl(zone.Name, dnskeyTtl);
        });

        return await DoneAsync(context, zone, "DNSSEC properties were changed");
    }

    private IResult DelegationSigners(HttpContext context, string name)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.View);
        if (zone.ApexZone.DnssecStatus == AuthZoneDnssecStatus.Unsigned)
            return ApiProblem.Conflict("The zone isn't signed, so it has no DS records to give its parent.");

        Dictionary<ushort, DnssecPrivateKey> keys = KeysOf(zone)
            .Where(static key => key.KeyType == DnssecPrivateKeyType.KeySigningKey)
            .ToDictionary(static key => key.KeyTag);

        List<DsKeyResponse> items = [];
        foreach (DnsResourceRecord record in zone.ApexZone.GetRecords(DnsResourceRecordType.DNSKEY))
        {
            if (record.RDATA is not DnsDNSKEYRecordData dnskey
                || !dnskey.Flags.HasFlag(DnsDnsKeyFlag.SecureEntryPoint))
            {
                continue;
            }

            keys.TryGetValue(dnskey.ComputedKeyTag, out DnssecPrivateKey? key);
            items.Add(new DsKeyResponse(
                dnskey.ComputedKeyTag,
                RecordDataCodec.EnumName(dnskey.Algorithm),
                key is null ? null : StateName(key.State),
                key?.IsRetiring ?? false,
                dnskey.PublicKey.ToString(),
                [
                    Digest(record.Name, dnskey, DnssecDigestType.SHA256),
                    Digest(record.Name, dnskey, DnssecDigestType.SHA384),
                ]
            ));
        }

        return ApiJson.Ok(new ItemsResponse<DsKeyResponse>(items));
    }

    private async Task<IResult> AddKeyAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = RequirePrimary(context, name);
        DnssecKeyRequest body = await ApiJson.ReadBodyAsync<DnssecKeyRequest>(context.Request, cancellationToken);
        FieldErrors errors = new();

        DnssecPrivateKeyType type = body.Type switch
        {
            "ksk" => DnssecPrivateKeyType.KeySigningKey,
            "zsk" => DnssecPrivateKeyType.ZoneSigningKey,
            null => Invalid(errors, "type", FieldErrors.Required),
            _ => Invalid(errors, "type", "Must be ksk or zsk."),
        };

        DnssecAlgorithm algorithm = ReadAlgorithm(body.Algorithm, body.KeySize, "algorithm", "keySize", errors);
        ushort rolloverDays = ReadRolloverDays(type, body.RolloverDays, errors);
        if (errors.Any)
            return errors.ToProblem();

        if (zone.ApexZone.DnssecStatus == AuthZoneDnssecStatus.Unsigned)
            return ApiProblem.Conflict("The zone isn't signed. Sign it first.");

        DnssecPrivateKey added;
        if (body.Pem is null)
        {
            added = Apply(
                context,
                zone,
                () => Zones.GenerateAndAddPrimaryZoneDnssecPrivateKey(
                    zone.Name,
                    type,
                    algorithm,
                    rolloverDays,
                    body.KeySize is long size ? (int)size : -1
                )
            );
        }
        else
        {
            if (MakeKey(algorithm, type, body.KeySize, body.Pem, "pem", errors) is not DnssecPrivateKey key)
                return errors.ToProblem();

            key.RolloverDays = rolloverDays;
            Apply(context, zone, () => Zones.AddPrimaryZoneDnssecPrivateKey(zone.Name, key));
            added = key;
        }

        await SavedAsync(context, zone, "DNSSEC key " + added.KeyTag + " was added");
        return ApiJson.Created(DescribeKey(added));
    }

    private async Task<IResult> UpdateKeyAsync(
        HttpContext context,
        string name,
        string keyTag,
        CancellationToken cancellationToken
    )
    {
        AuthZoneInfo zone = RequireSigned(context, name);
        DnssecPrivateKey key = RequireKey(zone, keyTag);
        DnssecKeyUpdateRequest body =
            await ApiJson.ReadBodyAsync<DnssecKeyUpdateRequest>(context.Request, cancellationToken);

        FieldErrors errors = new();
        if (body.RolloverDays is null)
        {
            errors.Add("rolloverDays", FieldErrors.Required);
            return errors.ToProblem();
        }

        ushort rolloverDays = ReadRolloverDays(key.KeyType, body.RolloverDays, errors);
        if (errors.Any)
            return errors.ToProblem();

        if (key.IsRetiring || (key.State is not (DnssecPrivateKeyState.Generated or DnssecPrivateKeyState.Published
            or DnssecPrivateKeyState.Ready or DnssecPrivateKeyState.Active)))
        {
            return ApiProblem.Conflict("A key that is retiring or retired keeps its rollover days.");
        }

        DnssecPrivateKey updated = Apply(
            context,
            zone,
            () => Zones.UpdatePrimaryZoneDnssecPrivateKey(zone.Name, key.KeyTag, rolloverDays)
        );

        await SavedAsync(context, zone, "DNSSEC key " + key.KeyTag + " now rolls over after " + rolloverDays + " days");
        return ApiJson.Ok(DescribeKey(updated));
    }

    private async Task<IResult> DeleteKeyAsync(HttpContext context, string name, string keyTag)
    {
        AuthZoneInfo zone = RequireSigned(context, name);
        DnssecPrivateKey key = RequireKey(zone, keyTag);

        if (key.State != DnssecPrivateKeyState.Generated)
            return ApiProblem.Conflict("Only a key that isn't published yet can be deleted. Retire it instead.");

        Apply(context, zone, () => Zones.DeletePrimaryZoneDnssecPrivateKey(zone.Name, key.KeyTag));
        await SavedAsync(context, zone, "DNSSEC key " + key.KeyTag + " was deleted");
        return TypedResults.NoContent();
    }

    private async Task<IResult> PublishAsync(HttpContext context, string name)
    {
        AuthZoneInfo zone = RequireSigned(context, name);
        if (!KeysOf(zone).Any(static key => key.State == DnssecPrivateKeyState.Generated))
            return ApiProblem.Conflict("No key is waiting to be published.");

        Apply(context, zone, () => Zones.PublishAllGeneratedPrimaryZoneDnssecPrivateKeys(zone.Name));
        return await DoneAsync(context, zone, "had its generated DNSSEC keys published");
    }

    /// <summary>Activates a ready KSK by hand, once the parent zone serves its DS.</summary>
    private async Task<IResult> ActivateAsync(HttpContext context, string name, string keyTag)
    {
        AuthZoneInfo zone = RequireSigned(context, name);
        DnssecPrivateKey key = RequireKey(zone, keyTag);

        if ((key.KeyType != DnssecPrivateKeyType.KeySigningKey) || (key.State != DnssecPrivateKeyState.Ready)
            || key.IsRetiring)
        {
            return ApiProblem.Conflict("Only a ready KSK that isn't retiring can be activated.");
        }

        Apply(context, zone, () => Zones.ActivatePrimaryZoneKskDnsKey(zone.Name, key.KeyTag));
        return await DoneAsync(context, zone, "had DNSSEC key " + key.KeyTag + " activated");
    }

    /// <summary>Makes a successor for the key and sets the key to retire once the successor takes over.</summary>
    private async Task<IResult> RolloverAsync(HttpContext context, string name, string keyTag)
    {
        AuthZoneInfo zone = RequireSigned(context, name);
        DnssecPrivateKey key = RequireKey(zone, keyTag);

        if (key.IsRetiring || (key.State is not (DnssecPrivateKeyState.Ready or DnssecPrivateKeyState.Active)))
            return ApiProblem.Conflict("Only a ready or active key that isn't retiring can be rolled over.");

        Apply(context, zone, () => Zones.RolloverPrimaryZoneDnsKey(zone.Name, key.KeyTag));
        return await DoneAsync(context, zone, "had DNSSEC key " + key.KeyTag + " rolled over");
    }

    private async Task<IResult> RetireAsync(HttpContext context, string name, string keyTag)
    {
        AuthZoneInfo zone = RequireSigned(context, name);
        DnssecPrivateKey key = RequireKey(zone, keyTag);

        try
        {
            await Zones.RetirePrimaryZoneDnsKeyAsync(zone.Name, key.KeyTag);
        }
        catch (DnsServerException ex)
        {
            _host.Log.Write(_host.GetClientEndPoint(context), "Zone '" + zone.DisplayName + "' refused a change.", ex);
            return ApiProblem.Conflict(
                "The key can't retire now. A key retires once another of its type is active to take over."
            );
        }

        return await DoneAsync(context, zone, "had DNSSEC key " + key.KeyTag + " retired");
    }

    private AuthZoneInfo RequirePrimary(HttpContext context, string name)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Delete);
        if (zone.Type != AuthZoneType.Primary)
            throw new ApiProblemException(ApiProblem.Conflict("Only primary zones are signed here."));

        return zone;
    }

    private AuthZoneInfo RequireSigned(HttpContext context, string name)
    {
        AuthZoneInfo zone = RequirePrimary(context, name);
        if (zone.ApexZone.DnssecStatus == AuthZoneDnssecStatus.Unsigned)
            throw new ApiProblemException(ApiProblem.Conflict("The zone isn't signed. Sign it first."));

        return zone;
    }

    private static DnssecPrivateKey RequireKey(AuthZoneInfo zone, string keyTag)
    {
        if (ushort.TryParse(keyTag, NumberStyles.None, CultureInfo.InvariantCulture, out ushort tag))
        {
            foreach (DnssecPrivateKey key in KeysOf(zone))
            {
                if (key.KeyTag == tag)
                    return key;
            }
        }

        throw new ApiProblemException(ApiProblem.NotFound());
    }

    private void Apply(HttpContext context, AuthZoneInfo zone, Action change) =>
        Apply(
            context,
            zone,
            () =>
            {
                change();
                return true;
            }
        );

    /// <summary>Runs a change the zone may still refuse, as a 409 with the reason logged.</summary>
    private T Apply<T>(HttpContext context, AuthZoneInfo zone, Func<T> change)
    {
        try
        {
            return change();
        }
        catch (Exception ex) when (ex is DnsServerException or InvalidOperationException or ArgumentException
            or NotSupportedException)
        {
            _host.Log.Write(_host.GetClientEndPoint(context), "Zone '" + zone.DisplayName + "' refused a change.", ex);
            throw new ApiProblemException(ApiProblem.Conflict(Refused));
        }
    }

    private async Task<IResult> DoneAsync(HttpContext context, AuthZoneInfo zone, string what)
    {
        await SavedAsync(context, zone, what);
        return ApiJson.Ok(Describe(zone));
    }

    /// <summary>Writes the changed zone, keys included, to porter.db and logs the change.</summary>
    private async Task SavedAsync(HttpContext context, AuthZoneInfo zone, string what)
    {
        await Zones.SaveZoneAsync(zone.Name);
        Logged(context, zone, what);
    }

    private void Logged(HttpContext context, AuthZoneInfo zone, string what) =>
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] " + zone.TypeName + " zone '" + zone.DisplayName
            + "': " + what + "."
        );

    /// <summary>A key made from PEM text, or a new one when <paramref name="pem"/> is null.</summary>
    private static DnssecPrivateKey? MakeKey(
        DnssecAlgorithm algorithm,
        DnssecPrivateKeyType type,
        long? keySize,
        string? pem,
        string field,
        FieldErrors errors
    )
    {
        if (pem is null)
            return DnssecPrivateKey.Create(algorithm, type, keySize is long size ? (int)size : -1);

        try
        {
            return DnssecPrivateKey.Create(algorithm, type, pem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or FormatException
            or NotSupportedException or InvalidOperationException)
        {
            errors.Add(field, "Isn't a PEM private key for " + RecordDataCodec.EnumName(algorithm) + ".");
            return null;
        }
    }

    /// <summary>An algorithm to sign with, and for RSA its key size.</summary>
    private static DnssecAlgorithm ReadAlgorithm(
        string? value,
        long? keySize,
        string field,
        string keySizeField,
        FieldErrors errors
    )
    {
        _ = RecordDataCodec.TryParseEnum(value, out DnssecAlgorithm algorithm);
        switch (algorithm)
        {
            case DnssecAlgorithm.RSASHA256:
            case DnssecAlgorithm.RSASHA512:
                errors.Number(keySize, keySizeField, 1024, 4096);
                return algorithm;

            case DnssecAlgorithm.ECDSAP256SHA256:
            case DnssecAlgorithm.ECDSAP384SHA384:
            case DnssecAlgorithm.ED25519:
            case DnssecAlgorithm.ED448:
                if (keySize is not null)
                    errors.Add(keySizeField, "Only RSA keys take a size.");

                return algorithm;

            default:
                errors.Add(
                    field,
                    value is null
                        ? FieldErrors.Required
                        : "Must be RSASHA256, RSASHA512, ECDSAP256SHA256, ECDSAP384SHA384, ED25519, or ED448."
                );
                return DnssecAlgorithm.Unknown;
        }
    }

    private static (bool Nsec3, ushort Iterations, byte SaltLength) ReadProof(
        string proof,
        long? iterations,
        long? saltLength,
        FieldErrors errors
    )
    {
        switch (proof)
        {
            case "nsec":
                if (iterations is not null)
                    errors.Add("nsec3Iterations", "Only NSEC3 takes this.");

                if (saltLength is not null)
                    errors.Add("nsec3SaltLength", "Only NSEC3 takes this.");

                return (false, 0, 0);

            case "nsec3":
                return (
                    true,
                    (ushort)errors.Number(iterations ?? 0, "nsec3Iterations", 0, MaxNsec3Iterations),
                    (byte)errors.Number(saltLength ?? 0, "nsec3SaltLength", 0, MaxNsec3SaltLength)
                );

            default:
                errors.Add("proof", "Must be nsec or nsec3.");
                return (false, 0, 0);
        }
    }

    /// <summary>ZSKs: 0 to 365 days, 30 when absent. KSKs roll over only by hand, so 0 or absent.</summary>
    private static ushort ReadRolloverDays(DnssecPrivateKeyType type, long? days, FieldErrors errors)
    {
        if (type == DnssecPrivateKeyType.ZoneSigningKey)
            return (ushort)errors.Number(days ?? DefaultZskRolloverDays, "rolloverDays", 0, MaxZskRolloverDays);

        if (days is not (null or 0))
            errors.Add("rolloverDays", "A KSK rolls over only by hand, so this must be 0.");

        return 0;
    }

    private static DnssecPrivateKeyType Invalid(FieldErrors errors, string field, string message)
    {
        errors.Add(field, message);
        return DnssecPrivateKeyType.Unknown;
    }

    internal static DnssecResponse Describe(AuthZoneInfo zone)
    {
        AuthZoneDnssecStatus status = zone.ApexZone.DnssecStatus;
        DnsNSEC3PARAMRecordData? param = status == AuthZoneDnssecStatus.SignedWithNSEC3 ? Nsec3ParamOf(zone) : null;

        List<DnssecKeyResponse> keys = [.. KeysOf(zone)
            .OrderBy(static key => key.KeyType)
            .ThenBy(static key => key.StateChangedOn)
            .Select(DescribeKey)];

        return new DnssecResponse(
            status switch
            {
                AuthZoneDnssecStatus.SignedWithNSEC => "nsec",
                AuthZoneDnssecStatus.SignedWithNSEC3 => "nsec3",
                _ => "unsigned",
            },
            param?.Iterations,
            param?.Salt.Length,
            status == AuthZoneDnssecStatus.Unsigned ? null : DnskeyTtlOf(zone),
            keys
        );
    }

    internal static DnssecKeyResponse DescribeKey(DnssecPrivateKey key)
    {
        DateTime? nextStateAt = key.State is DnssecPrivateKeyState.Published or DnssecPrivateKeyState.Retired
            ? key.StateTransitionByWithDelays
            : null;

        DateTime? nextRolloverAt = (key.State == DnssecPrivateKeyState.Active) && !key.IsRetiring
            && (key.RolloverDays > 0)
            ? key.StateChangedOn.AddDays(key.RolloverDays)
            : null;

        return new DnssecKeyResponse(
            key.KeyTag,
            key.KeyType == DnssecPrivateKeyType.KeySigningKey ? "ksk" : "zsk",
            RecordDataCodec.EnumName(key.Algorithm),
            (key as DnssecRsaPrivateKey)?.KeySize,
            StateName(key.State),
            key.IsRetiring,
            key.RolloverDays,
            key.StateChangedOn,
            nextStateAt,
            nextRolloverAt
        );
    }

    private static string StateName(DnssecPrivateKeyState state) =>
        JsonNamingPolicy.CamelCase.ConvertName(state.ToString());

    private static DsDigestResponse Digest(string owner, DnsDNSKEYRecordData dnskey, DnssecDigestType digestType)
    {
        DnsDSRecordData ds = dnskey.CreateDS(owner, digestType);
        string digest = Convert.ToHexString(ds.Digest);

        return new DsDigestResponse(
            RecordDataCodec.EnumName(digestType),
            digest,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{ds.KeyTag} {(byte)ds.Algorithm} {(byte)digestType} {digest}"
            )
        );
    }

    private static IReadOnlyCollection<DnssecPrivateKey> KeysOf(AuthZoneInfo zone) =>
        zone.Type == AuthZoneType.Primary ? zone.DnssecPrivateKeys ?? [] : [];

    private static DnsNSEC3PARAMRecordData? Nsec3ParamOf(AuthZoneInfo zone) =>
        zone.ApexZone.GetRecords(DnsResourceRecordType.NSEC3PARAM) is { Count: > 0 } records
            ? records[0].RDATA as DnsNSEC3PARAMRecordData
            : null;

    private static uint? DnskeyTtlOf(AuthZoneInfo zone) =>
        zone.ApexZone.GetRecords(DnsResourceRecordType.DNSKEY) is { Count: > 0 } records
            ? records[0].OriginalTtlValue
            : null;
}
