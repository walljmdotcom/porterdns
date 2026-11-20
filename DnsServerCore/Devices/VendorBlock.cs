#nullable enable

using System;

namespace DnsServerCore.Devices;

/// <summary>The five IEEE registries that assign MAC address blocks.</summary>
internal enum VendorBlock : byte
{
    MaL,
    MaM,
    MaS,
    Iab,
    Cid,
}

internal static class VendorBlocks
{
    /// <summary>Every registry, longest prefix first, which is the order a lookup tries them in.</summary>
    public static ReadOnlySpan<VendorBlock> All =>
        [VendorBlock.MaS, VendorBlock.Iab, VendorBlock.MaM, VendorBlock.MaL, VendorBlock.Cid];

    public static int PrefixBits(VendorBlock block) =>
        block switch
        {
            VendorBlock.MaL or VendorBlock.Cid => 24,
            VendorBlock.MaM => 28,
            VendorBlock.MaS or VendorBlock.Iab => 36,
            _ => throw new ArgumentOutOfRangeException(nameof(block), block, null),
        };

    /// <summary>The value of the file's Registry column.</summary>
    public static string RegistryName(VendorBlock block) =>
        block switch
        {
            VendorBlock.MaL => "MA-L",
            VendorBlock.MaM => "MA-M",
            VendorBlock.MaS => "MA-S",
            VendorBlock.Iab => "IAB",
            VendorBlock.Cid => "CID",
            _ => throw new ArgumentOutOfRangeException(nameof(block), block, null),
        };

    /// <summary>The file's name, as IEEE publishes it and as Porter stores it with .gz added.</summary>
    public static string FileName(VendorBlock block) =>
        block switch
        {
            VendorBlock.MaL => "oui.csv",
            VendorBlock.MaM => "mam.csv",
            VendorBlock.MaS => "oui36.csv",
            VendorBlock.Iab => "iab.csv",
            VendorBlock.Cid => "cid.csv",
            _ => throw new ArgumentOutOfRangeException(nameof(block), block, null),
        };

    /// <summary>The fixed address the registry is downloaded from. Nothing else is ever requested.</summary>
    public static Uri Address(VendorBlock block) =>
        block switch
        {
            VendorBlock.MaL => new Uri("https://standards-oui.ieee.org/oui/oui.csv"),
            VendorBlock.MaM => new Uri("https://standards-oui.ieee.org/oui28/mam.csv"),
            VendorBlock.MaS => new Uri("https://standards-oui.ieee.org/oui36/oui36.csv"),
            VendorBlock.Iab => new Uri("https://standards-oui.ieee.org/iab/iab.csv"),
            VendorBlock.Cid => new Uri("https://standards-oui.ieee.org/cid/cid.csv"),
            _ => throw new ArgumentOutOfRangeException(nameof(block), block, null),
        };

    /// <summary>Fewer rows than this means the file was cut short or isn't the registry.</summary>
    public static int MinimumRows(VendorBlock block) =>
        block switch
        {
            VendorBlock.MaL => 10_000,
            VendorBlock.MaM or VendorBlock.MaS or VendorBlock.Iab => 1_000,
            VendorBlock.Cid => 100,
            _ => throw new ArgumentOutOfRangeException(nameof(block), block, null),
        };
}
