using System;
using System.Linq;
using DnsServerCore.Blocking;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The set of names a block list or a scope's rules hold, and which entry covers a name asked for: the name itself or
/// its closest parent, and a <c>*.name</c> entry only for the names under it.
/// </summary>
public sealed class DomainSetTests
{
    /// <summary>Entries as rules write them, a name asked for, and the entry that covers it, or null for none.</summary>
    public static TheoryData<string[], string, string?> Matches() => new()
    {
        { ["example.com"], "example.com", "example.com" },
        { ["example.com"], "a.b.example.com", "example.com" },
        { ["example.com", "b.example.com"], "a.b.example.com", "b.example.com" },
        { ["example.com"], "badexample.com", null },
        { ["example.com"], "example.co", null },
        { ["a.example.com"], "example.com", null },
        { ["com"], "x.com", "com" },
        { ["example.com"], "com", null },
        { ["*.example.com"], "example.com", null },
        { ["*.example.com"], "a.example.com", "*.example.com" },
        { ["*.example.com"], "x.a.example.com", "*.example.com" },
        { ["*.a.example.com", "example.com"], "x.a.example.com", "example.com" },
        { ["*.example.com", "a.example.com"], "x.a.example.com", "a.example.com" },
        { ["example.com"], "exämple.com", null },
        { ["example.com"], "ä.example.com", "example.com" },
        { ["example.com"], new string('a', 300) + ".example.com", "example.com" },
        { ["example.com"], "", null },
        { [], "example.com", null },
        { ["xn--bcher-kva.example", "_dmarc.example.com", "a-b.example"], "x._dmarc.example.com", "_dmarc.example.com" },
        { ["xn--bcher-kva.example"], "www.xn--bcher-kva.example", "xn--bcher-kva.example" },
    };

    [Theory]
    [MemberData(nameof(Matches))]
    public void TryMatch_FindsTheClosestEntryThatCovers(string[] entries, string name, string? expected)
    {
        foreach (bool trimmed in (bool[])[false, true])
        {
            DomainSet set = Make(entries);
            if (trimmed)
                set.TrimExcess();

            Assert.Equal(expected is not null, set.TryMatch(name, out string? entry));
            Assert.Equal(expected, entry);
        }
    }

    /// <summary>
    /// A set grown past many resizes finds every name it holds and none it doesn't, before and after it is trimmed,
    /// takes each name once, and takes more after a trim.
    /// </summary>
    [Fact]
    public void ManyNames_AreAllFound_ThroughEveryResize()
    {
        const int Count = 20_000;
        DomainSet set = new();
        for (int i = 0; i < Count; i++)
            Assert.True(set.Add(Name($"n{i}.list.example")));

        Assert.False(set.Add(Name("n7.list.example")));
        Assert.True(set.Add(Name("*.n7.list.example")));
        Assert.False(set.Add(Name("*.n7.list.example")));
        Assert.Equal(Count + 1, set.Count);

        foreach (bool trimmed in (bool[])[false, true])
        {
            if (trimmed)
                set.TrimExcess();

            for (int i = 0; i < Count; i++)
            {
                Assert.True(set.TryMatch($"www.n{i}.list.example", out string? entry));
                Assert.Equal($"n{i}.list.example", entry);
                Assert.False(set.TryMatch($"n{i}.other.example", out _));
            }
        }

        Assert.True(set.Add(Name("late.example")));
        Assert.True(set.TryMatch("late.example", out _));
        Assert.Equal(Count + 2, set.Count);
    }

    /// <summary>Names no list name can be are refused rather than stored in a form that would never match.</summary>
    [Theory]
    [InlineData("exämple.com")]
    [InlineData("例え.jp")]
    public void ANameThatIsntAscii_IsRefused(string name) =>
        Assert.Throws<ArgumentException>(() => new DomainSet().Add(Name(name)));

    [Fact]
    public void ANameOverTheDnsLimit_IsRefused() =>
        Assert.Throws<ArgumentException>(() => new DomainSet().Add(Name(new string('a', 256))));

    /// <summary>A name no entry covers costs nothing to look up, walk of its parents included.</summary>
    [Fact]
    public void AMiss_AllocatesNothing()
    {
        DomainSet set = Make([.. Enumerable.Range(0, 1000).Select(static i => $"n{i}.list.example"), "*.wild.example"]);
        set.TrimExcess();
        set.TryMatch("a.b.c.d.miss.example", out _);

        long allocated = Allocations.LowestOf(
            () =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    set.TryMatch("a.b.c.d.miss.example", out _);
                    set.TryMatch("wild.example", out _);
                }
            }
        );

        Assert.Equal(0, allocated);
    }

    private static DomainSet Make(string[] entries)
    {
        DomainSet set = new();
        foreach (string entry in entries)
            set.Add(Name(entry));

        return set;
    }

    private static ListLine Name(string entry) =>
        entry.StartsWith("*.", StringComparison.Ordinal)
            ? new ListLine(ListLineKind.Name, entry[2..], true)
            : new ListLine(ListLineKind.Name, entry, false);
}
