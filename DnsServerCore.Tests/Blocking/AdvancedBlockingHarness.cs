using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AdvancedBlocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// An Advanced Blocking app in a temp folder with a fake host.
/// </summary>
internal sealed class AdvancedBlockingHarness : IAsyncDisposable
{
    private readonly ConfigFolder _folder = new();

    public AdvancedBlockingHarness()
    {
        Server = new FakeDnsServer(_folder.Path);
        Directory.CreateDirectory(BlockListCacheFolder);
    }

    public FakeDnsServer Server { get; }

    public App App { get; } = new();

    private string BlockListCacheFolder => _folder.PathOf("blocklists");

    /// <summary>A list file in the temp folder, for a file:// list URL.</summary>
    public Uri WriteList(string name, IEnumerable<string> lines)
    {
        string path = _folder.PathOf(name);
        File.WriteAllLines(path, lines);
        return new Uri(path);
    }

    /// <summary>
    /// Puts a list where the app keeps its last download of <paramref name="url"/>, so the app
    /// reads it instead of fetching the URL.
    /// </summary>
    public void SeedDownloadedList(string url, IEnumerable<string> lines)
    {
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(new Uri(url).AbsoluteUri)));
        File.WriteAllLines(Path.Combine(BlockListCacheFolder, name), lines);
    }

    public Task InitializeAsync(string config) => App.InitializeAsync(Server, config);

    public Task<bool> IsAllowedAsync(string domain, string client) =>
        App.IsAllowedAsync(DnsRequest.For(domain), new IPEndPoint(IPAddress.Parse(client), 50000));

    public Task<DnsDatagram?> BlockAsync(
        string domain,
        string client,
        DnsResourceRecordType type = DnsResourceRecordType.A
    ) => App.ProcessRequestAsync(DnsRequest.For(domain, type), new IPEndPoint(IPAddress.Parse(client), 50000));

    public async Task<bool> IsBlockedAsync(string domain, string client) => await BlockAsync(domain, client) is not null;

    public ValueTask DisposeAsync()
    {
        App.Dispose();
        _folder.Dispose();
        return ValueTask.CompletedTask;
    }
}
