using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Devices;
using Xunit;

namespace DnsServerCore.Tests.Devices;

/// <summary>Matching a MAC to its registry row by longest prefix, and telling random addresses apart.</summary>
public sealed class VendorTableTests
{
    private static readonly VendorTable Table = Build(
        (VendorBlock.MaL, "MA-L,0050C2,IEEE Registration Authority,Piscataway"),
        (VendorBlock.Iab, "IAB,0050C2ABC,Iab Holder,Austin"),
        (VendorBlock.MaL, "MA-L,70B3D5,IEEE Registration Authority,Piscataway"),
        (VendorBlock.MaS, "MA-S,70B3D5123,MaS Holder,Silea"),
        (VendorBlock.MaL, "MA-L,3C24F0,Big Maker,Somewhere"),
        (VendorBlock.MaM, "MA-M,3C24F01,MaM Holder,Faridabad"),
        (VendorBlock.Cid, "CID,0A1B2C,Cid Holder,Hsinchu"),
        (VendorBlock.MaL, "MA-L,02608C,3COM,Santa Clara"),
        (VendorBlock.MaL, "MA-L,AA0000,DIGITAL EQUIPMENT CORPORATION,Littleton"),
        (VendorBlock.MaM, "MA-M,741AE09,Private,")
    );

    public static TheoryData<string, string?, string?, int> Matches =>
        new()
        {
            { "00:50:C2:AB:C1:23", "Iab Holder", "IAB", 36 },
            { "00:50:C2:AB:CF:FF", "Iab Holder", "IAB", 36 },
            { "00:50:C2:AB:D0:00", "IEEE Registration Authority", "MA-L", 24 },
            { "70:B3:D5:12:3F:FF", "MaS Holder", "MA-S", 36 },
            { "70:B3:D5:12:40:00", "IEEE Registration Authority", "MA-L", 24 },
            { "3C:24:F0:10:00:00", "MaM Holder", "MA-M", 28 },
            { "3C:24:F0:1F:FF:FF", "MaM Holder", "MA-M", 28 },
            { "3C:24:F0:20:00:00", "Big Maker", "MA-L", 24 },
            { "3C:24:F0:0F:FF:FF", "Big Maker", "MA-L", 24 },
            { "0A:1B:2C:00:00:01", "Cid Holder", "CID", 24 },
            { "02:60:8C:12:34:56", "3COM", "MA-L", 24 },
            { "AA:00:00:12:34:56", "DIGITAL EQUIPMENT CORPORATION", "MA-L", 24 },
            { "74:1A:E0:9F:00:01", "Private", "MA-M", 28 },
            { "00:11:22:33:44:55", null, null, 0 },
            { "12:34:56:78:9A:BC", null, null, 0 },
        };

    [Theory]
    [MemberData(nameof(Matches))]
    public void AMac_TakesItsLongestMatchingPrefix(string mac, string? name, string? registry, int bits)
    {
        VendorMatch? match = Table.Find(Mac(mac));

        if ((name is null) || (registry is null))
        {
            Assert.Null(match);
            return;
        }

        Assert.Equal(new VendorMatch(name, Registries.Block(registry), bits), match);
    }

    public static TheoryData<string, bool> Randomized =>
        new()
        {
            // The local bit is the second-lowest bit of the first octet: x2, x6, xA, and xE.
            { "12:34:56:78:9A:BC", true },
            { "06:00:00:00:00:01", true },
            { "1E:2A:3B:00:00:01", true },
            { "FE:FF:FF:FF:FF:FF", true },
            { "0A:1B:2C:00:00:01", false },
            { "02:60:8C:12:34:56", false },
            { "AA:00:00:12:34:56", false },
            { "00:11:22:33:44:55", false },
            { "3C:24:F0:1F:FF:FF", false },
            { "01:00:5E:00:00:01", false },
        };

    [Theory]
    [MemberData(nameof(Randomized))]
    public void AMac_IsRandomizedOnlyWithTheLocalBitAndNoRegistryRow(string mac, bool randomized)
    {
        MacAddress address = Mac(mac);

        Assert.Equal(randomized, VendorTable.IsRandomized(address, Table.Find(address)));
    }

    [Theory]
    [InlineData("MA-L", 10_000)]
    [InlineData("MA-M", 1_000)]
    [InlineData("MA-S", 1_000)]
    [InlineData("IAB", 1_000)]
    [InlineData("CID", 100)]
    public void ARegistryBelowItsMinimumRowCount_IsRefused(string registry, int minimum)
    {
        VendorBlock block = Registries.Block(registry);
        Dictionary<VendorBlock, byte[]> files = Registries.Valid();
        StringBuilder text = new(Registries.Header);
        Registries.AppendFiller(text, block, minimum - 1);
        files[block] = Encoding.UTF8.GetBytes(text.ToString());

        Assert.False(VendorTable.TryParse(files, out _, out string? error));
        Assert.StartsWith(
            VendorBlocks.FileName(block) + " has " + (minimum - 1).ToString("N0", CultureInfo.InvariantCulture),
            error
        );

        Registries.AppendFiller(text, block, 1, minimum - 1);
        files[block] = Encoding.UTF8.GetBytes(text.ToString());
        Assert.True(VendorTable.TryParse(files, out _, out error), error);
    }

    [Fact]
    public void AMissingRegistry_IsRefused()
    {
        Dictionary<VendorBlock, byte[]> files = Registries.Valid();
        files.Remove(VendorBlock.Cid);

        Assert.False(VendorTable.TryParse(files, out _, out string? error));
        Assert.Equal("cid.csv is missing.", error);
    }

    [Fact]
    public void ADamagedRegistry_IsRefusedNamingItsFile()
    {
        Dictionary<VendorBlock, byte[]> files = Registries.Valid();
        files[VendorBlock.MaM] = Encoding.UTF8.GetBytes("<html>Service Unavailable</html>");

        Assert.False(VendorTable.TryParse(files, out _, out string? error));
        Assert.Equal("mam.csv: The file is an HTML or JSON page, not the registry.", error);
    }

    [Fact]
    public void TheVersion_DependsOnTheRowsNotTheirOrder()
    {
        VendorTable forward = Build((VendorBlock.MaL, "MA-L,286FB9,A,x"), (VendorBlock.MaL, "MA-L,38E2CA,B,x"));
        VendorTable reversed = Build((VendorBlock.MaL, "MA-L,38E2CA,B,y"), (VendorBlock.MaL, "MA-L,286FB9,A,y"));
        VendorTable renamed = Build((VendorBlock.MaL, "MA-L,286FB9,A,x"), (VendorBlock.MaL, "MA-L,38E2CA,C,x"));

        Assert.Equal(forward.Version, reversed.Version);
        Assert.NotEqual(forward.Version, renamed.Version);
        Assert.Equal(16, forward.Version.Length);
    }

    /// <summary>The snapshot that ships with the server passes the checks a download must pass.</summary>
    [Fact]
    public async Task TheBundledSnapshot_LoadsAndKnowsRealBlocks()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        using DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
        await using VendorRegistry registry = await VendorRegistry.OpenAsync(
            data.Porter,
            Path.Combine(AppContext.BaseDirectory, "vendors"),
            log,
            FakeIeee.Unreachable,
            TimeProvider.System,
            TestContext.Current.CancellationToken
        );

        VendorTable? table = await registry.GetTableAsync();

        Assert.NotNull(table);
        foreach (VendorBlock block in VendorBlocks.All)
            Assert.True(table.Count(block) >= VendorBlocks.MinimumRows(block), block.ToString());

        Assert.Equal("3COM", table.Find(Mac("02:60:8C:12:34:56"))?.Name);
        Assert.Equal(VendorBlock.MaS, table.Find(Mac("70:B3:D5:06:0F:FF"))?.Block);
        Assert.Equal(VendorBlock.Iab, table.Find(Mac("00:50:C2:F7:1F:FF"))?.Block);

        VendorRegistryStatus status = await registry.GetStatusAsync();
        Assert.NotNull(status.RefreshedAt);
        Assert.Null(status.LastError);
    }

    internal static MacAddress Mac(string text) =>
        MacAddress.TryParse(text, out MacAddress mac) ? mac : throw new ArgumentException("Not a MAC: " + text);

    internal static VendorTable Build(params (VendorBlock Block, string Line)[] rows) =>
        VendorTable.TryParse(Registries.Valid(rows), out VendorTable? table, out string? error)
            ? table
            : throw new InvalidOperationException(error);
}
