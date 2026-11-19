using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace DnsServerCore.ApplicationCommon;

/// <summary>
/// Finds the closest zone in a set of zone names that holds a domain name, without allocating. It tries the
/// name itself, then the text after each dot in turn, so <c>a.b.c</c> tries <c>a.b.c</c>, <c>b.c</c>, and
/// <c>c</c>. The empty root name is tried only when the name is empty or ends in a dot. Lookups use the
/// collection's own comparer, which must be the default string comparer or another that supports span
/// lookups, so callers lowercase the name first when the set holds lowercase names.
/// </summary>
public static class ParentZoneLookup
{
    /// <param name="zones">Zone names and their values.</param>
    /// <param name="domain">The name to look up.</param>
    /// <param name="zone">The zone name as the dictionary holds it.</param>
    /// <param name="value">The zone's value.</param>
    public static bool TryFind<TValue>(
        Dictionary<string, TValue> zones,
        ReadOnlySpan<char> domain,
        [NotNullWhen(true)] out string? zone,
        [MaybeNullWhen(false)] out TValue value
    )
    {
        Dictionary<string, TValue>.AlternateLookup<ReadOnlySpan<char>> lookup =
            zones.GetAlternateLookup<ReadOnlySpan<char>>();

        do
        {
            if (lookup.TryGetValue(domain, out zone, out value))
                return true;
        }
        while (TryMoveToParent(ref domain));

        zone = null;
        value = default;
        return false;
    }

    /// <param name="zones">Zone names.</param>
    /// <param name="domain">The name to look up.</param>
    /// <param name="zone">The zone name as the set holds it.</param>
    public static bool TryFind(HashSet<string> zones, ReadOnlySpan<char> domain, [NotNullWhen(true)] out string? zone)
    {
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = zones.GetAlternateLookup<ReadOnlySpan<char>>();

        do
        {
            if (lookup.TryGetValue(domain, out zone))
                return true;
        }
        while (TryMoveToParent(ref domain));

        zone = null;
        return false;
    }

    /// <summary>Moves <paramref name="domain"/> to the text after its first dot, if it has one.</summary>
    private static bool TryMoveToParent(ref ReadOnlySpan<char> domain)
    {
        int dot = domain.IndexOf('.');
        if (dot < 0)
            return false;

        domain = domain[(dot + 1)..];
        return true;
    }
}
