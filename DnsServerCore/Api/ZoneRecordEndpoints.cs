#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="Name">Relative to the zone, @ for the zone itself; a name ending in a dot is taken in full.</param>
/// <param name="Ttl">Seconds; absent for the server's default for the type.</param>
/// <param name="ExpirySeconds">Deletes the record this long after its last change; null for never.</param>
/// <param name="Ptr">
/// A and AAAA: also point the address's reverse name at the record's name, making the reverse zone when none covers
/// it. On a change, the PTR records at the old address go first.
/// </param>
internal sealed record RecordRequest(
    string? Name,
    string? Type,
    long? Ttl,
    JsonElement? Data,
    bool? Enabled,
    string? Comment,
    long? ExpirySeconds,
    bool? Ptr
);

/// <param name="Id">Encodes the name, type, and data, so it changes when they do.</param>
/// <param name="Name">Relative to the zone, @ for the zone itself.</param>
internal sealed record RecordResponse(
    string Id,
    string Name,
    string Type,
    uint Ttl,
    JsonElement Data,
    bool Enabled,
    string? Comment,
    uint? ExpirySeconds,
    DateTime? LastModifiedAt
);

internal sealed record RecordPageResponse(IReadOnlyList<RecordResponse> Items, string? NextCursor);

/// <summary>
/// The PTR change a request's <c>ptr</c> asks for, checked before anything changes. <c>Zone</c> is null when the
/// reverse zone is to be made; <c>OldZone</c> is the zone whose PTR records at the old address are deleted first.
/// </summary>
internal sealed record PtrPlan(IPAddress Address, AuthZoneInfo? Zone, IPAddress? OldAddress, AuthZoneInfo? OldZone);

/// <summary>
/// A zone's records under /api/v1/zones/{name}/records. Listing needs view on the zone, adding and changing modify,
/// and deleting delete. Only primary and forwarder zones take changes; secondary and stub zones copy theirs.
/// Records page in DNSSEC's canonical name order, then by type. An A or AAAA record can keep a PTR record in the
/// reverse zone, as the old API's <c>ptr</c> option does: see <see cref="ReversePtr"/>.
/// </summary>
internal sealed class ZoneRecordEndpoints
{
    private const int MaxCommentBytes = 255;

    private const string RefusedTitle = "The zone refused the change.";

    private readonly IApiHost _host;

    private ZoneRecordEndpoints(IApiHost host)
    {
        _host = host;
    }

    private AuthZoneManager Zones => _host.DnsServer.AuthZoneManager;

    public static void Map(RouteGroupBuilder zones, IApiHost host)
    {
        ZoneRecordEndpoints endpoints = new(host);
        zones.MapGet("/{name}/records", endpoints.List);
        zones.MapPost("/{name}/records", endpoints.CreateAsync);
        zones.MapPut("/{name}/records/{id}", endpoints.ReplaceAsync);
        zones.MapPatch("/{name}/records/{id}", endpoints.PatchAsync);
        zones.MapDelete("/{name}/records/{id}", endpoints.DeleteAsync);
    }

    /// <summary>
    /// Keyset-paged records: <c>name</c> keeps one name, <c>type</c> (repeatable) keeps those types, and
    /// <c>dnssec=true</c> adds the records signing makes.
    /// </summary>
    private IResult List(HttpContext context, string name)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.View);
        IQueryCollection query = context.Request.Query;
        int limit = ApiQuery.Limit(query);

        bool dnssec = ApiQuery.Single(query, "dnssec") switch
        {
            null or "false" => false,
            "true" => true,
            _ => throw new ApiProblemException(ApiProblem.BadRequest("dnssec must be true or false.")),
        };

        HashSet<DnsResourceRecordType>? types = null;
        if (query.TryGetValue("type", out StringValues typeValues) && (typeValues.Count > 0))
        {
            types = [];
            foreach (string? text in typeValues)
            {
                if (!ApiDns.TryParseType(text ?? "", out DnsResourceRecordType type))
                    throw new ApiProblemException(ApiProblem.BadRequest("type must be a record type, such as A."));

                types.Add(type);
            }
        }

        RecordKey? after = null;
        if (ApiQuery.Single(query, "cursor") is string cursor)
        {
            if (!RecordKey.TryDecode(cursor, out RecordKey key))
                throw new ApiProblemException(ApiProblem.BadRequest("cursor isn't one this API gave."));

            after = key;
        }

        List<DnsResourceRecord> records = [];
        if (ApiQuery.Single(query, "name") is string only)
        {
            if (FullName(only, zone.Name, out string? error) is not string fullName)
                throw new ApiProblemException(ApiProblem.BadRequest("name: " + error));

            Zones.ListAllRecords(zone.Name, fullName, records);
        }
        else
        {
            Zones.ListAllZoneRecords(zone.Name, records);
        }

        List<(RecordKey Key, DnsResourceRecord Record)> page = [];
        foreach (DnsResourceRecord record in records)
        {
            if ((!dnssec && IsSigningType(record.Type)) || ((types is not null) && !types.Contains(record.Type)))
                continue;

            RecordKey key = RecordKey.Of(record);
            if ((after is RecordKey last) && (RecordKey.Compare(key, last) <= 0))
                continue;

            page.Add((key, record));
        }

        page.Sort(static (x, y) => RecordKey.Compare(x.Key, y.Key));

        string? nextCursor = page.Count > limit ? page[limit - 1].Key.Encode() : null;
        List<RecordResponse> items =
            [.. page.Take(limit).Select(entry => Describe(zone.Name, entry.Record, entry.Key))];

        return ApiJson.Ok(new RecordPageResponse(items, nextCursor));
    }

    private async Task<IResult> CreateAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Modify);
        RecordRequest body = await ApiJson.ReadBodyAsync<RecordRequest>(context.Request, cancellationToken);
        RequireEditable(zone);

        FieldErrors errors = new();
        DnsResourceRecord? record = ReadRecord(zone, body, null, errors);
        if (errors.Any || (record is null))
            return errors.ToProblem();

        CheckNameHolds(zone, record, null, errors);
        if (errors.Any)
            return errors.ToProblem();

        if (Conflict(zone, record, null) is ApiProblem conflict)
            return conflict;

        PtrPlan? ptr = body.Ptr == true ? PlanPtr(context, record, null) : null;

        bool added = Apply(context, zone, () =>
        {
            if (record.Type is DnsResourceRecordType.CNAME or DnsResourceRecordType.DNAME
                or DnsResourceRecordType.APP)
            {
                Zones.SetRecord(zone.Name, record);
                return true;
            }

            return Zones.AddRecord(zone.Name, record);
        });

        if (!added)
            return ApiProblem.Conflict("This record exists.");

        await ChangedAsync(context, zone, record.Name, record.Type, "added to", record);
        if (ptr is not null)
            await ApplyPtrAsync(context, ptr, record);

        return ApiJson.Created(Describe(zone.Name, record, RecordKey.Of(record)));
    }

    private async Task<IResult> ReplaceAsync(
        HttpContext context,
        string name,
        string id,
        CancellationToken cancellationToken
    )
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Modify);
        RecordRequest body = await ApiJson.ReadBodyAsync<RecordRequest>(context.Request, cancellationToken);
        DnsResourceRecord existing = FindOrConflict(zone, id);
        RequireEditable(zone);

        FieldErrors errors = new();
        DnsResourceRecord? record = ReadRecord(zone, body, existing, errors);
        if (errors.Any || (record is null))
            return errors.ToProblem();

        CheckNameHolds(zone, record, existing, errors);
        if (errors.Any)
            return errors.ToProblem();

        if (Conflict(zone, record, existing) is ApiProblem conflict)
            return conflict;

        PtrPlan? ptr = body.Ptr == true ? PlanPtr(context, record, existing) : null;

        Apply(context, zone, () =>
        {
            if (record.Type == DnsResourceRecordType.SOA)
                Zones.SetRecord(zone.Name, record);
            else
                Zones.UpdateRecord(zone.Name, existing, record);

            return true;
        });

        if (!existing.Name.Equals(record.Name, StringComparison.OrdinalIgnoreCase))
            UpdateServiceHints(zone, existing.Name, existing.Type);

        DnsResourceRecord stored = record.Type == DnsResourceRecordType.SOA ? SoaOf(zone) : record;
        await ChangedAsync(context, zone, stored.Name, stored.Type, "changed in", stored);
        if (ptr is not null)
            await ApplyPtrAsync(context, ptr, record);

        return ApiJson.Ok(Describe(zone.Name, stored, RecordKey.Of(stored)));
    }

    /// <summary>Turns a record on or off and sets its comment, from a merge patch.</summary>
    private async Task<IResult> PatchAsync(
        HttpContext context,
        string name,
        string id,
        CancellationToken cancellationToken
    )
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Modify);
        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);
        DnsResourceRecord existing = FindOrConflict(zone, id);
        RequireEditable(zone);
        if (IsSigningType(existing.Type))
            return ApiProblem.Conflict("DNSSEC records change only by signing, unsigning, and key changes.");

        bool hasEnabled = patch.TryGetBoolean("enabled", out bool enabled);
        bool hasComment = patch.TryGetString("comment", true, out string? comment);
        if (patch.Errors.Count > 0)
            return ApiProblem.ValidationFailed(patch.Errors);

        FieldErrors errors = new();
        if (hasEnabled && !enabled)
            CheckCanDisable(zone, existing.Type, errors);

        string? newComment = hasComment ? ReadComment(comment, errors) : existing.GetAuthGenericRecordInfo().Comments;
        if (errors.Any)
            return errors.ToProblem();

        DnsResourceRecord record = new(
            existing.Name,
            existing.Type,
            existing.Class,
            existing.OriginalTtlValue,
            existing.RDATA
        );
        CopyInfo(existing, record);

        GenericRecordInfo info = record.GetAuthGenericRecordInfo();
        if (hasEnabled)
            info.Disabled = !enabled;

        info.Comments = newComment;
        info.LastModified = DateTime.UtcNow;

        Apply(context, zone, () =>
        {
            if (record.Type == DnsResourceRecordType.SOA)
                Zones.SetRecord(zone.Name, record);
            else
                Zones.UpdateRecord(zone.Name, existing, record);

            return true;
        });

        DnsResourceRecord stored = record.Type == DnsResourceRecordType.SOA ? SoaOf(zone) : record;
        await ChangedAsync(context, zone, stored.Name, stored.Type, "changed in", stored);
        return ApiJson.Ok(Describe(zone.Name, stored, RecordKey.Of(stored)));
    }

    private async Task<IResult> DeleteAsync(HttpContext context, string name, string id)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Delete);
        DnsResourceRecord existing = Find(zone, id) ?? throw new ApiProblemException(ApiProblem.NotFound());
        RequireEditable(zone);

        if (existing.Type == DnsResourceRecordType.SOA)
            return ApiProblem.Conflict("A zone keeps its SOA record. Change it instead.");

        if (IsSigningType(existing.Type))
            return ApiProblem.Conflict("DNSSEC records change only by signing, unsigning, and key changes.");

        bool deleted = Apply(
            context,
            zone,
            () => Zones.DeleteRecord(zone.Name, existing.Name, existing.Type, existing.RDATA)
        );

        if (!deleted)
            return ApiProblem.NotFound();

        await ChangedAsync(context, zone, existing.Name, existing.Type, "deleted from", existing);
        await DeleteMatchingPtrAsync(context, existing);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Checks what a request's <c>ptr</c> needs before anything changes: modify on the reverse zone, or zones:
    /// modify to make one, and, for a change, delete on the zone holding the old address's PTR records.
    /// </summary>
    /// <exception cref="ApiProblemException">403 naming the missing flag; 409 when the reverse zone copies.</exception>
    private PtrPlan PlanPtr(HttpContext context, DnsResourceRecord record, DnsResourceRecord? existing)
    {
        IPAddress address = AddressOf(record)
            ?? throw new InvalidOperationException("Only A and AAAA records take a PTR record.");

        AuthZoneInfo? reverse = ReversePtr.FindZone(Zones, address);
        if (reverse is null)
        {
            UserSession caller = ApiCaller.Require(context);
            if (!_host.AuthManager.IsPermitted(PermissionSection.Zones, caller, PermissionFlag.Modify))
                throw new ApiProblemException(ApiProblem.Forbidden(PermissionSection.Zones, PermissionFlag.Modify));
        }
        else
        {
            if (!ZoneAccess.IsPermitted(_host, context, reverse.Name, PermissionFlag.Modify))
            {
                throw new ApiProblemException(
                    ApiProblem.Forbidden(PermissionSection.Zones, PermissionFlag.Modify, reverse.Name)
                );
            }

            if (!ReversePtr.TakesChanges(reverse))
            {
                throw new ApiProblemException(ApiProblem.Conflict(
                    "The reverse zone " + reverse.Name + " copies its records, so it takes no PTR record."
                ));
            }
        }

        IPAddress? oldAddress = existing is null ? null : AddressOf(existing);
        AuthZoneInfo? oldZone = oldAddress is null ? null : ReversePtr.FindZone(Zones, oldAddress);
        if ((oldZone is not null) && !ReversePtr.TakesChanges(oldZone))
            oldZone = null;

        // The route's own check covers only modify, so a token's set is checked for delete here.
        if ((oldZone is not null)
            && !(ZoneAccess.IsPermitted(_host, context, oldZone.Name, PermissionFlag.Delete)
                && _host.AuthManager.IsPermitted(
                    PermissionSection.Zones, ApiCaller.Require(context), PermissionFlag.Delete)))
        {
            throw new ApiProblemException(
                ApiProblem.Forbidden(PermissionSection.Zones, PermissionFlag.Delete, oldZone.Name)
            );
        }

        return new PtrPlan(address, reverse, oldAddress, oldZone);
    }

    /// <summary>
    /// Deletes the PTR records at the old address, makes the reverse zone when none covers the address, and points
    /// the address's reverse name at the record's name.
    /// </summary>
    private async Task ApplyPtrAsync(HttpContext context, PtrPlan plan, DnsResourceRecord record)
    {
        if ((plan.OldZone is AuthZoneInfo oldZone) && (plan.OldAddress is IPAddress oldAddress))
        {
            Apply(context, oldZone, () =>
            {
                ReversePtr.DeleteAll(Zones, oldZone, oldAddress);
                return true;
            });
            await Zones.SaveZoneAsync(oldZone.Name);
        }

        UserSession caller = ApiCaller.Require(context);
        AuthZoneInfo reverse = plan.Zone
            ?? ReversePtr.CreateZone(_host.DnsServer, _host.AuthManager, caller.User, plan.Address)
            ?? throw new ApiProblemException(ApiProblem.Conflict(RefusedTitle));

        if (plan.Zone is null)
        {
            await _host.AuthManager.SaveAsync();
            _host.Log.Write(
                _host.GetClientEndPoint(context),
                "[" + caller.User.Username + "] Primary zone was created for a PTR record: " + reverse.DisplayName
            );
        }

        uint expiry = record.GetAuthGenericRecordInfo().ExpiryTtl;
        Apply(context, reverse, () =>
        {
            ReversePtr.Set(Zones, reverse, plan.Address, record.Name, record.OriginalTtlValue, expiry);
            return true;
        });
        await Zones.SaveZoneAsync(reverse.Name);

        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] PTR record for " + plan.Address + " was set in zone '"
            + reverse.DisplayName + "': " + record.Name
        );
    }

    /// <summary>
    /// After an A or AAAA record is deleted, deletes the PTR record pointing back at its name, as the old API does:
    /// only when the reverse zone takes changes and the caller holds delete on it, and otherwise leaves it.
    /// </summary>
    private async Task DeleteMatchingPtrAsync(HttpContext context, DnsResourceRecord deleted)
    {
        if ((AddressOf(deleted) is not IPAddress address) || (ReversePtr.FindZone(Zones, address) is not { } reverse))
            return;

        if (!ReversePtr.TakesChanges(reverse)
            || !ZoneAccess.IsPermitted(_host, context, reverse.Name, PermissionFlag.Delete))
        {
            return;
        }

        bool removed = Apply(context, reverse, () => ReversePtr.DeleteMatching(Zones, reverse, address, deleted.Name));
        if (removed)
        {
            await Zones.SaveZoneAsync(reverse.Name);
            _host.Log.Write(
                _host.GetClientEndPoint(context),
                "[" + ApiCaller.Require(context).User.Username + "] PTR record for " + address
                + " was deleted from zone '" + reverse.DisplayName + "': " + deleted.Name
            );
        }
    }

    private static IPAddress? AddressOf(DnsResourceRecord record) =>
        record.RDATA switch
        {
            DnsARecordData a => a.Address,
            DnsAAAARecordData aaaa => aaaa.Address,
            _ => null,
        };

    /// <summary>The record a request describes, with each field checked, or null with errors.</summary>
    /// <param name="existing">The record a change replaces, whose type stays.</param>
    private DnsResourceRecord? ReadRecord(
        AuthZoneInfo zone,
        RecordRequest body,
        DnsResourceRecord? existing,
        FieldErrors errors
    )
    {
        string? fullName = null;
        if (body.Name is null)
            errors.Add("name", FieldErrors.Required);
        else if (FullName(body.Name, zone.Name, out string? nameError) is string full)
            fullName = full;
        else
            errors.Add("name", nameError ?? FieldErrors.Required);

        DnsResourceRecordType type = DnsResourceRecordType.Unknown;
        if (string.IsNullOrWhiteSpace(body.Type))
            errors.Add("type", FieldErrors.Required);
        else if (!ApiDns.TryParseType(body.Type.Trim(), out type))
            errors.Add("type", "Not a record type, such as A or TYPE65280.");
        else if ((existing is not null) && (type != existing.Type))
            errors.Add("type", "A record's type can't change. Add a new record and delete this one.");
        else if (TypeRefusal(zone, type, existing is null) is string refusal)
            errors.Add("type", refusal);

        if (errors.Has("type"))
            return null;

        if ((body.Ptr == true) && (type is not (DnsResourceRecordType.A or DnsResourceRecordType.AAAA)))
            errors.Add("ptr", "Only A and AAAA records take a PTR record.");

        bool apex = fullName?.Equals(zone.Name, StringComparison.OrdinalIgnoreCase) ?? false;
        if ((fullName is not null) && (NameRefusal(type, apex) is string nameRefusal))
            errors.Add("name", nameRefusal);

        ParsedRecordData? parsed = RecordDataCodec.Read(
            type,
            body.Data,
            new RecordDataContext(zone.Name, fullName ?? zone.Name, _host.Apps, existing),
            errors
        );

        uint ttl = ReadTtl(zone, type, body.Ttl, parsed, errors);

        bool enabled = body.Enabled ?? true;
        if (!enabled)
            CheckCanDisable(zone, type, errors);

        string? comment = ReadComment(body.Comment, errors);

        uint expiry = 0;
        if (body.ExpirySeconds is long seconds)
        {
            if (type == DnsResourceRecordType.SOA)
                errors.Add("expirySeconds", "The SOA record can't expire.");
            else
                expiry = (uint)errors.Number(seconds, "expirySeconds", 1, FieldErrors.MaxTtl);
        }

        if (errors.Any || (parsed is null) || (fullName is null))
            return null;

        DnsResourceRecord record = new(fullName, type, DnsClass.IN, ttl, parsed.Data);
        GenericRecordInfo info = record.GetAuthGenericRecordInfo();
        info.Disabled = !enabled;
        info.Comments = comment;
        info.ExpiryTtl = expiry;
        info.LastModified = DateTime.UtcNow;

        switch (type)
        {
            case DnsResourceRecordType.NS when parsed.Glue.Count > 0:
                string nameServer = ((DnsNSRecordData)parsed.Data).NameServer;
                record.GetAuthNSRecordInfo().GlueRecords = [.. parsed.Glue.Select(address => new DnsResourceRecord(
                    nameServer,
                    address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        ? DnsResourceRecordType.A
                        : DnsResourceRecordType.AAAA,
                    DnsClass.IN,
                    ttl,
                    address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        ? new DnsARecordData(address)
                        : new DnsAAAARecordData(address)
                ))];
                break;

            case DnsResourceRecordType.SVCB or DnsResourceRecordType.HTTPS:
                return WithServiceHints(zone, record, parsed);

            case DnsResourceRecordType.SOA:
                record.GetAuthSOARecordInfo().UseSoaSerialDateScheme = parsed.SerialDateScheme
                    ?? existing?.GetAuthSOARecordInfo().UseSoaSerialDateScheme ?? false;
                break;
        }

        return record;
    }

    /// <summary>An SVCB or HTTPS record whose automatic hints hold the target's addresses in the zone.</summary>
    private DnsResourceRecord WithServiceHints(AuthZoneInfo zone, DnsResourceRecord record, ParsedRecordData parsed)
    {
        SVCBRecordInfo info = record.GetAuthSVCBRecordInfo();
        info.AutoIpv4Hint = parsed.AutoIpv4Hint;
        info.AutoIpv6Hint = parsed.AutoIpv6Hint;
        if (!parsed.AutoIpv4Hint && !parsed.AutoIpv6Hint)
            return record;

        DnsSVCBRecordData data = (DnsSVCBRecordData)record.RDATA;
        Dictionary<DnsSvcParamKey, DnsSvcParamValue> svcParams = new(data.SvcParams);
        SvcbAutoHints.Resolve(Zones, zone.Name, record, parsed.AutoIpv4Hint, parsed.AutoIpv6Hint, svcParams);

        return new DnsResourceRecord(
            record.Name,
            record.Type,
            record.Class,
            record.OriginalTtlValue,
            new DnsSVCBRecordData(data.SvcPriority, data.TargetName, svcParams)
        )
        {
            Tag = record.Tag,
        };
    }

    private uint ReadTtl(
        AuthZoneInfo zone,
        DnsResourceRecordType type,
        long? value,
        ParsedRecordData? parsed,
        FieldErrors errors
    )
    {
        if (type == DnsResourceRecordType.FWD)
        {
            if (value is not (null or 0))
                errors.Add("ttl", "FWD records have no TTL. Send 0 or leave it out.");

            return 0;
        }

        uint ttl = value is null
            ? type switch
            {
                DnsResourceRecordType.NS => Zones.DefaultNsRecordTtl,
                DnsResourceRecordType.SOA => Zones.DefaultSoaRecordTtl,
                _ => Zones.DefaultRecordTtl,
            }
            : errors.Ttl(value, "ttl");

        if (errors.Has("ttl"))
            return ttl;

        uint? expire = type == DnsResourceRecordType.SOA
            ? (parsed?.Data as DnsSOARecordData)?.Expire
            : (SoaOf(zone).RDATA as DnsSOARecordData)?.Expire;

        if ((expire is uint limit) && (ttl > limit))
            errors.Add("ttl", "Can't be more than the SOA's expire, " + limit + " seconds.");

        return ttl;
    }

    private static string? ReadComment(string? value, FieldErrors errors)
    {
        if (string.IsNullOrEmpty(value))
            return null;

        if (Encoding.UTF8.GetByteCount(value) > MaxCommentBytes)
            errors.Add("comment", "Must be at most 255 bytes.");

        return value;
    }

    private static void CheckCanDisable(AuthZoneInfo zone, DnsResourceRecordType type, FieldErrors errors)
    {
        if (type == DnsResourceRecordType.SOA)
            errors.Add("enabled", "The SOA record can't be turned off.");
        else if (zone.ApexZone.DnssecStatus != AuthZoneDnssecStatus.Unsigned)
            errors.Add("enabled", "A signed zone can't hold records that are turned off.");
    }

    /// <summary>Why a zone can't take a record of this type, or null when it can.</summary>
    private static string? TypeRefusal(AuthZoneInfo zone, DnsResourceRecordType type, bool adding)
    {
        if (IsSigningType(type))
            return "DNSSEC records change only by signing, unsigning, and key changes.";

        if (type is DnsResourceRecordType.OPT or DnsResourceRecordType.TSIG or DnsResourceRecordType.TKEY
            or DnsResourceRecordType.IXFR or DnsResourceRecordType.AXFR or DnsResourceRecordType.MAILA
            or DnsResourceRecordType.MAILB or DnsResourceRecordType.ANY or DnsResourceRecordType.CHILD_NS
            or DnsResourceRecordType.PARENT_NS or DnsResourceRecordType.ALIAS)
        {
            return ApiDns.TypeName(type) + " isn't a type a zone holds.";
        }

        if (adding && (type == DnsResourceRecordType.SOA))
            return "A zone has one SOA record. Change it instead.";

        if ((type == DnsResourceRecordType.FWD) && (zone.Type != AuthZoneType.Forwarder))
            return "FWD records belong in forwarder zones.";

        if ((type is DnsResourceRecordType.ANAME or DnsResourceRecordType.APP)
            && (zone.ApexZone.DnssecStatus != AuthZoneDnssecStatus.Unsigned))
        {
            return "A signed zone can't hold " + type + " records.";
        }

        return null;
    }

    private static string? NameRefusal(DnsResourceRecordType type, bool apex) =>
        (type, apex) switch
        {
            (DnsResourceRecordType.SOA, false) => "The SOA record belongs at the zone's own name, @.",
            (DnsResourceRecordType.CNAME, true) => "The zone's own name can't hold a CNAME.",
            (DnsResourceRecordType.DS, true) => "A DS record belongs at a delegation, not the zone's own name.",
            _ => null,
        };

    /// <summary>
    /// Refuses a CNAME at a name holding other records, and any record at a name holding a CNAME, under
    /// <c>name</c>. The record a change replaces doesn't count.
    /// </summary>
    private void CheckNameHolds(
        AuthZoneInfo zone,
        DnsResourceRecord record,
        DnsResourceRecord? existing,
        FieldErrors errors
    )
    {
        IReadOnlyDictionary<DnsResourceRecordType, IReadOnlyList<DnsResourceRecord>> entries =
            Zones.GetEntriesFor(zone.Name, record.Name);
        bool sameName = (existing is not null) && existing.Name.Equals(record.Name, StringComparison.OrdinalIgnoreCase);

        if (record.Type == DnsResourceRecordType.CNAME)
        {
            foreach (KeyValuePair<DnsResourceRecordType, IReadOnlyList<DnsResourceRecord>> entry in entries)
            {
                if ((entry.Value.Count > 0) && (entry.Key is not (DnsResourceRecordType.CNAME
                    or DnsResourceRecordType.RRSIG or DnsResourceRecordType.NSEC)))
                {
                    errors.Add("name", "This name has other records, so it can't hold a CNAME.");
                    return;
                }
            }

            return;
        }

        if (entries.TryGetValue(DnsResourceRecordType.CNAME, out IReadOnlyList<DnsResourceRecord>? cnames)
            && (cnames.Count > 0) && !sameName)
        {
            errors.Add("name", "This name has a CNAME record, so it can't hold others.");
        }
    }

    /// <summary>A 409 when the record repeats one the zone has, or is a second of a type a name holds once.</summary>
    private ApiProblem? Conflict(AuthZoneInfo zone, DnsResourceRecord record, DnsResourceRecord? existing)
    {
        foreach (DnsResourceRecord other in Zones.GetRecords(zone.Name, record.Name, record.Type))
        {
            if (ReferenceEquals(other, existing))
                continue;

            if (record.Type is DnsResourceRecordType.CNAME or DnsResourceRecordType.DNAME
                or DnsResourceRecordType.APP or DnsResourceRecordType.SOA)
            {
                return ApiProblem.Conflict("This name has a " + record.Type + " record. Change it instead.");
            }

            if (other.RDATA.Equals(record.RDATA))
                return ApiProblem.Conflict("This record exists.");
        }

        return null;
    }

    /// <summary>Runs a change the zone may still refuse, as a 409 with the reason logged.</summary>
    private bool Apply(HttpContext context, AuthZoneInfo zone, Func<bool> change)
    {
        try
        {
            return change();
        }
        catch (Exception ex) when (ex is DnsServerException or InvalidOperationException or ArgumentException
            or DnsWebServiceException)
        {
            _host.Log.Write(_host.GetClientEndPoint(context), "Zone '" + zone.DisplayName + "' refused a change.", ex);
            throw new ApiProblemException(ApiProblem.Conflict(RefusedTitle));
        }
    }

    /// <summary>Refreshes automatic service hints, writes the zone to porter.db, and logs the change.</summary>
    private async Task ChangedAsync(
        HttpContext context,
        AuthZoneInfo zone,
        string recordName,
        DnsResourceRecordType type,
        string what,
        DnsResourceRecord record
    )
    {
        UpdateServiceHints(zone, recordName, type);
        await Zones.SaveZoneAsync(zone.Name);

        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] Record was " + what + " " + zone.TypeName + " zone '"
            + zone.DisplayName + "': " + record
        );
    }

    /// <summary>Recomputes the hints of SVCB and HTTPS records that follow this name's addresses.</summary>
    private void UpdateServiceHints(AuthZoneInfo zone, string recordName, DnsResourceRecordType type)
    {
        if (type is DnsResourceRecordType.A or DnsResourceRecordType.AAAA)
        {
            SvcbAutoHints.UpdateRecords(
                Zones,
                zone.Name,
                recordName,
                type == DnsResourceRecordType.A,
                type == DnsResourceRecordType.AAAA
            );
        }
    }

    private static void RequireEditable(AuthZoneInfo zone)
    {
        if (zone.Type is not (AuthZoneType.Primary or AuthZoneType.Forwarder))
        {
            throw new ApiProblemException(
                ApiProblem.Conflict("Only primary and forwarder zones take record changes. This one copies its own.")
            );
        }
    }

    /// <summary>The record an ID names, or a 409 since a well-formed ID that matches nothing has changed.</summary>
    private DnsResourceRecord FindOrConflict(AuthZoneInfo zone, string id)
    {
        if (!RecordKey.TryDecode(id, out _))
            throw new ApiProblemException(ApiProblem.NotFound());

        return Find(zone, id) ?? throw new ApiProblemException(
            ApiProblem.Conflict("The record changed since it was read, or is gone. Read it again.")
        );
    }

    private DnsResourceRecord? Find(AuthZoneInfo zone, string id)
    {
        if (!RecordKey.TryDecode(id, out RecordKey key) || !InZone(key.Name, zone.Name))
            return null;

        foreach (DnsResourceRecord record in Zones.GetRecords(zone.Name, key.Name, key.Type))
        {
            if (key.Matches(record))
                return record;
        }

        return null;
    }

    private DnsResourceRecord SoaOf(AuthZoneInfo zone) =>
        zone.ApexZone.GetRecords(DnsResourceRecordType.SOA) is { Count: > 0 } soa
            ? soa[0]
            : throw new InvalidOperationException("Zone '" + zone.Name + "' has no SOA record.");

    /// <summary>Copies a record's metadata, so changing the copy leaves the record in the zone alone.</summary>
    private static void CopyInfo(DnsResourceRecord from, DnsResourceRecord to)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
            from.GetAuthGenericRecordInfo().WriteTo(writer);

        stream.Position = 0;
        using BinaryReader reader = new(stream, Encoding.UTF8);
        to.Tag = AuthRecordInfo.ReadGenericRecordInfoFrom(reader, from.Type);
    }

    internal static RecordResponse Describe(string zoneName, DnsResourceRecord record, RecordKey key)
    {
        GenericRecordInfo info = record.GetAuthGenericRecordInfo();

        return new RecordResponse(
            key.Encode(),
            RelativeName(record.Name, zoneName),
            ApiDns.TypeName(record.Type),
            record.OriginalTtlValue,
            RecordDataCodec.Write(record),
            !info.Disabled,
            string.IsNullOrEmpty(info.Comments) ? null : info.Comments,
            info.ExpiryTtl > 0 ? info.ExpiryTtl : null,
            info.LastModified == default ? null : info.LastModified
        );
    }

    /// <summary>A record name relative to its zone: @ for the zone itself.</summary>
    internal static string RelativeName(string name, string zoneName)
    {
        string lower = name.ToLowerInvariant();
        if (lower.Length == zoneName.Length)
            return "@";

        return zoneName.Length == 0 ? lower : lower[..^(zoneName.Length + 1)];
    }

    /// <summary>
    /// The full name a request's record name stands for: @ is the zone itself, a name ending in a dot is taken in
    /// full, and any other is relative to the zone.
    /// </summary>
    /// <returns>The name, or null with <paramref name="error"/> set.</returns>
    internal static string? FullName(string text, string zoneName, out string? error)
    {
        error = null;
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            error = FieldErrors.Required;
            return null;
        }

        if (trimmed == "@")
            return zoneName;

        bool absolute = trimmed.EndsWith('.') && (trimmed.Length > 1);
        string candidate = absolute ? trimmed : trimmed + "." + zoneName;
        if (!ApiDomainName.TryNormalize(candidate, out string name) || name.Contains("..", StringComparison.Ordinal))
        {
            error = "Enter a name in the zone, such as www, or @ for the zone itself.";
            return null;
        }

        if (!InZone(name, zoneName))
        {
            error = "'" + FieldErrors.Shorten(trimmed) + "' isn't in this zone.";
            return null;
        }

        return name;
    }

    private static bool InZone(string name, string zoneName) =>
        name.Equals(zoneName, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("." + zoneName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Types the server makes when it signs a zone.</summary>
    internal static bool IsSigningType(DnsResourceRecordType type) =>
        type is DnsResourceRecordType.DNSKEY or DnsResourceRecordType.RRSIG or DnsResourceRecordType.NSEC
            or DnsResourceRecordType.NSEC3 or DnsResourceRecordType.NSEC3PARAM;

    internal static string ProtocolName(DnsTransportProtocol protocol) =>
        protocol switch
        {
            DnsTransportProtocol.Tcp => "tcp",
            DnsTransportProtocol.Tls => "tls",
            DnsTransportProtocol.Https or DnsTransportProtocol.HttpsJson => "https",
            DnsTransportProtocol.Quic => "quic",
            _ => "udp",
        };
}
