#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Rebinding;

internal sealed record RebindingOptionsRow(bool Enabled, bool Imported);

/// <param name="Kind">A <see cref="RebindingEntryKind"/>.</param>
internal sealed record RebindingEntryRow(long Kind, string Value);

internal enum RebindingEntryKind
{
    PrivateNetwork = 0,
    PrivateDomain = 1,
    BypassNetwork = 2,
}

[CommandDatabase(DatabaseName.Porter)]
internal static partial class RebindingCommands
{
    [DatabaseCommand("Sql/SelectRebindingOptions.sql")]
    public static partial IAsyncEnumerable<RebindingOptionsRow> SelectRebindingOptionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Sets whether protection is on, and notes that the app's settings need no more looking for.</summary>
    [DatabaseCommand("Sql/UpdateRebindingOptions.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateRebindingOptionsAsync(
        SqliteConnection connection,
        bool enabled,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectRebindingEntries.sql")]
    public static partial IAsyncEnumerable<RebindingEntryRow> SelectRebindingEntriesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteRebindingEntries.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteRebindingEntriesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Adds an entry. One already there is left as it is.</summary>
    [DatabaseCommand("Sql/InsertRebindingEntry.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertRebindingEntryAsync(
        SqliteConnection connection,
        long kind,
        string value,
        CancellationToken cancellationToken
    );
}

/// <summary>What rebinding protection goes by. Never changed once made, so the query path reads it with no lock.
/// </summary>
/// <param name="PrivateNetworks">An answer's address in one of these is a rebinding attempt.</param>
/// <param name="PrivateDomains">Lower-case names that, with the names under them, may point there.</param>
/// <param name="BypassNetworks">Clients whose answers are never filtered.</param>
internal sealed record RebindingSettings(
    bool Enabled,
    IReadOnlyList<NetworkAddress> PrivateNetworks,
    IReadOnlyList<string> PrivateDomains,
    IReadOnlyList<NetworkAddress> BypassNetworks
)
{
    /// <summary>
    /// Whether a name is a private domain or under one. Asked only about a record already found to point into a
    /// private network, which is rare, so the short list is searched as it is.
    /// </summary>
    public bool IsPrivateDomain(string name)
    {
        string domain = name.ToLowerInvariant();
        while (true)
        {
            if (PrivateDomains.Contains(domain, StringComparer.Ordinal))
                return true;

            int dot = domain.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0)
                return false;

            domain = domain[(dot + 1)..];
        }
    }
}

/// <summary>
/// Protection from DNS rebinding, which upstream had as an app: a name on the internet answering with an address
/// inside the house, so a web page can reach devices there. An answer the server resolved loses every A and AAAA
/// record whose address is in a private network, unless the record's name is in a private domain. Answers from the
/// server's own zones are left alone, since pointing a name inward there is deliberate, and so are blocked answers.
/// The settings live in porter.db. The first start takes them from the app's config when there is one; otherwise a
/// new server starts with protection on, and an imported upstream config, which had no protection, starts with it off.
/// </summary>
internal sealed class RebindingProtection
{
    private readonly Database _database;
    private volatile RebindingSettings _settings;

    private RebindingProtection(Database database, RebindingSettings settings)
    {
        _database = database;
        _settings = settings;
    }

    public RebindingSettings Settings => _settings;

    /// <exception cref="InvalidDataException">The app's config is there and can't be read. Nothing was imported.
    /// </exception>
    /// <param name="newServer">This start made a new server rather than importing an upstream config.</param>
    public static async Task<RebindingProtection> OpenAsync(
        Database database,
        string? configFolder,
        bool newServer,
        LogManager log,
        CancellationToken cancellationToken
    )
    {
        (RebindingOptionsRow options, List<RebindingEntryRow> entries) = await database.RunAsync(
            static async (c, ct) => (
                await RebindingCommands.SelectRebindingOptionsAsync(c, ct).SingleAsync(ct),
                await RebindingCommands.SelectRebindingEntriesAsync(c, ct).ToListAsync(ct)
            ),
            cancellationToken
        );

        RebindingProtection protection = new(database, FromRows(options.Enabled, entries));
        if (options.Imported)
            return protection;

        RebindingSettings? found = configFolder is null ? null : ReadAppConfig(configFolder);
        if (found is not null)
        {
            log.Write(
                "Rebinding protection imported the DNS Rebinding Protection app's settings into porter.db: it is "
                + (found.Enabled ? "on" : "off") + ", with " + found.PrivateNetworks.Count + " private networks and "
                + found.PrivateDomains.Count + " private domains."
            );
        }

        // Saving also notes that the app's settings were looked for, so no later start looks again.
        RebindingSettings defaults = protection.Settings with { Enabled = newServer };
        await protection.SetAsync(found ?? defaults, cancellationToken);
        return protection;
    }

    /// <summary>Saves the settings and puts them in use.</summary>
    public async Task SetAsync(RebindingSettings settings, CancellationToken cancellationToken)
    {
        RebindingSettings normalized = settings with
        {
            PrivateDomains =
            [
                .. settings.PrivateDomains
                    .Select(static domain => domain.Trim().TrimEnd('.').ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal),
            ],
        };

        await _database.RunAsync((c, ct) => WriteAsync(c, normalized, ct), cancellationToken);
        _settings = normalized;
    }

    private static async Task WriteAsync(
        SqliteConnection connection,
        RebindingSettings normalized,
        CancellationToken cancellationToken
    )
    {
        await DataStore.UseFullSyncAsync(connection, cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        await RebindingCommands.UpdateRebindingOptionsAsync(c, normalized.Enabled, ct).ExecuteAsync(ct);
        await RebindingCommands.DeleteRebindingEntriesAsync(c, ct).ExecuteAsync(ct);
        foreach (NetworkAddress network in normalized.PrivateNetworks)
            await InsertAsync(c, RebindingEntryKind.PrivateNetwork, network.ToString(), ct);

        foreach (string domain in normalized.PrivateDomains)
            await InsertAsync(c, RebindingEntryKind.PrivateDomain, domain, ct);

        foreach (NetworkAddress network in normalized.BypassNetworks)
            await InsertAsync(c, RebindingEntryKind.BypassNetwork, network.ToString(), ct);

        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// The response without the records that point a public name into a private network, or the response itself
    /// when it has none. Called for every answer, so it leaves at the first reason not to look.
    /// </summary>
    public DnsDatagram Filter(IPEndPoint remoteEP, DnsDatagram response)
    {
        RebindingSettings settings = _settings;
        if (!settings.Enabled || response.AuthoritativeAnswer || (response.Answer.Count == 0))
            return response;

        if (response.Tag is DnsServerResponseType.Blocked)
            return response;

        IReadOnlyList<DnsResourceRecord> answer = response.Answer;
        int first = -1;
        for (int i = 0; i < answer.Count; i++)
        {
            if (IsAttempt(settings, answer[i]))
            {
                first = i;
                break;
            }
        }

        if (first < 0)
            return response;

        IPAddress client = remoteEP.Address;
        foreach (NetworkAddress network in settings.BypassNetworks)
        {
            if (network.Contains(client))
                return response;
        }

        List<DnsResourceRecord> kept = new(answer.Count - 1);
        for (int i = 0; i < answer.Count; i++)
        {
            if ((i < first) || ((i > first) && !IsAttempt(settings, answer[i])))
                kept.Add(answer[i]);
        }

        return response.Clone(kept);
    }

    private static bool IsAttempt(RebindingSettings settings, DnsResourceRecord record)
    {
        IPAddress address;
        switch (record.RDATA)
        {
            case DnsARecordData a when record.Type == DnsResourceRecordType.A:
                address = a.Address;
                break;

            case DnsAAAARecordData aaaa when record.Type == DnsResourceRecordType.AAAA:
                address = aaaa.Address;
                break;

            default:
                return false;
        }

        foreach (NetworkAddress network in settings.PrivateNetworks)
        {
            if (network.Contains(address))
                return !settings.IsPrivateDomain(record.Name);
        }

        return false;
    }

    private static Task InsertAsync(
        SqliteConnection connection,
        RebindingEntryKind kind,
        string value,
        CancellationToken cancellationToken
    ) =>
        RebindingCommands.InsertRebindingEntryAsync(connection, (long)kind, value, cancellationToken)
            .ExecuteAsync(cancellationToken);

    private static RebindingSettings FromRows(bool enabled, List<RebindingEntryRow> entries)
    {
        IEnumerable<string> Of(RebindingEntryKind kind) =>
            entries.Where(entry => entry.Kind == (long)kind).Select(static entry => entry.Value);

        return new RebindingSettings(
            enabled,
            [.. Of(RebindingEntryKind.PrivateNetwork).Select(NetworkAddress.Parse)],
            [.. Of(RebindingEntryKind.PrivateDomain)],
            [.. Of(RebindingEntryKind.BypassNetwork).Select(NetworkAddress.Parse)]
        );
    }

    /// <summary>
    /// The settings in the DNS Rebinding Protection app's config, found under apps by what the config holds, since
    /// the folder is named whatever the app was installed as. Null when no app's config is that one.
    /// </summary>
    private static RebindingSettings? ReadAppConfig(string configFolder)
    {
        string apps = Path.Combine(configFolder, "apps");
        if (!Directory.Exists(apps))
            return null;

        foreach (string folder in Directory.GetDirectories(apps).Order(StringComparer.Ordinal))
        {
            string config = Path.Combine(folder, "dnsApp.config");
            if (!File.Exists(config))
                continue;

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(
                    File.ReadAllText(config),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }
                );
            }
            catch (JsonException)
            {
                // Another app's config, in a form of its own.
                continue;
            }

            using (document)
            {
                JsonElement root = document.RootElement;
                if ((root.ValueKind != JsonValueKind.Object)
                    || !root.TryGetProperty("privateNetworks", out JsonElement networks)
                    || !root.TryGetProperty("privateDomains", out JsonElement domains))
                {
                    continue;
                }

                try
                {
                    return new RebindingSettings(
                        !root.TryGetProperty("enableProtection", out JsonElement enabled)
                            || (enabled.ValueKind != JsonValueKind.False),
                        [.. Strings(networks).Select(NetworkAddress.Parse)],
                        [.. Strings(domains)],
                        root.TryGetProperty("bypassNetworks", out JsonElement bypass)
                            ? [.. Strings(bypass).Select(NetworkAddress.Parse)]
                            : []
                    );
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
                {
                    throw new InvalidDataException(
                        "Rebinding protection could not import '" + config + "' into porter.db: " + ex.Message
                        + " Fix or remove the file and start again.",
                        ex
                    );
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> Strings(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(static item => item.GetString() ?? "").Where(static s => s.Length > 0)
            : [];
}
