using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DnsServerCore.Tests.Blocking;

/// <summary>The web a block list downloads from: each URL in the table answers its text, and any other 404.</summary>
internal sealed class FakeWeb : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, string> _files;

    public FakeWeb(ConcurrentDictionary<string, string> files)
    {
        _files = files;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        string url = request.RequestUri?.AbsoluteUri ?? "";
        HttpResponseMessage response = _files.TryGetValue(url, out string? text)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        return Task.FromResult(response);
    }
}
