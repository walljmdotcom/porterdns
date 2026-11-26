#nullable enable

using System;
using System.IO;

namespace DnsServerCore.Blocking;

/// <summary>
/// Where a block list's entries come from: an http or https address, or a file in the config folder's blocklists
/// folder. A file is named by its file name alone, never a path or a file URL, so no list can reach a file anywhere
/// else.
/// </summary>
internal sealed record ListSource
{
    /// <summary>The folder, in the config folder, that local lists are read from.</summary>
    public const string LocalFolder = "blocklists";

    public const int MaxFileNameLength = 255;

    private ListSource(string value, bool local)
    {
        Value = value;
        Local = local;
    }

    /// <summary>The absolute URL, or the file name.</summary>
    public string Value { get; }

    /// <summary>True for a file in <see cref="LocalFolder"/>.</summary>
    public bool Local { get; }

    /// <summary>The name a list nobody named takes: the address's host, or the file name.</summary>
    public string DefaultName => Local ? Value : new Uri(Value).Host;

    /// <summary>An http or https address, or null when the text is neither.</summary>
    public static ListSource? FromUrl(string? text)
    {
        if (
            !Uri.TryCreate((text ?? "").Trim(), UriKind.Absolute, out Uri? address)
            || ((address.Scheme != Uri.UriSchemeHttp) && (address.Scheme != Uri.UriSchemeHttps))
        )
        {
            return null;
        }

        return new ListSource(address.AbsoluteUri, local: false);
    }

    /// <summary>
    /// A file in <see cref="LocalFolder"/>, or null when the text isn't a plain file name: empty, too long, holding a
    /// separator, a colon, or a control character, or a name like ".." that stands for a folder.
    /// </summary>
    public static ListSource? FromFileName(string? text)
    {
        string name = (text ?? "").Trim();
        if (
            (name.Length == 0)
            || (name.Length > MaxFileNameLength)
            || (name.Trim('.').Length == 0)
            || (name.AsSpan().IndexOfAny(['/', '\\', ':']) >= 0)
            || name.AsSpan().ContainsAnyInRange('\0', '\u001f')
            || name.Contains('\u007f', StringComparison.Ordinal)
        )
        {
            return null;
        }

        return new ListSource(name, local: true);
    }

    /// <summary>A source as porter.db keeps it.</summary>
    /// <exception cref="InvalidDataException">The stored value isn't a source a list may have.</exception>
    public static ListSource FromStored(string value, bool local) =>
        (local ? FromFileName(value) : FromUrl(value))
        ?? throw new InvalidDataException("A block list's source '" + value + "' isn't an address or a file name.");

    /// <summary>The file's path in <paramref name="configFolder"/>.</summary>
    /// <exception cref="InvalidOperationException">The source is an address.</exception>
    public string PathIn(string configFolder) =>
        Local
            ? Path.Combine(configFolder, LocalFolder, Value)
            : throw new InvalidOperationException("An address has no path.");
}
