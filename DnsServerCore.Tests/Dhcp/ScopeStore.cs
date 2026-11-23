using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Dhcp;
using DnsServerCore.Tests.Auth;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>A DHCP server's scopes opened over porter.db in a config folder, as the web service opens them.</summary>
internal static class ScopeStore
{
    /// <summary>
    /// A server with no DNS server behind it, so leases write no DNS records, on a fake network, so a scope turns on
    /// without binding port 67.
    /// </summary>
    public static DhcpServer NewServer(ConfigFolder folder, LogManager log, FakeDhcpNetwork? network = null) =>
        new(folder.PathOf("scopes"), log) { Network = network ?? new FakeDhcpNetwork() };

    /// <summary>
    /// Opens porter.db and loads the server's scopes from it, importing scope files or making the default scope the
    /// first time.
    /// </summary>
    public static async Task OpenAsync(DhcpServer server, string configFolder)
    {
        DataStore data = await DataStore.OpenAsync(configFolder, TestContext.Current.CancellationToken);
        await server.OpenAsync(data.Porter, TestContext.Current.CancellationToken);
        await server.StartAsync();
    }

    /// <summary>The names in porter.db's dhcp_scopes table, sorted.</summary>
    public static async Task<List<string>> NamesAsync(string configFolder) =>
        [
            .. (await AuthStore.RowsAsync(configFolder, "SELECT name FROM dhcp_scopes"))
                .Select(static row => (string)(row[0] ?? ""))
                .Order(StringComparer.Ordinal),
        ];

    /// <summary>The scope of that name as porter.db holds it, read on a connection of its own, or null.</summary>
    public static async Task<StoredScope?> ReadAsync(string configFolder, string name)
    {
        SqliteConnectionStringBuilder connectionString = new()
        {
            DataSource = Path.Combine(configFolder, DataStore.FileName(DatabaseName.Porter)),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };

        SqliteDataSource database = new(connectionString.ToString());
        await using SqliteConnection connection =
            await database.OpenConnectionAsync(TestContext.Current.CancellationToken);

        List<StoredScope> scopes =
            await StoredScope.ReadAllAsync(connection, TestContext.Current.CancellationToken) ?? [];
        return scopes.SingleOrDefault(scope => scope.Scope.Name == name);
    }

    /// <summary>
    /// Everything a scope holds, one line each: its range and settings, every option it hands out, its exclusions,
    /// reservations, leases, and declined addresses. Two scopes compare equal exactly when they hold the same data.
    /// Leases and declined addresses are sorted, since they are held in hash-ordered tables; times are to the
    /// millisecond, as porter.db keeps them; the DNS servers of a scope that hands out the server's own address are
    /// left out, since they come from the host.
    /// </summary>
    public static List<string> Describe(Scope scope)
    {
        string s = "scope " + scope.Name + " ";

        List<string> lines =
        [
            s + "enabled " + scope.Enabled + " range " + scope.StartingAddress + "-" + scope.EndingAddress + " mask "
                + scope.SubnetMask,
            s + "lease " + scope.LeaseTimeDays + "d " + scope.LeaseTimeHours + "h " + scope.LeaseTimeMinutes
                + "m offerDelay " + scope.OfferDelayTime,
            s + "ping " + scope.PingCheckEnabled + " " + scope.PingCheckTimeout + " " + scope.PingCheckRetries,
            s + "domain '" + scope.DomainName + "' search " + Join(scope.DomainSearchList),
            s + "dns updates " + scope.DnsUpdates + " overwrite " + scope.DnsOverwriteForDynamicLease + " ttl "
                + scope.DnsTtl,
            s + "server " + scope.ServerAddress + " host '" + scope.ServerHostName + "' boot '" + scope.BootFileName
                + "' router " + scope.RouterAddress,
            s + "dns servers " + (scope.UseThisDnsServer ? "this server" : Join(scope.DnsServers)),
            s + "wins " + Join(scope.WinsServers) + " ntp " + Join(scope.NtpServers) + " ntp names "
                + Join(scope.NtpServerDomainNames),
            s + "capwap " + Join(scope.CAPWAPAcIpAddresses) + " tftp " + Join(scope.TftpServerAddresses),
            s + "routes " + Join(
                scope.StaticRoutes?.Select(static r => r.Destination + "/" + r.SubnetMask + ">" + r.Router)
            ),
            s + "vendor " + Join(
                scope.VendorInfo?.Select(static info => info.Key + "=" + Convert.ToHexString(info.Value.Information))
            ),
            s + "options " + Join(
                scope.GenericOptions?.Select(
                    static option => (int)option.Code + "=" + Convert.ToHexString(option.RawValue)
                )
            ),
            s + "exclusions " + Join(
                scope.Exclusions?.Select(static exclusion => exclusion.StartingAddress + "-" + exclusion.EndingAddress)
            ),
            s + "only reserved " + scope.AllowOnlyReservedLeases + " block local macs "
                + scope.BlockLocallyAdministeredMacAddresses + " ignore client id "
                + scope.IgnoreClientIdentifierOption,
        ];

        lines.AddRange(
            scope.ReservedLeases.Select(lease => s + "reservation " + LeaseLine(lease)).Order(StringComparer.Ordinal)
        );
        lines.AddRange(
            scope.Leases.Values.Select(lease => s + "lease " + LeaseLine(lease)).Order(StringComparer.Ordinal)
        );
        lines.AddRange(
            scope.DeclinedAddresses
                .Select(declined => s + "declined " + declined.Key + " until " + Ms(declined.Value))
                .Order(StringComparer.Ordinal)
        );

        return lines;
    }

    private static string LeaseLine(Lease lease) =>
        string.Join(
            " ",
            lease.ClientIdentifier,
            lease.Type,
            "'" + lease.HostName + "'",
            Convert.ToHexString(lease.HardwareAddress),
            lease.Address,
            "'" + lease.Comments + "'",
            Ms(lease.LeaseObtained),
            Ms(lease.LeaseExpires)
        );

    /// <summary>The items, with none and an empty list read the same, as the scope file reads them back.</summary>
    private static string Join<T>(IEnumerable<T>? items) => string.Join(",", items ?? []);

    private static long Ms(DateTime time) => StoredTime.From(time).ToUnixTimeMilliseconds();
}
