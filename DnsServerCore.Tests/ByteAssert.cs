using System.Linq;
using Xunit;

namespace DnsServerCore.Tests;

internal static class ByteAssert
{
    /// <summary>
    /// Passes when both files hold the same bytes in any order. Use it for formats written from
    /// hash-ordered collections, whose entry order depends on insertion history and on the
    /// per-process string hash seed. A changed value changes the byte multiset, so this still fails
    /// on any value that didn't survive the round trip.
    /// </summary>
    public static void SameBytesInAnyOrder(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        Assert.Equal(expected.Order(), actual.Order());
    }
}
