using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Network;
using Severino.Core.Routes;
using Severino.Proxy.Resources;

namespace Severino.Proxy;

public enum AddressStepKind
{
    /// <summary>What Severino has for the name.</summary>
    Name,
    /// <summary>The IP Windows gives for it.</summary>
    Resolution,
    /// <summary>The port at that IP.</summary>
    Port,
    Certificate,
    /// <summary>The app, or folder, behind Severino.</summary>
    Target,
    /// <summary>A GET through the whole way.</summary>
    Answer,
}

public enum AddressStepResult
{
    Ok,
    Warning,
    Failed,
    /// <summary>Nothing to test; the text says why.</summary>
    Skipped,
}

/// <param name="Advice">What to do about it; null when there is nothing to do.</param>
public sealed record AddressStep(AddressStepKind Kind, AddressStepResult Result, string Text, string? Advice = null);

/// <summary>How Severino is at the moment of the test.</summary>
/// <param name="Config">As saved, with every environment: a name switched off is part of the answer.</param>
public sealed record AddressFacts(SeverinoConfig Config, bool Paused, ProxyStatus Http, ProxyStatus Https, ProxySettings WindowsProxy);

/// <summary>
/// Follows an address the way a request would and says where it stops: the name, its IP, the port, the
/// certificate, the target and the answer. The target is tested on its own too, so "the app is down"
/// and "the name does not get here" are told apart. It changes nothing; the last step is a GET.
/// </summary>
/// <param name="resolve">Name to IPs, as Windows does it for any app; replaced in tests.</param>
public sealed class AddressTester(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve = resolve ?? Dns.GetHostAddressesAsync;

    /// <summary>"meuapp.sev/api", "https://meuapp.sev" or "banco.interno:5432"; null when it is not an address.</summary>
    public static TestedAddress? Parse(string? text)
    {
        var value = (text ?? "").Trim();
        var schemed = value.Contains("://", StringComparison.Ordinal);
        if (value.Length == 0 || !Uri.TryCreate(schemed ? value : "http://" + value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.HostNameType == UriHostNameType.Unknown || uri.Host.Length == 0)
            return null;
        // Uri hides a port equal to the scheme's: "pedidos:80" did say one.
        var authority = (schemed ? value[(value.IndexOf("://", StringComparison.Ordinal) + 3)..] : value).Split('/', '?', '#')[0];
        var port = !uri.IsDefaultPort || authority.EndsWith($":{uri.Port}", StringComparison.Ordinal) ? uri.Port : (int?)null;
        return new(uri.IdnHost.ToLowerInvariant(), schemed ? uri.Scheme : null, port, uri.PathAndQuery);
    }

    /// <param name="step">Called with each step as it ends.</param>
    public async Task<IReadOnlyList<AddressStep>> RunAsync(TestedAddress address, AddressFacts facts, Action<AddressStep>? step = null, CancellationToken cancellationToken = default)
    {
        var steps = new List<AddressStep>();
        void Add(AddressStepKind kind, AddressStepResult result, string text, string? advice = null)
        {
            var added = new AddressStep(kind, result, text, advice);
            steps.Add(added);
            step?.Invoke(added);
        }

        var way = WayOf(address, facts, Add);
        if (way is null)
            return steps;

        var ip = await ResolveAsync(address, way, facts, Add, cancellationToken);
        var open = ip is not null && way.Port is { } port && await PortAsync(ip, port, way, facts, Add, cancellationToken);
        if (ip is not null && way.Port is null)
            Add(AddressStepKind.Port, AddressStepResult.Skipped, string.Format(Strings.Test_NoPort, address.Host));
        var secure = !open || !way.Tls || await CertificateAsync(ip!, way.Port!.Value, address.Host, way, Add, cancellationToken);
        // Whatever happened in front, the target answers for itself.
        var target = await TargetAsync(way, Add, cancellationToken);
        if (open && secure && target && way.Http)
            await AnswerAsync(ip!, way, address, Add, cancellationToken);
        return steps;
    }

    /// <summary>What a request to the address meets.</summary>
    /// <param name="Expected">The IPs Severino gives the name; empty when it is not Severino's.</param>
    /// <param name="Through">It goes through Severino, by its proxy or a service's port.</param>
    private sealed record Way(int? Port, bool Tls, bool Http, bool Through, IReadOnlyList<string> Expected, string? Folder = null, string? TargetHost = null, int TargetPort = 0,
        bool Forwarded = false, RouteEntry? Route = null, TrafficRules? Rules = null);

    private delegate void AddStep(AddressStepKind kind, AddressStepResult result, string text, string? advice = null);

    /// <summary>The first step: who owns the name. Null when there is no point in going on.</summary>
    private static Way? WayOf(TestedAddress address, AddressFacts facts, AddStep add)
    {
        var (host, path) = (address.Host, address.PathAndQuery.Split('?')[0]);
        var current = Environments.Effective(facts.Config);
        var httpsOn = facts.Https.State == ProxyState.Running;

        // A port that is not one of the proxy's goes to whatever listens there, routed name or not.
        var routes = RouteRules.ForHost(current.Routes, host);
        if (routes.Count > 0 && address.Port is { } asked && asked != facts.Http.Port && asked != facts.Https.Port)
        {
            add(AddressStepKind.Name, AddressStepResult.Warning, string.Format(Strings.Test_AnotherPort, host, asked), string.Format(Strings.Test_AnotherPortAdvice, host));
            return new(asked, address.Scheme == Uri.UriSchemeHttps, address.Scheme is not null, Through: false, ["127.0.0.1", "::1"]);
        }

        if (RouteRules.Find(current.Routes, host, path) is { } route)
        {
            if (Paused(facts, add))
                return null;
            var folder = RouteRules.FolderOf(route.Target);
            RouteRules.TryParseTarget(route.Target, out var target, out _);
            var tls = address.Scheme == Uri.UriSchemeHttps || (address.Scheme is null && (address.Port is { } p ? p == facts.Https.Port && p != facts.Http.Port : httpsOn && route.Https));
            add(AddressStepKind.Name, AddressStepResult.Ok, string.Format(Strings.Test_IsRoute, route.Domain + route.Path, folder ?? target?.GetLeftPart(UriPartial.Path).TrimEnd('/') ?? route.Target));
            return new(address.Port ?? (tls ? HttpsPortOf(facts) : facts.Http.Port), tls, Http: true, Through: true, ["127.0.0.1", "::1"], folder,
                folder is null ? target?.IdnHost : null, folder is null ? target?.Port ?? 0 : 0, Route: route, Rules: route.Rules);
        }
        if (routes.Count > 0)
        {
            add(AddressStepKind.Name, AddressStepResult.Failed, string.Format(Strings.Test_NoRouteForPath, host, path), Strings.Test_NoRouteForPathAdvice);
            return null;
        }

        if (current.Services.FirstOrDefault(s => s.Enabled && s.Names.Contains(host)) is { } service)
        {
            if (Paused(facts, add))
                return null;
            var extraTls = ServiceHttp.ExtraTlsPort(service);
            var chosen = address.Port ?? (address.Scheme == Uri.UriSchemeHttps ? extraTls ?? ServiceHttp.TlsPort
                : (address.Scheme is null ? ServiceHttp.Main(service) ?? service.Ports.FirstOrDefault() : service.Ports.FirstOrDefault(p => p.Port == 80))?.Port ?? 80);
            var port = service.Ports.FirstOrDefault(p => p.Port == chosen) ?? (chosen == extraTls ? ServiceHttp.Main(service) : null);
            if (port is null)
            {
                add(AddressStepKind.Name, AddressStepResult.Failed, string.Format(Strings.Test_ServiceNoPort, host, chosen, string.Join(", ", service.Ports.Select(p => p.Port))), Strings.Test_ServiceNoPortAdvice);
                return null;
            }
            add(AddressStepKind.Name, AddressStepResult.Ok, string.Format(Strings.Test_IsService, host, chosen, $"{port.TargetHost}:{port.TargetPort}"));
            // Without a scheme, an HTTP port is asked over HTTP; the others only have to open.
            return new(chosen, address.Scheme == Uri.UriSchemeHttps || chosen == extraTls, Http: port.Http || address.Scheme is not null, Through: true, [service.Address],
                TargetHost: port.TargetHost, TargetPort: port.TargetPort, Forwarded: service.PortForward, Rules: port.Http ? service.Rules : null);
        }

        var http = address.Scheme is not null;
        var free = new Way(address.Port ?? (address.Scheme == Uri.UriSchemeHttps ? 443 : http ? 80 : null), address.Scheme == Uri.UriSchemeHttps, http, Through: false, []);
        if (current.DnsEntries.FirstOrDefault(d => d.Enabled && d.Names.Any(n => n == host || (DomainName.IsWildcard(n) && DomainName.MatchesWildcard(n, host)))) is { } entry)
        {
            add(AddressStepKind.Name, AddressStepResult.Ok, string.Format(Strings.Test_IsDns, host, entry.Address));
            return free with { Expected = [entry.Address] };
        }

        // There, but off: the name does not come to Severino now, whatever it resolves to.
        var off = facts.Config.Routes.Where(r => RouteRules.ForHost([r with { Enabled = true }], host).Count > 0).Select(r => (r.Enabled, r.Environment))
            .Concat(facts.Config.Services.Where(s => s.Names.Contains(host)).Select(s => (s.Enabled, s.Environment)))
            .Concat(facts.Config.DnsEntries.Where(d => d.Names.Contains(host)).Select(d => (d.Enabled, d.Environment)))
            .OrderByDescending(i => i.Enabled).ToList();
        if (off.Count > 0)
        {
            var active = facts.Config.Settings.ActiveEnvironment;
            if (off[0].Enabled)
                add(AddressStepKind.Name, AddressStepResult.Failed, string.Format(Strings.Test_OtherEnvironment, host, off[0].Environment),
                    active.Length > 0 ? string.Format(Strings.Test_OtherEnvironmentAdvice, active, off[0].Environment) : string.Format(Strings.Test_NoEnvironmentAdvice, off[0].Environment));
            else
                add(AddressStepKind.Name, AddressStepResult.Failed, string.Format(Strings.Test_Off, host), Strings.Test_OffAdvice);
            return null;
        }

        add(AddressStepKind.Name, AddressStepResult.Skipped, string.Format(Strings.Test_NotHere, host));
        return free;
    }

    private static int HttpsPortOf(AddressFacts facts) => facts.Https.Port > 0 ? facts.Https.Port : facts.Config.Settings.HttpsPort;

    private static bool Paused(AddressFacts facts, AddStep add)
    {
        if (facts.Paused)
            add(AddressStepKind.Name, AddressStepResult.Failed, Strings.Test_Paused, Strings.Test_PausedAdvice);
        return facts.Paused;
    }

    private async Task<IPAddress?> ResolveAsync(TestedAddress address, Way way, AddressFacts facts, AddStep add, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(address.Host.Trim('[', ']'), out var literal))
            return literal;

        IPAddress[] found;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            found = await _resolve(address.Host, timeout.Token);
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            found = [];
        }

        var advice = way.Expected.Count > 0 ? Strings.Test_NotInHostsAdvice : null;
        if (found.Length == 0)
        {
            add(AddressStepKind.Resolution, AddressStepResult.Failed, string.Format(Strings.Test_NotFound, address.Host), advice ?? Strings.Test_NotFoundAdvice);
            return null;
        }
        var list = string.Join(", ", found.Select(i => i.ToString()));
        if (way.Expected.Count > 0 && !found.All(i => way.Expected.Contains(i.ToString())))
        {
            add(AddressStepKind.Resolution, AddressStepResult.Failed, string.Format(Strings.Test_WrongIp, address.Host, list, way.Expected[0]), advice);
            return null;
        }
        // Only browsers and the like follow the Windows proxy: worth a warning, not a stop.
        if (way.Expected.Count > 0 && way.Http && ProxyBypass.Uncovered(facts.WindowsProxy, [address.Host]).Count > 0)
            add(AddressStepKind.Resolution, AddressStepResult.Warning, string.Format(Strings.Test_WindowsProxy, address.Host, list, facts.WindowsProxy.Server), Strings.Test_WindowsProxyAdvice);
        else
            add(AddressStepKind.Resolution, AddressStepResult.Ok, string.Format(Strings.Test_Resolves, address.Host, list));
        return found.FirstOrDefault(i => i.AddressFamily == AddressFamily.InterNetwork) ?? found[0];
    }

    private static async Task<bool> PortAsync(IPAddress ip, int port, Way way, AddressFacts facts, AddStep add, CancellationToken cancellationToken)
    {
        var listener = way.Tls ? facts.Https : facts.Http;
        if (way.Route is not null && listener.State != ProxyState.Running)
        {
            if (way.Tls && listener.State == ProxyState.Stopped)
                add(AddressStepKind.Port, AddressStepResult.Failed, Strings.Test_HttpsOff, Strings.Test_HttpsOffAdvice);
            else
                add(AddressStepKind.Port, AddressStepResult.Failed, listener.Detail ?? string.Format(Strings.Test_PortClosed, port, ip), Strings.Test_ProxyPortAdvice);
            return false;
        }
        if (await OpensAsync(ip.ToString(), port, cancellationToken))
        {
            add(AddressStepKind.Port, AddressStepResult.Ok, string.Format(Strings.Test_PortOpen, port, ip));
            return true;
        }
        add(AddressStepKind.Port, AddressStepResult.Failed, string.Format(Strings.Test_PortClosed, port, ip), way.Through ? Strings.Test_ServicePortAdvice : Strings.Test_PortClosedAdvice);
        return false;
    }

    /// <summary>A handshake as a browser does it, by Windows' own trust.</summary>
    private static async Task<bool> CertificateAsync(IPAddress ip, int port, string host, Way way, AddStep add, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var problems = SslPolicyErrors.None;
        DateTime expires = default;
        try
        {
            using var socket = await ParallelConnect.ConnectAsync(ip.ToString(), port, timeout.Token);
            await using var tls = new SslStream(new NetworkStream(socket));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    problems = errors;
                    expires = (certificate as X509Certificate2)?.NotAfter ?? default;
                    return true;
                },
            }, timeout.Token);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or SocketException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            var advice = way.Route is { Https: false } ? Strings.Test_RouteHttpsOffAdvice : way.Through ? Strings.Test_NotCoveredAdvice : null;
            add(AddressStepKind.Certificate, AddressStepResult.Failed, string.Format(Strings.Test_NoCertificate, host), advice);
            return false;
        }

        if (problems == SslPolicyErrors.None)
            add(AddressStepKind.Certificate, AddressStepResult.Ok, string.Format(Strings.Test_Trusted, expires.ToString("d", System.Globalization.CultureInfo.CurrentCulture)));
        else if (problems.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            add(AddressStepKind.Certificate, AddressStepResult.Failed, string.Format(Strings.Test_OtherName, host), way.Through ? Strings.Test_NotCoveredAdvice : null);
        else
            add(AddressStepKind.Certificate, AddressStepResult.Failed, Strings.Test_NotTrusted, way.Through ? Strings.Test_NotTrustedAdvice : null);
        // A certificate the browser refuses does not say the app is wrong: the rest still tells something.
        return true;
    }

    private static async Task<bool> TargetAsync(Way way, AddStep add, CancellationToken cancellationToken)
    {
        if (way.Folder is { } folder)
        {
            var exists = Directory.Exists(folder);
            add(AddressStepKind.Target, exists ? AddressStepResult.Ok : AddressStepResult.Failed, string.Format(exists ? Strings.Test_FolderOk : Strings.Test_FolderMissing, folder),
                exists ? null : Strings.Test_FolderAdvice);
            return exists;
        }
        if (way.TargetHost is not { } host)
            return true;
        var opens = way.Forwarded ? await HealthMonitor.HoldsConnectionAsync(host, way.TargetPort, cancellationToken) : await OpensAsync(host, way.TargetPort, cancellationToken);
        var target = $"{host}:{way.TargetPort}";
        if (opens)
            add(AddressStepKind.Target, AddressStepResult.Ok, string.Format(Strings.Test_TargetUp, target));
        else
            add(AddressStepKind.Target, AddressStepResult.Failed, string.Format(way.Forwarded ? Strings.Test_ForwardDown : Strings.Test_TargetDown, target),
                way.Forwarded ? Strings.Test_ForwardAdvice : Strings.Test_TargetAdvice);
        return opens;
    }

    private static async Task AnswerAsync(IPAddress ip, Way way, TestedAddress address, AddStep add, CancellationToken cancellationToken)
    {
        var scheme = way.Tls ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var url = new Uri($"{scheme}://{(address.Host.Contains(':') && !address.Host.StartsWith('[') ? $"[{address.Host}]" : address.Host)}:{way.Port}{address.PathAndQuery}");
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            // Judged in its own step.
            SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            ConnectCallback = async (connection, token) => new NetworkStream(await ParallelConnect.ConnectAsync(ip.ToString(), connection.DnsEndPoint.Port, token), ownsSocket: true),
        }) { Timeout = AnswerTimeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Severino-Test");
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var took = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var status = (int)response.StatusCode;
            var location = response.Headers.NonValidated.TryGetValues("Location", out var values) ? values.ToString() : null;
            if (way.Route is { Access.Mode: not AccessMode.Open } && status is 302 or 303 or 401 or 403)
                add(AddressStepKind.Answer, AddressStepResult.Ok, string.Format(Strings.Test_AsksPassword, status));
            else if (status >= 500 && way.Rules is { FailPercent: > 0 } rules && rules.FailStatus == status)
                add(AddressStepKind.Answer, AddressStepResult.Warning, string.Format(Strings.Test_MaybeSimulated, status), Strings.Test_MaybeSimulatedAdvice);
            else if (status >= 500)
                add(AddressStepKind.Answer, AddressStepResult.Failed, string.Format(Strings.Test_ServerError, status, took), way.Through ? Strings.Test_ServerErrorAdvice : null);
            else if (status >= 400)
                add(AddressStepKind.Answer, AddressStepResult.Warning, string.Format(Strings.Test_ClientError, status, took, address.PathAndQuery), status is 401 or 403 ? Strings.Test_AppAsksLogin : Strings.Test_ClientErrorAdvice);
            else if (location is not null && status >= 300)
                add(AddressStepKind.Answer, AddressStepResult.Ok, string.Format(Strings.Test_Redirects, status, took, location));
            else
                add(AddressStepKind.Answer, AddressStepResult.Ok, string.Format(Strings.Test_Answers, status, took));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            if (ex is OperationCanceledException)
                add(AddressStepKind.Answer, AddressStepResult.Failed, string.Format(Strings.Test_NoAnswer, (int)AnswerTimeout.TotalSeconds), Strings.Test_NoAnswerAdvice);
            else
                add(AddressStepKind.Answer, AddressStepResult.Failed, string.Format(Strings.Test_NotHttp, way.Port), Strings.Test_NotHttpAdvice);
        }
    }

    private static async Task<bool> OpensAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            using var socket = await ParallelConnect.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }
}

/// <summary>An address as typed: the scheme and the port only when they were written.</summary>
public sealed record TestedAddress(string Host, string? Scheme, int? Port, string PathAndQuery);
