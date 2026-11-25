using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Fixtures;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using TechnitiumLibrary.Net.Proxy;
using Xunit;

namespace DnsServerCore.Tests.Config;

/// <summary>
/// The bare server the config, zone, and DHCP tests build on. Upstream's config files are import-only:
/// <see cref="SettingsImportTests"/> checks dns.config, webservice.config, and log.config, and
/// <see cref="Blocking.BlockingImportTests"/> checks the blocking files.
/// </summary>
public sealed class ServerConfigCompatibilityTests
{
    internal static DnsServer NewServer(ConfigFolder folder, LogManager log)
    {
        string dohwww = Path.Combine(folder.Path, "dohwww");
        Directory.CreateDirectory(dohwww);

        IReadOnlyList<IPEndPoint> localEndPoints = [new IPEndPoint(IPAddress.Loopback, 0)];
        return new DnsServer(folder.Path, dohwww, localEndPoints, log, "fixture-test");
    }
}
