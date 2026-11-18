using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// The Advanced Blocking app installed in a running server from a zip of its build output, the way
/// an app is uploaded to the server. Clients are told apart by the client subnet option (see
/// <see cref="LoopbackServer"/>), and by which of the server's two ports the query arrived on.
/// </summary>
public sealed class AdvancedBlockingEndToEndTests : IClassFixture<AdvancedBlockingEndToEndTests.Running>
{
    private const string AppBlocked = "app-blocked.example";
    private const string AppAllowed = "ok.app-blocked.example";
    private const string AppListed = "app-listed.example";
    private const string RegexBlocked = "ads.example";
    private const string KidsOnly = "games.example";
    private const string CoreAllowed = "core-allowed.app-blocked.example";
    private const string KidsAddress = "192.0.2.66";
    private const string UpstreamAddress = "198.51.100.40";

    private static readonly IPAddress Kid = IPAddress.Parse("192.0.2.20");
    private static readonly IPAddress Adult = IPAddress.Parse("192.0.2.21");

    private readonly Running _running;

    public AdvancedBlockingEndToEndTests(Running running)
    {
        _running = running;
    }

    private LoopbackServer Harness => _running.Harness;

    [Theory]
    [InlineData(AppBlocked)]
    [InlineData("sub." + AppBlocked)]
    [InlineData(AppListed)]
    [InlineData(RegexBlocked)]
    public async Task NameTheAppBlocks_IsNxDomainForTheDefaultGroup(string name)
    {
        // Waiting for the list to load asked the upstream about the listed name, so count from here.
        int before = Harness.Upstream.QueriesFor(name);

        DnsDatagram response = await Harness.QueryAsync(name);

        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.Empty(response.Answer);
        DnsResourceRecord soa = Assert.Single(response.Authority);
        Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
        Assert.Equal(before, Harness.Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task AppAllowRule_OverridesTheAppBlockOnItsParent()
    {
        DnsDatagram response = await Harness.QueryAsync(AppAllowed);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Equal(IPAddress.Parse(UpstreamAddress), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
    }

    // Records current behavior: the server's own allowed zone is checked before any app, so it
    // overrides an app's block for every client.
    [Fact]
    public async Task BuiltInAllowedZone_OverridesTheAppBlock()
    {
        DnsDatagram response = await Harness.QueryAsync(CoreAllowed);

        Assert.Equal(IPAddress.Parse(UpstreamAddress), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
    }

    [Fact]
    public async Task TxtQuery_ReportsTheGroupAndBlockedDomain()
    {
        DnsDatagram response = await Harness.QueryAsync("sub." + AppBlocked, DnsResourceRecordType.TXT);

        DnsResourceRecord txt = Assert.Single(response.Answer);
        Assert.Equal(
            "source=advanced-blocking-app; group=everyone; domain=" + AppBlocked,
            ((DnsTXTRecordData)txt.RDATA).GetText()
        );
    }

    [Fact]
    public async Task KidsClient_GetsItsGroupsBlockingAddress()
    {
        DnsDatagram response = await Harness.QueryAsync(KidsOnly, client: Kid);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Equal(IPAddress.Parse(KidsAddress), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
    }

    [Fact]
    public async Task KidsClient_IsNotBlockedByAnotherGroupsRules()
    {
        DnsDatagram response = await Harness.QueryAsync(AppBlocked, client: Kid);

        Assert.Equal(IPAddress.Parse(UpstreamAddress), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
    }

    [Fact]
    public async Task OtherClients_AreNotBlockedByTheKidsRules()
    {
        DnsDatagram fromAdult = await Harness.QueryAsync(KidsOnly, client: Adult);
        DnsDatagram fromLoopback = await Harness.QueryAsync(KidsOnly);

        Assert.Equal(IPAddress.Parse(UpstreamAddress), ResolutionTests.AddressOf(Assert.Single(fromAdult.Answer)));
        Assert.Equal(IPAddress.Parse(UpstreamAddress), ResolutionTests.AddressOf(Assert.Single(fromLoopback.Answer)));
    }

    [Fact]
    public async Task QueryOnTheMappedPort_UsesThatPortsGroup_EvenForAKidsClient()
    {
        IPEndPoint bypassPort = Harness.EndPoints[1];

        DnsDatagram blockedForAll = await Harness.QueryAsync(AppBlocked, endPoint: bypassPort);
        DnsDatagram blockedForKids = await Harness.QueryAsync(KidsOnly, client: Kid, endPoint: bypassPort);

        Assert.Equal(IPAddress.Parse(UpstreamAddress), ResolutionTests.AddressOf(Assert.Single(blockedForAll.Answer)));
        Assert.Equal(IPAddress.Parse(UpstreamAddress), ResolutionTests.AddressOf(Assert.Single(blockedForKids.Answer)));
    }

    // Records current behavior: pausing the server's blocking leaves app blocking on.
    [Fact]
    public async Task TemporaryPause_DoesNotPauseTheApp()
    {
        DnsServer server = Harness.Server;
        try
        {
            server.BlockListZoneManager.TemporaryDisableBlocking(1, new IPEndPoint(IPAddress.Loopback, 0), "e2e");

            DnsDatagram response = await Harness.QueryAsync(AppBlocked);

            Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        }
        finally
        {
            server.EnableBlocking = true;
        }
    }

    public sealed class Running : IAsyncLifetime
    {
        private const string AppName = "AdvancedBlocking";

        private static readonly string[] AppFiles =
            ["AdvancedBlockingApp.dll", "AdvancedBlockingApp.deps.json", "TechnitiumLibrary.IO.dll"];

        private LoopbackServer? _harness;

        internal LoopbackServer Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public async ValueTask InitializeAsync()
        {
            _harness = await LoopbackServer.StartAsync(endPointCount: 2);
            DnsServer server = _harness.Server;

            string[] names =
            [
                AppBlocked,
                "sub." + AppBlocked,
                AppAllowed,
                AppListed,
                RegexBlocked,
                KidsOnly,
                CoreAllowed,
            ];
            foreach (string name in names)
                _harness.Upstream.SetAddress(name, UpstreamAddress);

            Assert.True(server.AllowedZoneManager.AllowZone(CoreAllowed));

            Uri listUri = new(_harness.Folder.PathOf("app-block.txt"));
            await File.WriteAllLinesAsync(listUri.LocalPath, [AppListed], TestContext.Current.CancellationToken);

            using MemoryStream zip = BuildAppZip(AppConfig(_harness.EndPoints[1], listUri));
            await server.DnsApplicationManager.InstallApplicationAsync(AppName, zip);

            Assert.Single(server.DnsApplicationManager.DnsRequestBlockingHandlers);

            // The app loads its lists on a thread pool item, so wait for the listed name to block.
            await DnsRequest.WaitUntilAsync(
                async () => (await _harness.QueryAsync(AppListed)).RCODE == DnsResponseCode.NxDomain,
                "the app's block list to load"
            );
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }

        private static string AppConfig(IPEndPoint bypassPort, Uri listUri) => $$"""
            {
              "enableBlocking": true,
              "blockingAnswerTtl": 30,
              "blockListUrlUpdateIntervalHours": 24,
              "localEndPointGroupMap": {
                "{{bypassPort}}": "bypass"
              },
              "networkGroupMap": {
                "0.0.0.0/0": "everyone",
                "[::]/0": "everyone",
                "{{Kid}}": "kids"
              },
              "groups": [
                {
                  "name": "everyone",
                  "enableBlocking": true,
                  "allowTxtBlockingReport": true,
                  "blockAsNxDomain": true,
                  "blockingAddresses": ["0.0.0.0", "::"],
                  "allowed": ["{{AppAllowed}}"],
                  "blocked": ["{{AppBlocked}}"],
                  "allowListUrls": [],
                  "blockListUrls": ["{{listUri.AbsoluteUri}}"],
                  "allowedRegex": [],
                  "blockedRegex": ["^ads\\."],
                  "regexAllowListUrls": [],
                  "regexBlockListUrls": [],
                  "adblockListUrls": []
                },
                {
                  "name": "kids",
                  "enableBlocking": true,
                  "allowTxtBlockingReport": true,
                  "blockAsNxDomain": false,
                  "blockingAddresses": ["{{KidsAddress}}"],
                  "allowed": [],
                  "blocked": ["{{KidsOnly}}"],
                  "allowListUrls": [],
                  "blockListUrls": [],
                  "allowedRegex": [],
                  "blockedRegex": [],
                  "regexAllowListUrls": [],
                  "regexBlockListUrls": [],
                  "adblockListUrls": []
                },
                {
                  "name": "bypass",
                  "enableBlocking": false,
                  "allowTxtBlockingReport": true,
                  "blockAsNxDomain": true,
                  "blockingAddresses": ["0.0.0.0", "::"],
                  "allowed": [],
                  "blocked": [],
                  "allowListUrls": [],
                  "blockListUrls": [],
                  "allowedRegex": [],
                  "blockedRegex": [],
                  "regexAllowListUrls": [],
                  "regexBlockListUrls": [],
                  "adblockListUrls": []
                }
              ]
            }
            """;

        /// <summary>
        /// The app's build output without the shared assemblies the server already loads, plus a
        /// config with no network lists in place of the sample config the build copies.
        /// </summary>
        private static MemoryStream BuildAppZip(string config)
        {
            string output = typeof(AdvancedBlockingEndToEndTests).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(static attribute => attribute.Key == "AdvancedBlockingAppOutput")
                .Value ?? throw new InvalidOperationException("No path to the app's build output.");

            MemoryStream stream = new();
            using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string file in AppFiles)
                    zip.CreateEntryFromFile(Path.Combine(output, file), file);

                ZipArchiveEntry entry = zip.CreateEntry("dnsApp.config");
                using StreamWriter writer = new(entry.Open());
                writer.Write(config);
            }

            stream.Position = 0;
            return stream;
        }
    }
}
