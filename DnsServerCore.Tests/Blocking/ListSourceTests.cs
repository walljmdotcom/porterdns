using System.IO;
using DnsServerCore.Blocking;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// What a block list may read: an http or https address, or a plain file name in the config folder's blocklists
/// folder. Nothing a caller sends can name a file anywhere else.
/// </summary>
public sealed class ListSourceTests
{
    [Theory]
    [InlineData("https://lists.test/ads.txt", "https://lists.test/ads.txt")]
    [InlineData(" http://lists.test/ads.txt ", "http://lists.test/ads.txt")]
    [InlineData("HTTPS://Lists.Test/a b.txt", "https://lists.test/a%20b.txt")]
    public void AnHttpAddress_IsASource(string text, string stored)
    {
        ListSource source = Assert.IsType<ListSource>(ListSource.FromUrl(text));

        Assert.Equal(stored, source.Value);
        Assert.False(source.Local);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("lists.test/ads.txt")]
    [InlineData("ftp://lists.test/a")]
    [InlineData("file:///etc/hosts")]
    [InlineData("file:///etc/dns/blocklists/blocklist.txt")]
    [InlineData("blocklist.txt")]
    [InlineData(null)]
    public void AnythingElse_IsNoAddress(string? text) => Assert.Null(ListSource.FromUrl(text));

    [Theory]
    [InlineData("blocklist.txt", "blocklist.txt")]
    [InlineData(" allowlist.txt ", "allowlist.txt")]
    [InlineData("my list (2).txt", "my list (2).txt")]
    [InlineData(".hidden", ".hidden")]
    [InlineData("a..b", "a..b")]
    public void APlainFileName_IsALocalSource(string text, string stored)
    {
        ListSource source = Assert.IsType<ListSource>(ListSource.FromFileName(text));

        Assert.Equal(stored, source.Value);
        Assert.True(source.Local);
        Assert.Equal(stored, source.DefaultName);
        Assert.Equal(Path.Combine("/config", ListSource.LocalFolder, stored), source.PathIn("/config"));
    }

    /// <summary>A name that could reach outside the blocklists folder, or isn't a file name at all.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData("../porter.db")]
    [InlineData("..\\porter.db")]
    [InlineData("sub/list.txt")]
    [InlineData("/etc/hosts")]
    [InlineData("\\\\server\\share\\list.txt")]
    [InlineData("C:list.txt")]
    [InlineData("file:///etc/hosts")]
    [InlineData("https://lists.test/ads.txt")]
    [InlineData("list\0.txt")]
    [InlineData("list\n.txt")]
    [InlineData("list\u007f.txt")]
    [InlineData(null)]
    public void AnythingElse_IsNoFileName(string? text) => Assert.Null(ListSource.FromFileName(text));

    [Fact]
    public void ANameLongerThanAFileNameMayBe_IsRefused()
    {
        Assert.NotNull(ListSource.FromFileName(new string('a', ListSource.MaxFileNameLength)));
        Assert.Null(ListSource.FromFileName(new string('a', ListSource.MaxFileNameLength + 1)));
    }

    /// <summary>porter.db's copy is checked as a caller's is, so a damaged row can't name a path either.</summary>
    [Theory]
    [InlineData("../porter.db", true)]
    [InlineData("blocklist.txt", false)]
    [InlineData("file:///etc/hosts", false)]
    public void AStoredSourceThatIsntOne_IsDamagedData(string value, bool local) =>
        Assert.Throws<InvalidDataException>(() => ListSource.FromStored(value, local));

    [Fact]
    public void Sources_CompareByKindAndValue_AndNameThemselvesByHostOrFile()
    {
        Assert.Equal(ListSource.FromFileName("a.txt"), ListSource.FromStored("a.txt", local: true));
        Assert.NotEqual(ListSource.FromUrl("https://a.test/"), ListSource.FromFileName("a.test"));
        Assert.Equal("lists.test", ListSource.FromUrl("https://lists.test/ads.txt")?.DefaultName);
    }
}
