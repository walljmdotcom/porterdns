using System;
using System.Collections.Generic;
using DnsServerCore.ApplicationCommon;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The parent-domain walk both blocking implementations use: the name, then the text after each dot.
/// </summary>
public sealed class ParentZoneLookupTests
{
    private static readonly string[] Zones = ["blocked.example", "xn--bcher-kva.example", "tld", "a.b."];

    private static readonly string[] ZonesWithRoot = ["", "blocked.example"];

    public static TheoryData<string, string?> Rows() => new()
    {
        { "blocked.example", "blocked.example" },
        { "www.blocked.example", "blocked.example" },
        { "a.b.c.blocked.example", "blocked.example" },
        { "a..blocked.example", "blocked.example" },
        { "example", null },
        { "notblocked.example", null },
        { "blocked.example.other", null },
        // Lookups are ordinal. Callers lowercase first.
        { "Blocked.Example", null },
        { "WWW.blocked.example", "blocked.example" },
        { "www.xn--bcher-kva.example", "xn--bcher-kva.example" },
        { "www.bücher.example", null },
        { "tld", "tld" },
        { "host.tld", "tld" },
        { "tld.", null },
        { "blocked.example.", null },
        { "x.a.b.", "a.b." },
        { "", null },
        { ".", null },
    };

    public static TheoryData<string, string?> RootRows() => new()
    {
        { "", "" },
        { "single", null },
        { "a.single", null },
        // A trailing dot leaves empty text after it, which is the root name.
        { "single.", "" },
        { ".", "" },
        { "www.blocked.example", "blocked.example" },
        { "www.blocked.example.", "" },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void Dictionary_FindsTheClosestZoneHoldingTheName(string domain, string? expected)
    {
        AssertDictionaryFinds(Zones, domain, expected);
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void HashSet_FindsTheClosestZoneHoldingTheName(string domain, string? expected)
    {
        AssertHashSetFinds(Zones, domain, expected);
    }

    [Theory]
    [MemberData(nameof(RootRows))]
    public void Dictionary_TriesTheRootOnlyForTheRootOrATrailingDot(string domain, string? expected)
    {
        AssertDictionaryFinds(ZonesWithRoot, domain, expected);
    }

    [Theory]
    [MemberData(nameof(RootRows))]
    public void HashSet_TriesTheRootOnlyForTheRootOrATrailingDot(string domain, string? expected)
    {
        AssertHashSetFinds(ZonesWithRoot, domain, expected);
    }

    [Fact]
    public void Lookups_AllocateNothing()
    {
        Dictionary<string, int> dictionary = [];
        HashSet<string> set = [];
        foreach (string zone in Zones)
        {
            dictionary.Add(zone, 1);
            set.Add(zone);
        }

        static void Walk(Dictionary<string, int> dictionary, HashSet<string> set)
        {
            ParentZoneLookup.TryFind(dictionary, "a.b.c.d.miss.example", out _, out _);
            ParentZoneLookup.TryFind(dictionary, "www.blocked.example", out _, out _);
            ParentZoneLookup.TryFind(set, "a.b.c.d.miss.example", out _);
            ParentZoneLookup.TryFind(set, "www.blocked.example", out _);
        }

        Walk(dictionary, set);
        long allocated = Allocations.LowestOf(
            () =>
            {
                for (int i = 0; i < 1000; i++)
                    Walk(dictionary, set);
            }
        );

        Assert.Equal(0, allocated);
    }

    private static void AssertDictionaryFinds(string[] zones, string domain, string? expected)
    {
        Dictionary<string, int> dictionary = [];
        for (int i = 0; i < zones.Length; i++)
            dictionary.Add(zones[i], i);

        bool found = ParentZoneLookup.TryFind(dictionary, domain, out string? zone, out int value);

        Assert.Equal((expected is not null, expected), (found, zone));
        if (expected is not null)
        {
            // The zone comes back as the instance the dictionary holds, not a new string.
            Assert.Same(zones[value], zone);
        }
    }

    private static void AssertHashSetFinds(string[] zones, string domain, string? expected)
    {
        HashSet<string> set = [.. zones];

        bool found = ParentZoneLookup.TryFind(set, domain, out string? zone);

        Assert.Equal((expected is not null, expected), (found, zone));
        if (expected is not null)
            Assert.Same(Array.Find(zones, z => z == expected), zone);
    }
}
