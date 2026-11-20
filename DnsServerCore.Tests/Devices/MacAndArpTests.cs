using System.Collections.Generic;
using System.Linq;
using DnsServerCore.Devices;
using Xunit;

namespace DnsServerCore.Tests.Devices;

/// <summary>MAC address text in the forms the ARP table, leases, and people write; and the ARP table.</summary>
public sealed class MacAndArpTests
{
    [Theory]
    [InlineData("3c:24:f0:1a:2b:3c")]
    [InlineData("3C:24:F0:1A:2B:3C")]
    [InlineData("3C-24-F0-1A-2B-3C")]
    [InlineData("3c24f01a2b3c")]
    public void AMac_ReadsInEveryCommonForm_AndWritesUppercaseWithColons(string text)
    {
        Assert.True(MacAddress.TryParse(text, out MacAddress mac));
        Assert.Equal(0x3C24F01A2B3CUL, mac.Value);
        Assert.Equal("3C:24:F0:1A:2B:3C", mac.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("3C:24:F0:1A:2B")]
    [InlineData("3C:24:F0:1A:2B:3C:4D")]
    [InlineData("3C:24-F0:1A:2B:3C")]
    [InlineData("3C.24.F0.1A.2B.3C")]
    [InlineData("3G:24:F0:1A:2B:3C")]
    [InlineData("3c24f01a2b3")]
    [InlineData("+c24f01a2b3c")]
    [InlineData(" 3C:24:F0:1A:2B:3C")]
    public void TextThatIsNotAMac_IsRefused(string text)
    {
        Assert.False(MacAddress.TryParse(text, out _));
    }

    [Theory]
    [InlineData("02:00:00:00:00:00", true, false)]
    [InlineData("00:00:00:00:00:00", false, false)]
    [InlineData("01:00:5E:00:00:01", false, true)]
    [InlineData("FF:FF:FF:FF:FF:FF", true, true)]
    [InlineData("FC:00:00:00:00:00", false, false)]
    public void TheFirstOctetsLowBits_MarkLocalAndGroupAddresses(string text, bool local, bool group)
    {
        Assert.True(MacAddress.TryParse(text, out MacAddress mac));
        Assert.Equal(local, mac.IsLocallyAdministered);
        Assert.Equal(group, mac.IsGroup);
    }

    [Fact]
    public void FromBytes_ReadsSixOctetsInOrder()
    {
        Assert.Equal("3C:24:F0:1A:2B:3C", MacAddress.FromBytes([0x3C, 0x24, 0xF0, 0x1A, 0x2B, 0x3C]).ToString());
    }

    private const string ArpHeader =
        "IP address       HW type     Flags       HW address            Mask     Device\n";

    public static TheoryData<string, string, string[]> ArpTables =>
        new()
        {
            {
                "complete entries",
                ArpHeader
                    + "192.168.1.1      0x1         0x2         3c:24:f0:1a:2b:3c     *        eth0\n"
                    + "192.168.1.20     0x1         0x2         da:a1:19:00:00:01     *        eth0\n",
                ["192.168.1.1 3C:24:F0:1A:2B:3C", "192.168.1.20 DA:A1:19:00:00:01"]
            },
            {
                "incomplete entry left out",
                ArpHeader + "192.168.1.30     0x1         0x0         00:00:00:00:00:00     *        eth0\n",
                []
            },
            {
                "permanent entry, flags 0x6, kept",
                ArpHeader + "192.168.1.40     0x1         0x6         3c:24:f0:1a:2b:40     *        eth0\n",
                ["192.168.1.40 3C:24:F0:1A:2B:40"]
            },
            {
                "complete but all-zero MAC left out",
                ArpHeader + "192.168.1.50     0x1         0x2         00:00:00:00:00:00     *        eth0\n",
                []
            },
            {
                "multicast MAC left out",
                ArpHeader + "192.168.1.60     0x1         0x2         01:00:5e:00:00:01     *        eth0\n",
                []
            },
            {
                "garbled lines skipped",
                ArpHeader
                    + "not an address   0x1         0x2         3c:24:f0:1a:2b:3c     *        eth0\n"
                    + "192.168.1.70     0x1         0xZZ        3c:24:f0:1a:2b:70     *        eth0\n"
                    + "192.168.1.71     0x1         0x2         not-a-mac             *        eth0\n"
                    + "192.168.1.72\n"
                    + "\n"
                    + "192.168.1.73     0x1         0x2         3c:24:f0:1a:2b:73     *        eth0",
                ["192.168.1.73 3C:24:F0:1A:2B:73"]
            },
            { "header only", ArpHeader, [] },
            { "empty", "", [] },
        };

    [Theory]
    [MemberData(nameof(ArpTables))]
    public void TheArpTable_KeepsOnlyResolvedUnicastEntries(string because, string text, string[] expected)
    {
        IReadOnlyList<ArpEntry> entries = ProcNetArpSource.Parse(text);

        Assert.True(
            expected.SequenceEqual(entries.Select(static entry => entry.Address + " " + entry.Mac)),
            because + ": " + string.Join(", ", entries)
        );
    }
}
