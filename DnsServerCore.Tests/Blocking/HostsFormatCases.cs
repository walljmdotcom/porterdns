using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// Lines in hosts or plain-domain format, and whether the probe domain ends up on the list. The
/// server's block list and the Advanced Blocking app's block list parse these lines the same way,
/// so both test classes load this table. Every line names its own domains, so all lines share one
/// list file without deciding each other's probes.
/// </summary>
internal static class HostsFormatCases
{
    public static readonly (string Line, string Domain, bool Listed)[] All =
    [
        // hosts format
        ("0.0.0.0 hosts-zero.test", "hosts-zero.test", true),
        ("127.0.0.1 hosts-loopback.test", "hosts-loopback.test", true),
        ("::1 hosts-ipv6.test", "hosts-ipv6.test", true),
        ("0.0.0.0\thosts-tab.test", "hosts-tab.test", true),
        ("0.0.0.0 \t  hosts-mixed-space.test", "hosts-mixed-space.test", true),
        ("0.0.0.0 hosts-trailing-comment.test # tracker", "hosts-trailing-comment.test", true),
        ("0.0.0.0 HOSTS-UPPER.Test", "hosts-upper.test", true),
        ("0.0.0.0 hosts-trailing-dot.test.", "hosts-trailing-dot.test", true),
        ("0.0.0.0 hosts-first.test hosts-second.test", "hosts-first.test", true),
        ("0.0.0.0 hosts-first.test hosts-second.test", "hosts-second.test", false),
        ("0.0.0.0 hosts_underscore.test", "hosts_underscore.test", true),
        ("not-an-ip hosts-bad-address.test", "hosts-bad-address.test", false),
        ("not-an-ip hosts-bad-address.test", "not-an-ip", false),
        ("0.0.0.0 hosts..empty-label.test", "hosts..empty-label.test", false),
        ("0.0.0.0 hosts-bad!char.test", "hosts-bad!char.test", false),
        ("0.0.0.0 hosts-ünicode.test", "hosts-ünicode.test", false),
        ("0.0.0.0 " + new string('a', 64) + ".hosts-long-label.test", new string('a', 64) + ".hosts-long-label.test", false),
        ("0.0.0.0 192.0.2.55", "192.0.2.55", false),
        ("0.0.0.0", "0.0.0.0", false),
        ("0.0.0.0 localhost", "localhost", false),
        ("0.0.0.0 broadcasthost", "broadcasthost", false),
        ("::1 ip6-localhost", "ip6-localhost", false),

        // plain domain format
        ("plain.test", "plain.test", true),
        ("Plain-Upper.TEST", "plain-upper.test", true),
        ("plain-trailing-dot.test.", "plain-trailing-dot.test", true),
        ("   plain-indented.test", "plain-indented.test", true),
        ("plain-trailing-space.test   ", "plain-trailing-space.test", true),
        ("plain-comment.test # why", "plain-comment.test", true),
        ("plain-extra-word.test other", "plain-extra-word.test", false),

        // A leading "*." or "." is trimmed, so the line lists the domain itself.
        ("*.wildcard.test", "wildcard.test", true),
        (".leading-dot.test", "leading-dot.test", true),

        // comments
        ("# commented.test", "commented.test", false),
        ("#0.0.0.0 hash-hosts.test", "hash-hosts.test", false),
        ("! bang-spaced.test", "bang-spaced.test", false),
        ("!bang-tight.test", "bang-tight.test", false),
    ];

    public static IEnumerable<string> Lines => All.Select(static c => c.Line).Distinct();

    public static TheoryData<string, string, bool> Rows()
    {
        TheoryData<string, string, bool> rows = [];
        foreach ((string line, string domain, bool listed) in All)
            rows.Add(line, domain, listed);

        return rows;
    }
}
