using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// Cache misses are resolved by a pool of resolver workers, at most
/// <see cref="DnsServerCore.Dns.DnsServer.MaxConcurrentResolutionsPerCore"/> times the core count at once.
/// The upstream holds each reply back so that the misses overlap.
/// </summary>
public sealed class ResolverWorkerTests
{
    // Long enough that every worker is busy before the first reply, even on a loaded machine.
    private static readonly TimeSpan UpstreamDelay = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData((ushort)1)]
    [InlineData((ushort)100)]
    public async Task ConcurrentDistinctMisses_AreAllAnswered_WithAtMostOneUpstreamQueryPerWorker(ushort perCore)
    {
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        harness.Server.MaxConcurrentResolutionsPerCore = perCore;
        harness.Upstream.ResponseDelay = UpstreamDelay;

        // Three times as many misses as one worker per core can take at once.
        int cores = Environment.ProcessorCount;
        string[] names = [.. Enumerable.Range(1, cores * 3).Select(static i => $"miss-{i}.workers.example")];
        for (int i = 0; i < names.Length; i++)
            harness.Upstream.SetAddress(names[i], AddressFor(i));

        DnsDatagram[] responses = await Task.WhenAll(names.Select(name => harness.QueryAsync(name)));

        for (int i = 0; i < names.Length; i++)
        {
            Assert.Equal(DnsResponseCode.NoError, responses[i].RCODE);
            Assert.Equal(IPAddress.Parse(AddressFor(i)), ResolutionTests.AddressOf(Assert.Single(responses[i].Answer)));
            Assert.Equal(1, harness.Upstream.QueriesFor(names[i]));
        }

        if (perCore == 1)
            Assert.Equal(cores, harness.Upstream.MaxInFlight);
        else
            Assert.InRange(harness.Upstream.MaxInFlight, cores + 1, names.Length);
    }

    [Fact]
    public async Task RaisingTheLimit_WhileMissesWait_StartsThemBeforeTheFirstRepliesArrive()
    {
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        harness.Server.MaxConcurrentResolutionsPerCore = 1;
        harness.Upstream.ResponseDelay = UpstreamDelay;

        int cores = Environment.ProcessorCount;
        string[] names = [.. Enumerable.Range(1, cores * 3).Select(static i => $"raise-{i}.workers.example")];
        for (int i = 0; i < names.Length; i++)
            harness.Upstream.SetAddress(names[i], AddressFor(i));

        Task<DnsDatagram>[] queries = [.. names.Select(name => harness.QueryAsync(name))];
        await DnsRequest.WaitUntilAsync(() => harness.Upstream.MaxInFlight >= cores, "one miss per worker in flight");
        harness.Server.MaxConcurrentResolutionsPerCore = 3;

        DnsDatagram[] responses = await Task.WhenAll(queries);

        Assert.Equal(3, harness.Server.MaxConcurrentResolutionsPerCore);
        Assert.All(responses, static response => Assert.Equal(DnsResponseCode.NoError, response.RCODE));
        Assert.InRange(harness.Upstream.MaxInFlight, cores + 1, names.Length);
    }

    [Fact]
    public async Task NewServer_UsesTheDefaultLimit()
    {
        await using LoopbackServer harness = await LoopbackServer.StartAsync();

        Assert.Equal(
            DnsServer.DEFAULT_MAX_CONCURRENT_RESOLUTIONS_PER_CORE,
            harness.Server.MaxConcurrentResolutionsPerCore
        );
    }

    [Fact]
    public async Task IdenticalConcurrentQueries_ShareOneUpstreamQuery()
    {
        const string name = "same.workers.example";
        const int queries = 20;

        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        harness.Upstream.ResponseDelay = UpstreamDelay;
        harness.Upstream.SetAddress(name, "198.51.100.200");

        DnsDatagram[] responses =
            await Task.WhenAll(Enumerable.Range(0, queries).Select(_ => harness.QueryAsync(name)));

        Assert.All(responses, static response =>
        {
            Assert.Equal(DnsResponseCode.NoError, response.RCODE);
            Assert.Equal(IPAddress.Parse("198.51.100.200"), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
        });
        Assert.Equal(1, harness.Upstream.QueriesFor(name));
    }

    private static string AddressFor(int index) => $"198.51.{100 + (index / 250)}.{1 + (index % 250)}";
}
