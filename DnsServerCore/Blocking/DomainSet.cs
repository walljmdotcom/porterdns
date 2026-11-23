#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using DnsServerCore.ApplicationCommon;

namespace DnsServerCore.Blocking;

/// <summary>
/// Domain names that each stand for themselves and every name under them, plus names written <c>*.name</c> that stand
/// only for the names under them. Names are lower case, as <see cref="BlockingNames"/> makes them.
/// </summary>
internal sealed class DomainSet
{
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly HashSet<string> _subdomainsOnly = new(StringComparer.Ordinal);

    public int Count => _names.Count + _subdomainsOnly.Count;

    /// <returns>False when the set already had the entry.</returns>
    public bool Add(ListLine name) => (name.SubdomainsOnly ? _subdomainsOnly : _names).Add(name.Value);

    /// <summary>Finds the entry closest to the name that covers it.</summary>
    /// <param name="name">The name asked for, in lower case with no trailing dot.</param>
    /// <param name="entry">The entry as written, with <c>*.</c> in front of one that covers subdomains only.</param>
    public bool TryMatch(ReadOnlySpan<char> name, [NotNullWhen(true)] out string? entry)
    {
        if (ParentZoneLookup.TryFind(_names, name, out entry))
            return true;

        if (_subdomainsOnly.Count > 0)
        {
            // A subdomains-only entry doesn't cover its own name, so the search starts one label up.
            int dot = name.IndexOf('.');
            if ((dot >= 0) && ParentZoneLookup.TryFind(_subdomainsOnly, name[(dot + 1)..], out string? parent))
            {
                entry = "*." + parent;
                return true;
            }
        }

        entry = null;
        return false;
    }
}
