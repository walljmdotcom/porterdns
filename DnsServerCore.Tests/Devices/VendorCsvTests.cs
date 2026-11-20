using System;
using System.Collections.Generic;
using System.Text;
using DnsServerCore.Devices;
using Xunit;

namespace DnsServerCore.Tests.Devices;

/// <summary>Reading one IEEE registry file, including the damaged and foreign files a download can bring.</summary>
public sealed class VendorCsvTests
{
    private const string Header = Registries.Header;

    public static TheoryData<string, string, string> ReadableRows =>
        new()
        {
            { "plain", "MA-L,286FB9,Katun Corporation,7760 France Ave S\r\n", "Katun Corporation" },
            { "quoted comma", "MA-L,286FB9,\"Nokia Bell Co., Ltd.\",\"No.388, Shanghai\"\r\n", "Nokia Bell Co., Ltd." },
            { "doubled quotes", "MA-L,286FB9,\"UAB \"\"Teltonika\"\"\",Vilnius LT\r\n", "UAB \"Teltonika\"" },
            { "line break in a quoted address", "MA-L,286FB9,Acme,\"Line one\r\nLine two\"\r\n", "Acme" },
            { "LF line ends", "MA-L,286FB9,Acme,Somewhere\n", "Acme" },
            { "no address field", "MA-L,286FB9,Private\r\n", "Private" },
            { "empty address", "MA-L,286FB9,Private,\r\n", "Private" },
            { "extra fields", "MA-L,286FB9,Acme,Street,City,Country\r\n", "Acme" },
            { "padded name", "MA-L,286FB9,  Acme  ,Somewhere\r\n", "Acme" },
            { "lowercase hex", "MA-L,286fb9,Acme,Somewhere\r\n", "Acme" },
            { "UTF-8 name", "MA-L,286FB9,Uberlândia Ltda,Brazil\r\n", "Uberlândia Ltda" },
        };

    [Theory]
    [MemberData(nameof(ReadableRows))]
    public void ARow_IsRead(string because, string row, string name)
    {
        Dictionary<ulong, string> rows = Parse(Header + row, VendorBlock.MaL, out string? error);

        Assert.True(error is null, because + ": " + error);
        Assert.Equal(name, rows[0x286FB9]);
    }

    [Fact]
    public void AUtf8Bom_IsStripped()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Header + "MA-L,286FB9,Acme,Somewhere\r\n")];

        bool read = VendorCsv.TryParse(
            bytes,
            VendorBlock.MaL,
            new NamePool(),
            out Dictionary<ulong, string> rows,
            out string? error
        );

        Assert.True(read, error);
        Assert.Equal("Acme", rows[0x286FB9]);
    }

    [Fact]
    public void ARepeatedAssignment_KeepsTheFirstRow()
    {
        Dictionary<ulong, string> rows = Parse(
            Header + "MA-L,286FB9,First,A\r\nMA-L,286FB9,Second,B\r\n",
            VendorBlock.MaL,
            out string? error
        );

        Assert.Null(error);
        Assert.Equal("First", Assert.Single(rows).Value);
    }

    [Fact]
    public void BlankLines_AreSkipped()
    {
        Dictionary<ulong, string> rows = Parse(
            Header + "MA-L,286FB9,Acme,A\r\n\r\nMA-L,38E2CA,Katun,B\r\n",
            VendorBlock.MaL,
            out string? error
        );

        Assert.Null(error);
        Assert.Equal(2, rows.Count);
    }

    [Theory]
    [InlineData("MA-L", "286FB9", 0x286FB9UL)]
    [InlineData("MA-M", "C85CE27", 0xC85CE27UL)]
    [InlineData("MA-S", "8C1F64AFA", 0x8C1F64AFAUL)]
    [InlineData("IAB", "40D8550D7", 0x40D8550D7UL)]
    [InlineData("CID", "EA2701", 0xEA2701UL)]
    public void EachRegistry_ReadsItsOwnAssignmentLength(string registry, string prefix, ulong value)
    {
        Dictionary<ulong, string> rows = Parse(
            Header + registry + "," + prefix + ",Acme,Somewhere\r\n",
            Registries.Block(registry),
            out string? error
        );

        Assert.Null(error);
        Assert.Equal("Acme", rows[value]);
    }

    public static TheoryData<string, string, string> RefusedFiles =>
        new()
        {
            { "empty file", "", "The file is empty." },
            { "whitespace only", " \r\n ", "The file is empty." },
            { "HTML error page", "<!DOCTYPE html><html><body>Not found</body></html>", "HTML or JSON" },
            { "HTML after a BOM-less blank line", "\r\n  <html>", "HTML or JSON" },
            { "JSON error object", "{\"error\":\"rate limited\"}", "HTML or JSON" },
            { "JSON array", "[]", "HTML or JSON" },
            { "wrong header", "Registry,Assignment,Organization Name\r\nMA-L,286FB9,Acme\r\n", "header" },
            { "renamed header column", "Registry,Prefix,Organization Name,Organization Address\r\n", "header" },
            { "header only, cut off", "Registry,Assignment,Organization Name,Organization Address", "header" },
            { "row cut off mid-field", Header + "MA-L,286FB9,Ac", "ends partway through line 2" },
            { "row cut off inside quotes", Header + "MA-L,286FB9,\"Nokia, Ltd", "never ends" },
            { "last row without a line break", Header + "MA-L,286FB9,Acme,Somewhere", "ends partway" },
            { "short row, two fields", Header + "MA-L,286FB9\r\n", "Line 2 has 2 fields" },
            { "short row, one field", Header + "MA-L,286FB9,Acme,A\r\nMA-L\r\n", "Line 3 has 1 field," },
            { "another registry's row", Header + "MA-M,C85CE27,Acme,A\r\n", "registry 'MA-M', not MA-L" },
            { "assignment too short", Header + "MA-L,286FB,Acme,A\r\n", "isn't 6 hex digits" },
            { "assignment too long", Header + "MA-L,286FB90,Acme,A\r\n", "isn't 6 hex digits" },
            { "assignment not hex", Header + "MA-L,28-6FB,Acme,A\r\n", "isn't 6 hex digits" },
            { "assignment with a sign", Header + "MA-L,+86FB9,Acme,A\r\n", "isn't 6 hex digits" },
            { "empty name", Header + "MA-L,286FB9,,A\r\n", "no organization name" },
            { "blank quoted name", Header + "MA-L,286FB9,\"  \",A\r\n", "no organization name" },
            { "text after a closing quote", Header + "MA-L,286FB9,\"Acme\" Inc,A\r\n", "after a closing quote" },
        };

    [Theory]
    [MemberData(nameof(RefusedFiles))]
    public void ADamagedFile_IsRefusedWithTheReason(string because, string text, string reason)
    {
        Parse(text, VendorBlock.MaL, out string? error);

        Assert.True(error is not null, because + " was read");
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLineNumber_CountsLineBreaksInsideQuotes()
    {
        Parse(Header + "MA-L,286FB9,Acme,\"a\r\nb\r\nc\"\r\nMA-L,XYZ,Bad,A\r\n", VendorBlock.MaL, out string? error);

        Assert.Equal("Line 5's assignment 'XYZ' isn't 6 hex digits.", error);
    }

    [Fact]
    public void NamesHeldByManyBlocks_ShareOneString()
    {
        NamePool names = new();
        byte[] bytes = Encoding.UTF8.GetBytes(Header + "MA-L,286FB9,Acme,A\r\nMA-L,38E2CA,Acme,B\r\n");

        Assert.True(VendorCsv.TryParse(bytes, VendorBlock.MaL, names, out Dictionary<ulong, string> rows, out _));
        Assert.Same(rows[0x286FB9], rows[0x38E2CA]);
    }

    private static Dictionary<ulong, string> Parse(string text, VendorBlock block, out string? error)
    {
        VendorCsv.TryParse(
            Encoding.UTF8.GetBytes(text),
            block,
            new NamePool(),
            out Dictionary<ulong, string> rows,
            out error
        );
        return rows;
    }
}
