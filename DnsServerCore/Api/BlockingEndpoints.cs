#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Blocking;
using DnsServerCore.Devices;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

internal enum ApiBlockAction : byte
{
    Block,
    Allow,
}

internal enum ApiListFormat : byte
{
    Adblock,
    Hosts,
    Domains,
    Regex,
}

internal enum ApiRuleKind : byte
{
    Domain,
    Pattern,
}

internal enum ApiScopeType : byte
{
    Everyone,
    Group,
    Device,
}

internal enum ApiBlockAnswer : byte
{
    ZeroAddress,
    NxDomain,
    CustomAddress,
}

internal enum ApiVerdict : byte
{
    Blocked,
    Allowed,
}

internal enum ApiMatchSource : byte
{
    Rule,
    List,
}

/// <param name="Url">The address the list downloads from, or null for a file.</param>
/// <param name="File">The file in the config folder's blocklists folder the list reads, or null for an address.</param>
/// <param name="LastError">Why the latest download or read failed; null after one succeeds.</param>
internal sealed record BlockingListResponse(
    long Id,
    string Name,
    string? Url,
    string? File,
    ApiBlockAction Action,
    ApiListFormat Format,
    bool Enabled,
    long EntryCount,
    long HitsToday,
    DateTime? LastUpdatedAt,
    string? LastError
);

/// <param name="Url">An http or https address. Give this or <paramref name="File"/>.</param>
/// <param name="File">A file name in the config folder's blocklists folder, with no folder in it.</param>
internal sealed record BlockingListRequest(string? Url, string? File, string? Name, ApiBlockAction? Action);

/// <param name="Url">Moves the list to this address. Give at most one of this and <paramref name="File"/>.</param>
internal sealed record BlockingListPatch(string? Name, string? Url, string? File, bool? Enabled);

internal sealed record BlockingListPresetResponse(
    string Family,
    string Name,
    string Url,
    ApiListFormat Format,
    string Description
);

internal sealed record BlockingGroupResponse(
    long Id,
    string Name,
    IReadOnlyList<long> ListIds,
    int DeviceCount,
    bool BuiltIn
);

internal sealed record BlockingGroupRequest(string? Name, IReadOnlyList<long>? ListIds);

/// <param name="Id">The group's or device's ID; null for everyone.</param>
/// <param name="Name">The group's or device's name; null for everyone, and for a device with no name.</param>
internal sealed record BlockingRuleScope(ApiScopeType Type, string? Id, string? Name);

internal sealed record BlockingRuleScopeRequest(ApiScopeType? Type, string? Id);

internal sealed record BlockingRuleResponse(
    long Id,
    ApiBlockAction Action,
    ApiRuleKind Kind,
    string Value,
    BlockingRuleScope Scope,
    long HitsToday,
    DateTime CreatedAt,
    string? Comment
);

internal sealed record BlockingRuleRequest(
    ApiBlockAction? Action,
    ApiRuleKind? Kind,
    string? Value,
    BlockingRuleScopeRequest? Scope,
    string? Comment
);

internal sealed record BlockingRulePageResponse(IReadOnlyList<BlockingRuleResponse> Items, string? NextCursor);

/// <param name="Format"><c>lines</c> or <c>json</c>.</param>
internal sealed record BlockingRuleImportRequest(
    ApiBlockAction? Action,
    BlockingRuleScopeRequest? Scope,
    string? Format,
    string? Text
);

/// <param name="Invalid">The first lines that couldn't be read, at most 20.</param>
internal sealed record BlockingRuleImportResponse(int Added, int Duplicates, IReadOnlyList<string> Invalid);

/// <summary>One rule in a JSON export, which an import takes back.</summary>
internal sealed record BlockingRuleExport(
    ApiBlockAction Action,
    ApiRuleKind Kind,
    string Value,
    BlockingRuleScopeRequest Scope,
    string? Comment
);

internal sealed record BlockingMatch(ApiMatchSource Source, long? RuleId, long? ListId, string? ListName, string? Rule);

internal sealed record BlockingUnusedMatch(long ListId, string ListName, string Rule);

/// <param name="GroupId">Null in the device's own verdict.</param>
/// <param name="DeviceId">Null in a group's verdict.</param>
/// <param name="Matched">The rule or list line that decided; null when nothing matched.</param>
/// <param name="UnusedMatches">Lists that name the domain but this group doesn't use.</param>
internal sealed record BlockingCheckResponse(
    long? GroupId,
    string? DeviceId,
    ApiVerdict Verdict,
    BlockingMatch? Matched,
    IReadOnlyList<BlockingUnusedMatch> UnusedMatches
);

internal sealed record BlockingSettingsResponse(
    ApiBlockAnswer Answer,
    IReadOnlyList<string> CustomAddresses,
    long AnswerTtl,
    int UpdateIntervalHours,
    bool TxtReport,
    IReadOnlyList<string> BypassNetworks
);

internal sealed record BlockingSettingsRequest(
    ApiBlockAnswer? Answer,
    IReadOnlyList<string?>? CustomAddresses,
    long? AnswerTtl,
    int? UpdateIntervalHours,
    bool? TxtReport,
    IReadOnlyList<string?>? BypassNetworks
);

internal sealed record BlockingDevicePauseResponse(string DeviceId, DateTime Until);

/// <param name="Until">Null when not paused, and when paused until someone resumes.</param>
internal sealed record BlockingPauseResponse(
    bool Paused,
    DateTime? Until,
    IReadOnlyList<BlockingDevicePauseResponse> Devices
);

internal sealed record BlockingPauseRequest(int? Minutes);

/// <summary>
/// Blocking under /api/v1/blocking, in the blocking section: lists, groups, rules, the check, how a blocked name is
/// answered, and the network's pause. A device's own group and pause are under /devices.
/// </summary>
internal sealed class BlockingEndpoints
{
    public const int MaxPauseMinutes = 7 * 24 * 60;
    public const int MaxImportInvalid = 20;
    public const int MaxImportBytes = 4 * 1024 * 1024;

    private static readonly BlockingListPresetResponse[] Presets =
    [
        new(
            "Hagezi",
            "Hagezi Light",
            "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/adblock/light.txt",
            ApiListFormat.Adblock,
            "Ads and trackers, picked to break nothing."
        ),
        new(
            "Hagezi",
            "Hagezi Multi",
            "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/adblock/multi.txt",
            ApiListFormat.Adblock,
            "Ads, trackers, and telemetry. A good default."
        ),
        new(
            "Hagezi",
            "Hagezi Pro",
            "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/adblock/pro.txt",
            ApiListFormat.Adblock,
            "Stricter than Multi. Expect to allow a site now and then."
        ),
        new(
            "OISD",
            "OISD Small",
            "https://small.oisd.nl",
            ApiListFormat.Adblock,
            "Mostly ads, kept small."
        ),
        new(
            "OISD",
            "OISD Big",
            "https://big.oisd.nl",
            ApiListFormat.Adblock,
            "Ads, trackers, malware, and phishing, built to break nothing."
        ),
        new(
            "StevenBlack",
            "StevenBlack Unified",
            "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts",
            ApiListFormat.Hosts,
            "A long-running hosts file of ads and malware."
        ),
        new(
            "AdGuard",
            "AdGuard DNS filter",
            "https://adguardteam.github.io/AdGuardSDNSFilter/Filters/filter.txt",
            ApiListFormat.Adblock,
            "AdGuard's list for DNS blocking."
        ),
    ];

    private readonly IApiHost _host;

    // One settings change at a time, so two PUTs can't interleave their fields.
    private readonly SemaphoreSlim _settingsGate = new(1, 1);

    private BlockingEndpoints(IApiHost host)
    {
        _host = host;
    }

    private BlockingManager Blocking => _host.Blocking;

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        BlockingEndpoints endpoints = new(host);
        RouteGroupBuilder blocking = api.MapGroup("/blocking").RequireSection(PermissionSection.Blocking);

        blocking.MapGet("/lists", endpoints.ListLists);
        blocking.MapPost("/lists", endpoints.AddListAsync);
        blocking.MapPost("/lists/update", endpoints.UpdateAllLists);
        blocking.MapPatch("/lists/{id:long}", endpoints.PatchListAsync);
        blocking.MapDelete("/lists/{id:long}", endpoints.DeleteListAsync);
        blocking.MapPost("/lists/{id:long}/update", endpoints.UpdateList);
        blocking.MapGet("/list-presets", ListPresets);

        blocking.MapGet("/groups", endpoints.ListGroups);
        blocking.MapPost("/groups", endpoints.AddGroupAsync);
        blocking.MapPatch("/groups/{id:long}", endpoints.PatchGroupAsync);
        blocking.MapDelete("/groups/{id:long}", endpoints.DeleteGroupAsync);

        blocking.MapGet("/rules", endpoints.ListRules);
        blocking.MapPost("/rules", endpoints.AddRuleAsync);
        blocking.MapPost("/rules/import", endpoints.ImportRulesAsync);
        blocking.MapGet("/rules/export", endpoints.ExportRules);
        blocking.MapPatch("/rules/{id:long}", endpoints.PatchRuleAsync);
        blocking.MapDelete("/rules/{id:long}", endpoints.DeleteRuleAsync);

        blocking.MapGet("/check", endpoints.Check);

        blocking.MapGet("/settings", endpoints.GetSettings);
        blocking.MapPut("/settings", endpoints.ReplaceSettingsAsync);

        blocking.MapGet("/pause", endpoints.GetPause);
        blocking.MapPut("/pause", endpoints.PauseAsync);
        // Resuming is a change, not a removal, so it asks for modify where a DELETE would ask for delete.
        blocking.MapDelete("/pause", (Delegate)endpoints.ResumeAsync)
            .RequirePermission(PermissionSection.Blocking, PermissionFlag.Modify);
    }

    internal static BlockingPauseResponse Describe(BlockingPauseView pause) =>
        new(
            pause.Paused,
            pause.Until,
            [.. pause.Devices.Select(static d => new BlockingDevicePauseResponse(d.DeviceId, d.Until))]
        );

    /// <summary>Turns a change blocking refused into its 409 or 422.</summary>
    internal static ApiProblem Refused(BlockingChangeException refused)
    {
        if (refused.Conflict)
            return ApiProblem.Conflict(refused.Message);

        FieldErrors errors = new();
        errors.Add(refused.Field, refused.Message);
        return errors.ToProblem();
    }

    private static IResult ListPresets() => ApiJson.Ok(new ItemsResponse<BlockingListPresetResponse>(Presets));

    private static BlockingListResponse Describe(BlockingListView list) =>
        new(
            list.Id,
            list.Name,
            list.Source.Local ? null : list.Source.Value,
            list.Source.Local ? list.Source.Value : null,
            ToApi(list.Action),
            list.Format switch
            {
                BlockListFormat.Adblock => ApiListFormat.Adblock,
                BlockListFormat.Hosts => ApiListFormat.Hosts,
                BlockListFormat.Regex => ApiListFormat.Regex,
                _ => ApiListFormat.Domains,
            },
            list.Enabled,
            list.EntryCount,
            list.HitsToday,
            list.LastUpdatedAt,
            list.LastError
        );

    private static BlockingGroupResponse Describe(BlockingGroupView group) =>
        new(group.Id, group.Name, group.ListIds, group.DeviceCount, group.BuiltIn);

    /// <summary>The list source a body names, or null when it names none or a bad one, which adds to the errors.</summary>
    private static ListSource? SourceOf(string? url, string? file, FieldErrors errors)
    {
        if ((url is not null) && (file is not null))
        {
            errors.Add("file", "Give a url or a file, not both.");
            return null;
        }

        if (url is not null)
        {
            ListSource? address = ListSource.FromUrl(url);
            if (address is null)
                errors.Add("url", "Give the list's address, starting with http:// or https://.");

            return address;
        }

        if (file is null)
            return null;

        ListSource? local = ListSource.FromFileName(file);
        if (local is null)
        {
            errors.Add(
                "file",
                "Give the name of a file in the " + ListSource.LocalFolder + " folder, with no folder in it."
            );
        }

        return local;
    }

    private static ApiBlockAction ToApi(BlockingAction action) =>
        action == BlockingAction.Allow ? ApiBlockAction.Allow : ApiBlockAction.Block;

    private static BlockingAction FromApi(ApiBlockAction action) =>
        action == ApiBlockAction.Allow ? BlockingAction.Allow : BlockingAction.Block;

    private static ApiRuleKind ToApi(BlockingRuleKind kind) =>
        kind == BlockingRuleKind.Pattern ? ApiRuleKind.Pattern : ApiRuleKind.Domain;

    private static BlockingRuleKind FromApi(ApiRuleKind kind) =>
        kind == ApiRuleKind.Pattern ? BlockingRuleKind.Pattern : BlockingRuleKind.Domain;

    private IResult ListLists() =>
        ApiJson.Ok(new ItemsResponse<BlockingListResponse>([.. Blocking.Lists().Select(Describe)]));

    /// <summary>Adds a list to Everyone. Its first download runs after the answer and ends with a notice.</summary>
    private async Task<IResult> AddListAsync(HttpContext context, CancellationToken cancellationToken)
    {
        BlockingListRequest body = await ApiJson.ReadBodyAsync<BlockingListRequest>(context.Request, cancellationToken);

        FieldErrors errors = new();
        ListSource? source = SourceOf(body.Url, body.File, errors);
        if ((source is null) && (body.Url is null) && (body.File is null))
            errors.Add("url", FieldErrors.Required);
        if (body.Action is null)
            errors.Add("action", FieldErrors.Required);
        if (errors.Any || (source is null) || (body.Action is not ApiBlockAction action))
            return errors.ToProblem();

        try
        {
            BlockingListView list = await Blocking.AddListAsync(source, body.Name, FromApi(action));
            Logged(context, "Blocking list was added: " + list.Source.Value);
            return ApiJson.Created(Describe(list));
        }
        catch (BlockingChangeException refused)
        {
            return Refused(refused);
        }
    }

    /// <summary>
    /// Renames a list, turns it on or off, or moves it to a new address or file. A field left out or null stays.
    /// </summary>
    private async Task<IResult> PatchListAsync(HttpContext context, long id, CancellationToken cancellationToken)
    {
        BlockingListPatch body = await ApiJson.ReadBodyAsync<BlockingListPatch>(context.Request, cancellationToken);

        FieldErrors errors = new();
        ListSource? source = SourceOf(body.Url, body.File, errors);
        if (errors.Any)
            return errors.ToProblem();

        try
        {
            if (await Blocking.UpdateListAsync(id, body.Name, source, body.Enabled) is not BlockingListView list)
                return ApiProblem.NotFound();

            Logged(context, "Blocking list was changed: " + list.Source.Value);
            return ApiJson.Ok(Describe(list));
        }
        catch (BlockingChangeException refused)
        {
            return Refused(refused);
        }
    }

    private async Task<IResult> DeleteListAsync(HttpContext context, long id)
    {
        if (!await Blocking.DeleteListAsync(id))
            return ApiProblem.NotFound();

        Logged(context, "Blocking list " + id + " was deleted.");
        return TypedResults.NoContent();
    }

    /// <summary>Starts one list's download. The notice at its end says how it went.</summary>
    private IResult UpdateList(long id)
    {
        if (!Blocking.HasList(id))
            return ApiProblem.NotFound();

        _ = RunLoggedAsync(() => Blocking.RefreshListAsync(id, CancellationToken.None));
        return TypedResults.Accepted((string?)null);
    }

    private Accepted UpdateAllLists()
    {
        _ = RunLoggedAsync(() => Blocking.RefreshAllAsync(CancellationToken.None));
        return TypedResults.Accepted((string?)null);
    }

    private IResult ListGroups() =>
        ApiJson.Ok(new ItemsResponse<BlockingGroupResponse>([.. Blocking.Groups().Select(Describe)]));

    private async Task<IResult> AddGroupAsync(HttpContext context, CancellationToken cancellationToken)
    {
        BlockingGroupRequest body =
            await ApiJson.ReadBodyAsync<BlockingGroupRequest>(context.Request, cancellationToken);

        if (body.Name is null)
        {
            FieldErrors errors = new();
            errors.Add("name", FieldErrors.Required);
            return errors.ToProblem();
        }

        try
        {
            BlockingGroupView group = await Blocking.CreateGroupAsync(body.Name, body.ListIds ?? []);
            Logged(context, "Blocking group was added: " + group.Name);
            return ApiJson.Created(Describe(group));
        }
        catch (BlockingChangeException refused)
        {
            return Refused(refused);
        }
    }

    /// <summary>Renames a group, sets the lists it uses, or both. A field left out or null stays.</summary>
    private async Task<IResult> PatchGroupAsync(HttpContext context, long id, CancellationToken cancellationToken)
    {
        BlockingGroupRequest body =
            await ApiJson.ReadBodyAsync<BlockingGroupRequest>(context.Request, cancellationToken);

        try
        {
            if (await Blocking.UpdateGroupAsync(id, body.Name, body.ListIds) is not BlockingGroupView group)
                return ApiProblem.NotFound();

            Logged(context, "Blocking group was changed: " + group.Name);
            return ApiJson.Ok(Describe(group));
        }
        catch (BlockingChangeException refused)
        {
            return Refused(refused);
        }
    }

    private async Task<IResult> DeleteGroupAsync(HttpContext context, long id)
    {
        try
        {
            if (!await Blocking.DeleteGroupAsync(id))
                return ApiProblem.NotFound();
        }
        catch (BlockingChangeException refused)
        {
            return Refused(refused);
        }

        Logged(context, "Blocking group " + id + " was deleted.");
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Rules, oldest first, a page at a time. <c>action</c>, <c>kind</c>, and <c>scope</c> (<c>everyone</c>,
    /// <c>group:{id}</c>, <c>device:{id}</c>) keep the rules that match, and <c>q</c> those whose value or comment
    /// holds the text.
    /// </summary>
    private IResult ListRules(HttpRequest request)
    {
        int limit = ApiQuery.Limit(request.Query);
        long after = 0;
        if (ApiQuery.Single(request.Query, "cursor") is string cursor
            && !long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after))
        {
            return ApiProblem.BadRequest("cursor isn't one this list gave.");
        }

        string? action = ApiQuery.Single(request.Query, "action");
        string? kind = ApiQuery.Single(request.Query, "kind");
        string? scope = ApiQuery.Single(request.Query, "scope");
        string? q = ApiQuery.Single(request.Query, "q")?.Trim();

        if (action is not (null or "allow" or "block"))
            return ApiProblem.BadRequest("action must be allow or block.");
        if (kind is not (null or "domain" or "pattern"))
            return ApiProblem.BadRequest("kind must be domain or pattern.");

        long? groupId = null;
        string? deviceId = null;
        bool everyone = scope == "everyone";
        if ((scope is not null) && !everyone)
        {
            if (scope.StartsWith("group:", StringComparison.Ordinal)
                && long.TryParse(scope.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out long group))
            {
                groupId = group;
            }
            else if (scope.StartsWith("device:", StringComparison.Ordinal) && (scope.Length > 7))
            {
                deviceId = scope[7..];
            }
            else
            {
                return ApiProblem.BadRequest("scope must be everyone, group:{id}, or device:{id}.");
            }
        }

        Names names = ReadNames();
        List<BlockingRuleResponse> page =
        [
            .. Blocking.Rules()
                .Where(rule => rule.Id > after)
                .Where(rule => (action is null) || ((rule.Action == BlockingAction.Allow) == (action == "allow")))
                .Where(rule => (kind is null) || ((rule.Kind == BlockingRuleKind.Pattern) == (kind == "pattern")))
                .Where(rule => !everyone || ((rule.GroupId is null) && (rule.DeviceId is null)))
                .Where(rule => (groupId is null) || (rule.GroupId == groupId))
                .Where(rule => (deviceId is null) || (rule.DeviceId == deviceId))
                .Where(rule => string.IsNullOrEmpty(q)
                    || rule.Value.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (rule.Comment?.Contains(q, StringComparison.OrdinalIgnoreCase) == true))
                .Take(limit + 1)
                .Select(rule => Describe(rule, names)),
        ];

        string? next = page.Count > limit ? page[limit - 1].Id.ToString(CultureInfo.InvariantCulture) : null;
        if (page.Count > limit)
            page.RemoveAt(limit);

        return ApiJson.Ok(new BlockingRulePageResponse(page, next));
    }

    private async Task<IResult> AddRuleAsync(HttpContext context, CancellationToken cancellationToken)
    {
        BlockingRuleRequest body = await ApiJson.ReadBodyAsync<BlockingRuleRequest>(context.Request, cancellationToken);

        FieldErrors errors = new();
        if (body.Action is null)
            errors.Add("action", FieldErrors.Required);
        if (body.Kind is null)
            errors.Add("kind", FieldErrors.Required);
        if (body.Value is null)
            errors.Add("value", FieldErrors.Required);

        (long? groupId, string? deviceId) = Scope(body.Scope, errors);
        if (
            errors.Any
            || (body.Action is not ApiBlockAction action)
            || (body.Kind is not ApiRuleKind kind)
            || (body.Value is not string value)
        )
        {
            return errors.ToProblem();
        }

        try
        {
            BlockingRuleView rule =
                await Blocking.AddRuleAsync(FromApi(action), FromApi(kind), value, groupId, deviceId, body.Comment);
            Logged(context, "Blocking rule was added: " + rule.Action + " " + rule.Value);
            return ApiJson.Created(Describe(rule, ReadNames()));
        }
        catch (BlockingChangeException refused)
        {
            return Refused(refused);
        }
    }

    /// <summary>
    /// Changes a rule's action, value, scope, or comment. A field left out or null stays, and an empty comment clears
    /// it. A rule's kind can't change.
    /// </summary>
    private async Task<IResult> PatchRuleAsync(HttpContext context, long id, CancellationToken cancellationToken)
    {
        BlockingRuleRequest body = await ApiJson.ReadBodyAsync<BlockingRuleRequest>(context.Request, cancellationToken);

        if (Blocking.Rules().FirstOrDefault(rule => rule.Id == id) is not BlockingRuleView existing)
            return ApiProblem.NotFound();

        FieldErrors errors = new();
        if ((body.Kind is ApiRuleKind kind) && (FromApi(kind) != existing.Kind))
            errors.Add("kind", "A rule's kind can't change. Delete it and add another.");

        long? groupId = existing.GroupId;
        string? deviceId = existing.DeviceId;
        if (body.Scope is not null)
            (groupId, deviceId) = Scope(body.Scope, errors);

        if (errors.Any)
            return errors.ToProblem();

        try
        {
            BlockingRuleView? rule = await Blocking.UpdateRuleAsync(
                id,
                body.Action is ApiBlockAction action ? FromApi(action) : existing.Action,
                body.Value ?? existing.Value,
                groupId,
                deviceId,
                body.Comment ?? existing.Comment
            );
            if (rule is null)
                return ApiProblem.NotFound();

            Logged(context, "Blocking rule was changed: " + rule.Action + " " + rule.Value);
            return ApiJson.Ok(Describe(rule, ReadNames()));
        }
        catch (BlockingChangeException refused)
        {
            return Refused(refused);
        }
    }

    private async Task<IResult> DeleteRuleAsync(HttpContext context, long id)
    {
        if (!await Blocking.DeleteRuleAsync(id))
            return ApiProblem.NotFound();

        Logged(context, "Blocking rule " + id + " was deleted.");
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Adds many rules at once. <c>lines</c> takes a domain, a hosts line, or an Adblock line per line, with
    /// <c>#</c> comments, all added with the body's action and scope. <c>json</c> takes what the JSON export writes,
    /// each rule with its own action, kind, and scope.
    /// </summary>
    private async Task<IResult> ImportRulesAsync(HttpContext context, CancellationToken cancellationToken)
    {
        BlockingRuleImportRequest body =
            await ApiJson.ReadBodyAsync<BlockingRuleImportRequest>(context.Request, cancellationToken);

        FieldErrors errors = new();
        if (body.Format is not ("lines" or "json"))
            errors.Add("format", "Must be lines or json.");
        if (body.Text is null)
            errors.Add("text", FieldErrors.Required);
        else if (Encoding.UTF8.GetByteCount(body.Text) > MaxImportBytes)
            errors.Add("text", "Can hold at most " + (MaxImportBytes / (1024 * 1024)) + " MiB.");

        List<BlockingRuleExport> rules = [];
        List<string> invalid = [];
        void Invalid(string line)
        {
            if (invalid.Count < MaxImportInvalid)
                invalid.Add(FieldErrors.Shorten(line));
        }

        if (!errors.Any && (body.Text is string text))
        {
            if (body.Format == "json")
            {
                List<BlockingRuleExport>? parsed = null;
                try
                {
                    parsed = JsonSerializer.Deserialize(text, ApiJson.TypeInfo<List<BlockingRuleExport>>());
                }
                catch (JsonException)
                {
                    // Reported below.
                }

                if (parsed is null)
                    errors.Add("text", "Isn't the JSON a rule export writes.");
                else
                    rules = parsed;
            }
            else
            {
                if (body.Action is not ApiBlockAction action)
                {
                    errors.Add("action", FieldErrors.Required);
                }
                else
                {
                    BlockingRuleScopeRequest scope = body.Scope ?? new(ApiScopeType.Everyone, null);
                    foreach (string line in text.Split('\n'))
                    {
                        ListLine read = BlockingNames.ParseLine(line);
                        if (read.Kind == ListLineKind.Name)
                            rules.Add(new BlockingRuleExport(action, ApiRuleKind.Domain, read.Text, scope, null));
                        else if (!string.IsNullOrWhiteSpace(line) && (line.TrimStart()[0] is not ('#' or '!')))
                            Invalid(line.Trim());
                    }
                }
            }
        }

        if (errors.Any)
            return errors.ToProblem();

        int added = 0;
        int duplicates = 0;
        foreach (BlockingRuleExport rule in rules)
        {
            FieldErrors scopeErrors = new();
            (long? groupId, string? deviceId) = Scope(rule.Scope, scopeErrors);
            if (scopeErrors.Any)
            {
                Invalid(rule.Value);
                continue;
            }

            try
            {
                await Blocking.AddRuleAsync(
                    FromApi(rule.Action),
                    FromApi(rule.Kind),
                    rule.Value,
                    groupId,
                    deviceId,
                    rule.Comment
                );
                added++;
            }
            catch (BlockingChangeException refused) when (refused.Conflict)
            {
                duplicates++;
            }
            catch (BlockingChangeException)
            {
                Invalid(rule.Value);
            }
        }

        Logged(context, "Blocking rules were imported: " + added + " added.");
        return ApiJson.Ok(new BlockingRuleImportResponse(added, duplicates, invalid));
    }

    /// <summary>
    /// Every rule as JSON an import takes back, or with <c>format=lines</c> the domains of one <c>action</c> and
    /// <c>scope</c> as plain text for other tools.
    /// </summary>
    private IResult ExportRules(HttpRequest request)
    {
        string format = ApiQuery.Single(request.Query, "format") ?? "json";
        List<BlockingRuleView> rules = Blocking.Rules();

        if (format == "json")
        {
            List<BlockingRuleExport> export =
            [
                .. rules.Select(static rule => new BlockingRuleExport(
                    ToApi(rule.Action),
                    ToApi(rule.Kind),
                    rule.Value,
                    rule.DeviceId is string device ? new BlockingRuleScopeRequest(ApiScopeType.Device, device)
                    : rule.GroupId is long group
                        ? new BlockingRuleScopeRequest(ApiScopeType.Group, group.ToString(CultureInfo.InvariantCulture))
                        : new BlockingRuleScopeRequest(ApiScopeType.Everyone, null),
                    rule.Comment
                )),
            ];
            return ApiJson.Ok(export);
        }

        if (format != "lines")
            return ApiProblem.BadRequest("format must be json or lines.");

        string action = ApiQuery.Single(request.Query, "action") ?? "block";
        string scope = ApiQuery.Single(request.Query, "scope") ?? "everyone";
        if (action is not ("allow" or "block"))
            return ApiProblem.BadRequest("action must be allow or block.");

        StringBuilder lines = new();
        foreach (BlockingRuleView rule in rules)
        {
            string ruleScope = rule.DeviceId is string device ? "device:" + device
                : rule.GroupId is long group ? "group:" + group.ToString(CultureInfo.InvariantCulture)
                : "everyone";

            if ((rule.Kind == BlockingRuleKind.Domain)
                && ((rule.Action == BlockingAction.Allow) == (action == "allow"))
                && (ruleScope == scope))
            {
                lines.Append(rule.Value).Append('\n');
            }
        }

        return TypedResults.Text(lines.ToString(), "text/plain", Encoding.UTF8);
    }

    /// <summary>
    /// What blocking decides for <c>domain</c>: one verdict per group, and the device's own first when
    /// <c>device</c> names one. A pause is ignored and no hit is counted.
    /// </summary>
    private IResult Check(HttpRequest request)
    {
        if (ApiQuery.Single(request.Query, "domain") is not string text
            || !ApiDomainName.TryNormalize(text, out string domain))
        {
            return ApiProblem.BadRequest("domain must be a domain name.");
        }

        string? deviceId = ApiQuery.Single(request.Query, "device");
        if ((deviceId is not null) && (_host.Devices.Get(deviceId) is null))
            return ApiProblem.BadRequest("No device has this ID.");

        List<BlockingGroupView> groups = Blocking.Groups();
        List<BlockingCheckResponse> items = [];

        if (deviceId is not null)
        {
            long groupId = Blocking.GroupOf(deviceId);
            items.Add(CheckOne(domain, groups.Single(g => g.Id == groupId), deviceId, own: true));
        }

        foreach (BlockingGroupView group in groups)
            items.Add(CheckOne(domain, group, null, own: false));

        return ApiJson.Ok(new ItemsResponse<BlockingCheckResponse>(items));
    }

    private BlockingCheckResponse CheckOne(string domain, BlockingGroupView group, string? deviceId, bool own)
    {
        (BlockingVerdict verdict, List<(BlockingList List, string Rule, bool Exception)> matches) =
            Blocking.Check(domain, group.Id, deviceId);

        BlockingMatch? matched = verdict.Source switch
        {
            BlockingSource.Rule => new BlockingMatch(ApiMatchSource.Rule, verdict.RuleId, null, null, verdict.Rule),
            BlockingSource.List => new BlockingMatch(
                ApiMatchSource.List,
                null,
                verdict.ListId,
                matches.FirstOrDefault(m => m.List.Id == verdict.ListId).List?.Name,
                verdict.Rule
            ),
            _ => null,
        };

        return new BlockingCheckResponse(
            own ? null : group.Id,
            own ? deviceId : null,
            verdict.Blocked ? ApiVerdict.Blocked : ApiVerdict.Allowed,
            matched,
            [
                .. matches
                    .Where(m => !group.ListIds.Contains(m.List.Id))
                    .Select(static m => new BlockingUnusedMatch(m.List.Id, m.List.Name, m.Rule)),
            ]
        );
    }

    private IResult GetSettings() => ApiJson.Ok(DescribeSettings());

    private async Task<IResult> ReplaceSettingsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        BlockingSettingsRequest body =
            await ApiJson.ReadBodyAsync<BlockingSettingsRequest>(context.Request, cancellationToken);

        await _settingsGate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            if (body.Answer is null)
                errors.Add("answer", FieldErrors.Required);

            List<IPAddress> addresses = errors.List(
                body.CustomAddresses,
                "customAddresses",
                static (string value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? address) =>
                    IPAddress.TryParse(value, out address),
                "Must be an IP address."
            );
            uint answerTtl = errors.Ttl(body.AnswerTtl, "answerTtl");
            const int MaxHours = BlockingManager.MaxUpdateIntervalHours;
            int interval = errors.Number(body.UpdateIntervalHours, "updateIntervalHours", 0, MaxHours);
            bool txtReport = errors.Flag(body.TxtReport, "txtReport");
            List<NetworkAddress> bypass = errors.Networks(body.BypassNetworks, "bypassNetworks");

            bool customWithNone = (body.Answer == ApiBlockAnswer.CustomAddress) && (addresses.Count == 0);
            if (customWithNone && !errors.Has("customAddresses"))
                errors.Add("customAddresses", "Give at least one address to answer with.");

            if (errors.Any || (body.Answer is not ApiBlockAnswer answer))
                return errors.ToProblem();

            DnsServer server = _host.DnsServer;
            server.BlockingType = answer switch
            {
                ApiBlockAnswer.NxDomain => DnsServerBlockingType.NxDomain,
                ApiBlockAnswer.CustomAddress => DnsServerBlockingType.CustomAddress,
                _ => DnsServerBlockingType.AnyAddress,
            };
            server.CustomBlockingARecords =
            [
                .. addresses.Where(static a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(static a => new DnsARecordData(a)),
            ];
            server.CustomBlockingAAAARecords =
            [
                .. addresses.Where(static a => a.AddressFamily == AddressFamily.InterNetworkV6)
                    .Select(static a => new DnsAAAARecordData(a)),
            ];
            server.BlockingAnswerTtl = answerTtl;
            server.AllowTxtBlockingReport = txtReport;
            server.BlockingBypassList = bypass;

            await Blocking.SetUpdateIntervalAsync(interval);
            await _host.SaveSettingsAsync();
            Logged(context, "Blocking settings were updated.");
            return ApiJson.Ok(DescribeSettings());
        }
        finally
        {
            _settingsGate.Release();
        }
    }

    private BlockingSettingsResponse DescribeSettings()
    {
        DnsServer server = _host.DnsServer;
        return new BlockingSettingsResponse(
            server.BlockingType switch
            {
                DnsServerBlockingType.NxDomain => ApiBlockAnswer.NxDomain,
                DnsServerBlockingType.CustomAddress => ApiBlockAnswer.CustomAddress,
                _ => ApiBlockAnswer.ZeroAddress,
            },
            [
                .. (server.CustomBlockingARecords ?? []).Select(static a => a.Address.ToString()),
                .. (server.CustomBlockingAAAARecords ?? []).Select(static a => a.Address.ToString()),
            ],
            server.BlockingAnswerTtl,
            Blocking.UpdateIntervalHours,
            server.AllowTxtBlockingReport,
            [.. (server.BlockingBypassList ?? []).Select(static network => network.ToString())]
        );
    }

    private IResult GetPause() => ApiJson.Ok(Describe(Blocking.Pause()));

    /// <summary>Pauses all blocking for the network: for <c>minutes</c>, or with null until someone resumes.</summary>
    private async Task<IResult> PauseAsync(HttpContext context, CancellationToken cancellationToken)
    {
        BlockingPauseRequest body =
            await ApiJson.ReadBodyAsync<BlockingPauseRequest>(context.Request, cancellationToken);

        if (body.Minutes is int minutes && ((minutes < 1) || (minutes > MaxPauseMinutes)))
        {
            FieldErrors errors = new();
            errors.Add("minutes", "Must be from 1 to " + MaxPauseMinutes + ", or null to pause until resumed.");
            return errors.ToProblem();
        }

        await Blocking.PauseAsync(body.Minutes);
        string length = body.Minutes is int m ? " for " + m + " minutes." : " until resumed.";
        Logged(context, "Blocking was paused" + length);
        return ApiJson.Ok(Describe(Blocking.Pause()));
    }

    private async Task<IResult> ResumeAsync(HttpContext context)
    {
        await Blocking.ResumeAsync();
        Logged(context, "Blocking was resumed.");
        return ApiJson.Ok(Describe(Blocking.Pause()));
    }

    /// <summary>The group or device a rule's scope names; everyone when the scope is absent.</summary>
    private static (long? GroupId, string? DeviceId) Scope(BlockingRuleScopeRequest? scope, FieldErrors errors)
    {
        switch (scope?.Type)
        {
            case null or ApiScopeType.Everyone:
                return (null, null);

            case ApiScopeType.Group:
                if (long.TryParse(scope.Id, NumberStyles.None, CultureInfo.InvariantCulture, out long groupId))
                    return (groupId, null);

                errors.Add("scope", "A group scope needs the group's ID.");
                return (null, null);

            default:
                if (!string.IsNullOrEmpty(scope.Id))
                    return (null, scope.Id);

                errors.Add("scope", "A device scope needs the device's ID.");
                return (null, null);
        }
    }

    /// <summary>The names rules show their scopes by, read once for a whole list.</summary>
    private Names ReadNames() =>
        new(
            Blocking.Groups().ToDictionary(static g => g.Id, static g => g.Name),
            _host.Devices.List(DateTime.MinValue)
                .ToDictionary(static d => d.Id, static d => d.Name, StringComparer.Ordinal)
        );

    private static BlockingRuleResponse Describe(BlockingRuleView rule, Names names)
    {
        BlockingRuleScope scope =
            rule.DeviceId is string device
                ? new BlockingRuleScope(ApiScopeType.Device, device, names.Devices.GetValueOrDefault(device))
            : rule.GroupId is long group
                ? new BlockingRuleScope(
                    ApiScopeType.Group,
                    group.ToString(CultureInfo.InvariantCulture),
                    names.Groups.GetValueOrDefault(group)
                )
            : new BlockingRuleScope(ApiScopeType.Everyone, null, null);

        return new BlockingRuleResponse(
            rule.Id,
            ToApi(rule.Action),
            ToApi(rule.Kind),
            rule.Value,
            scope,
            rule.HitsToday,
            rule.CreatedAt,
            rule.Comment
        );
    }

    private void Logged(HttpContext context, string message) =>
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] " + message
        );

    private async Task RunLoggedAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            _host.Log.Write(ex);
        }
    }

    private sealed record Names(Dictionary<long, string> Groups, Dictionary<string, string?> Devices);
}
