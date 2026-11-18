using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Proxy;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// An app host with no network. Anything that would resolve or query throws, so a test that reaches
/// the network fails instead of hanging on a timeout.
/// </summary>
internal sealed class FakeDnsServer : IDnsServer
{
    public FakeDnsServer(string applicationFolder)
    {
        ApplicationFolder = applicationFolder;
    }

    public ConcurrentQueue<string> Log { get; } = new();

    public string ApplicationName => "fake-app";

    public string ApplicationFolder { get; }

    public string ServerDomain => "fixture-server.home";

    public MailAddress ResponsiblePerson { get; } = new("hostadmin@fixture-server.home");

    public IDnsCache DnsCache => throw new NotSupportedException();

    public NetProxy? Proxy => null;

    public IPv6Mode IPv6Mode => IPv6Mode.Disabled;

    public ushort UdpPayloadSize => 1232;

    public Task<DnsDatagram> ResolveAsync(DnsQuestionRecord question, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<DnsDatagram> DirectQueryAsync(
        DnsQuestionRecord question,
        int timeout = 4000,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public Task<DnsDatagram> DirectQueryAsync(
        DnsDatagram request,
        int timeout = 4000,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public Task<DnsDatagram> DirectQueryAsync(
        DnsDatagram request,
        IPEndPoint remoteEP,
        int timeout = 4000,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public bool IsLocallyServedZone(string domain) => false;

    public void WriteLog(string message) => Log.Enqueue(message);

    public void WriteLog(Exception ex) => Log.Enqueue(ex.ToString());

    public void WriteLog(string message, Exception ex) => Log.Enqueue(message + " " + ex);
}
