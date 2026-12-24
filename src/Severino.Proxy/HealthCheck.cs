using System.Net;
using System.Net.Sockets;

namespace Severino.Proxy;

/// <summary>What is wrong with a target whose port opens.</summary>
/// <param name="Status">What it answered; null when it opened the connection and said nothing in time.</param>
/// <param name="Path">The route's health path it was asked for; null when it was seen in the traffic.</param>
public sealed record TargetTrouble(int? Status, string? Path);

/// <summary>Asks a target for the health path of its route, straight to it: no rules, no password, no log.</summary>
/// <param name="Url">On the target's own root, whatever path the route's target has.</param>
/// <param name="Host">The Host the route sends, when it is not the target's.</param>
internal sealed record HealthCheck(Uri Url, string? Host, bool AnyCertificate)
{
    /// <summary>Shorter than the monitor's interval, long enough for a dev server under load.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    private static readonly HttpClient Strict = Client(anyCertificate: false);
    private static readonly HttpClient Lax = Client(anyCertificate: true);

    /// <summary>Null when it answered 2xx or 3xx.</summary>
    public async Task<TargetTrouble?> RunAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.UserAgent.ParseAdd("Severino-Health");
        if (Host is not null)
            request.Headers.Host = Host;
        try
        {
            using var response = await (AnyCertificate ? Lax : Strict).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            return status is >= 200 and < 400 ? null : new(status, Url.PathAndQuery);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return new(null, Url.PathAndQuery);
        }
    }

    private static HttpClient Client(bool anyCertificate)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            // A name may move to another address, and a dev server restarts often.
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = async (connection, cancellationToken) =>
                new NetworkStream(await ParallelConnect.ConnectAsync(connection.DnsEndPoint.Host, connection.DnsEndPoint.Port, cancellationToken), ownsSocket: true),
        };
        if (anyCertificate)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }
}
