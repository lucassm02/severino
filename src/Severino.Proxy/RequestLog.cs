using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Severino.Core.Network;
using Yarp.ReverseProxy.Model;

namespace Severino.Proxy;

/// <summary>
/// One request that went through the proxy. It is logged when it arrives, so one that hangs can be
/// seen, and its status, details and duration follow as they are known.
/// </summary>
public sealed class RequestEntry
{
    private volatile Progress _progress;

    public RequestEntry(long sequence, DateTimeOffset time, string scheme, string authority, string method, string pathAndQuery,
        int status, bool fromProxy, bool isWebSocket, TimeSpan? duration, RequestDetails? details = null, string? caller = null)
    {
        Caller = caller;
        Sequence = sequence;
        Time = time;
        Scheme = scheme;
        Authority = authority;
        Host = HostString.FromUriComponent(authority).Host;
        Method = method;
        PathAndQuery = pathAndQuery;
        IsWebSocket = isWebSocket;
        _progress = new(status, fromProxy, details, duration);
    }

    /// <summary>Increasing, unique; the UI asks for everything after the last one it saw.</summary>
    public long Sequence { get; }
    public DateTimeOffset Time { get; }
    public string Scheme { get; }

    /// <summary>Host and port as the browser sent them, e.g. "meuapp.sev:8080".</summary>
    public string Authority { get; }

    public string Host { get; }
    public string Method { get; }
    public string PathAndQuery { get; }

    /// <summary>0 while there is no answer yet, and for a connection that failed before HTTP.</summary>
    public int Status => _progress.Status;

    /// <summary>Answered by Severino itself: its 404, the 307 to HTTPS, the 502 and 504 pages.</summary>
    public bool FromProxy => _progress.FromProxy;

    public bool IsWebSocket { get; }

    /// <summary>Headers, sizes and maybe bodies; null for a service route's TCP connection.</summary>
    public RequestDetails? Details => _progress.Details;

    /// <summary>The scheme of a TLS handshake that failed: there was no request, only its reason.</summary>
    public const string FailedTls = "tls";

    /// <summary>Changes by reference with every news, so readers know when to look again.</summary>
    public object Version => _progress;

    /// <summary>"WSL (Ubuntu)" when it came from a distro; null for this computer's own apps.</summary>
    public string? Caller { get; }

    /// <summary>Null until it ends: while the target thinks, a download runs or a WebSocket stays open.</summary>
    public TimeSpan? Duration => _progress.Duration;

    internal void Close(TimeSpan duration) => _progress = _progress with { Duration = duration };

    /// <summary>One writer at a time: the request's own flow.</summary>
    internal void Update(int status, bool fromProxy, RequestDetails details, TimeSpan? duration) => _progress = new(status, fromProxy, details, duration);

    private sealed record Progress(int Status, bool FromProxy, RequestDetails? Details, TimeSpan? Duration);
}

/// <summary>
/// The last <see cref="Capacity"/> requests, in memory only: paths and queries can carry tokens,
/// so nothing goes to disk. Readers poll <see cref="Since"/> instead of getting an event per request.
/// </summary>
public sealed class RequestLog
{
    public const int Capacity = 1000;

    /// <summary>How much of each body is kept while <see cref="CaptureBodies"/> is on.</summary>
    public const int BodyLimit = 64 * 1024;

    /// <summary>Headers kept per request, names and values together.</summary>
    public const int HeaderLimit = 16 * 1024;

    private static readonly object FromProxyKey = new();
    private static readonly object FolderKey = new();
    private static readonly object RouteKey = new();
    private static readonly object SentKey = new();
    private static readonly object ProblemKey = new();
    private static readonly object ChangedKey = new();
    private static readonly object UpdateKey = new();

    /// <summary>Browsers try a failed handshake two or three times in a row: one line is enough.</summary>
    private static readonly TimeSpan SameTlsFailure = TimeSpan.FromSeconds(2);
    private volatile bool _captureBodies;

    private readonly Lock _gate = new();
    private readonly RequestEntry?[] _ring = new RequestEntry?[Capacity];
    private readonly TimeProvider _time;
    private long _next;
    private (string Authority, string Problem, DateTimeOffset Time) _lastTls;

    private readonly LocalCallers? _callers;

    /// <param name="callers">Knows which loopback connections come from a WSL distro.</param>
    public RequestLog(TimeProvider? time = null, LocalCallers? callers = null)
    {
        _time = time ?? TimeProvider.System;
        _callers = callers;
    }

    /// <summary>Keeps the first <see cref="BodyLimit"/> bytes of text bodies, both ways. Off by default: it costs memory.</summary>
    public bool CaptureBodies
    {
        get => _captureBodies;
        set => _captureBodies = value;
    }

    /// <summary>Marks the response as written by Severino rather than the route's server.</summary>
    public static void MarkFromProxy(HttpContext context) => context.Items[FromProxyKey] = true;

    /// <summary>The address the request left with, for the target.</summary>
    internal static void MarkSent(HttpContext context, Uri address)
    {
        context.Items[SentKey] = address.OriginalString;
        // Now, not with the answer: a request that hangs says who it is waiting for.
        (context.Items[UpdateKey] as Action)?.Invoke();
    }

    /// <summary>A header of the answer that did not reach the client as the app sent it, up to <see cref="HeaderLimit"/> in all.</summary>
    internal static void MarkChanged(HttpContext context, string name, string original)
    {
        if (context.Items[ChangedKey] is not List<KeyValuePair<string, string>> changed)
            context.Items[ChangedKey] = changed = [];
        if (changed.Sum(c => c.Key.Length + c.Value.Length) + name.Length + original.Length <= HeaderLimit)
            changed.Add(new(name, original));
    }

    /// <summary>Why the target did not answer.</summary>
    internal static void MarkProblem(HttpContext context, string problem) => context.Items[ProblemKey] = problem;

    /// <summary>A folder route answered: where the files came from, since YARP did not forward it.</summary>
    public static void MarkFolder(HttpContext context, Guid routeId, string folder)
    {
        context.Items[FolderKey] = folder;
        context.Items[RouteKey] = routeId;
    }

    /// <summary>Entries newer than <paramref name="sequence"/> still in the buffer, oldest first.</summary>
    public IReadOnlyList<RequestEntry> Since(long sequence)
    {
        lock (_gate)
        {
            var first = Math.Max(sequence + 1, _next - Capacity);
            var result = new List<RequestEntry>((int)Math.Max(0, _next - first));
            for (var s = first; s < _next; s++)
            {
                if (_ring[s % Capacity] is { } entry && entry.Sequence == s)
                    result.Add(entry);
            }
            return result;
        }
    }

    /// <summary>Forgets everything; sequences keep increasing, so readers just see nothing new.</summary>
    public void Clear()
    {
        lock (_gate)
            Array.Clear(_ring);
    }

    public RequestEntry Add(string scheme, string authority, string method, string pathAndQuery, int status,
        bool fromProxy = false, bool isWebSocket = false, TimeSpan? duration = null, RequestDetails? details = null, string? caller = null)
    {
        lock (_gate)
        {
            var entry = new RequestEntry(_next, _time.GetLocalNow(), scheme, authority, method, pathAndQuery, status, fromProxy, isWebSocket, duration, details, caller);
            _ring[_next % Capacity] = entry;
            _next++;
            return entry;
        }
    }

    /// <summary>A TLS handshake that failed, which no request ever follows: the browser only shows a generic error.</summary>
    internal void AddFailedTls(string authority, string problem, Guid? routeId, string? caller)
    {
        lock (_gate)
        {
            var now = _time.GetLocalNow();
            var again = _lastTls.Authority == authority && _lastTls.Problem == problem && now - _lastTls.Time < SameTlsFailure;
            _lastTls = (authority, problem, now);
            if (again)
                return;
        }
        Add(RequestEntry.FailedTls, authority, "TLS", "", 0, duration: TimeSpan.Zero, details: new RequestDetails { Problem = problem, RouteId = routeId }, caller: caller);
    }

    internal string? CallerOf(System.Net.EndPoint? remote) => _callers?.Of(remote);

    /// <summary>
    /// Records every request as it arrives, and again when it is forwarded, answered and over. A
    /// WebSocket is over when its connection ends.
    /// </summary>
    internal async Task RecordAsync(HttpContext context, Func<Task> next)
    {
        var started = Stopwatch.GetTimestamp();
        var request = context.Request;
        var caller = _callers?.Of(context.Connection.RemoteIpAddress, context.Connection.RemotePort);
        var (requestHeaders, requestCut) = Headers(request.Headers);
        var isWebSocket = IsWebSocket(context);

        // Both bodies go through a tap that counts them and, when asked, keeps the first bytes.
        // A WebSocket's bytes are not a body: it is left alone.
        var capture = CaptureBodies ? BodyLimit : 0;
        TapStream? requestTap = null, responseTap = null;
        var originalBody = request.Body;
        var originalResponse = context.Features.Get<IHttpResponseBodyFeature>();
        StreamResponseBodyFeature? tapped = null;
        if (!isWebSocket && originalResponse is not null)
        {
            requestTap = new TapStream(originalBody, CapturedBodies.IsText(request.ContentType) ? capture : 0);
            request.Body = requestTap;
            responseTap = new TapStream(originalResponse.Stream, capture);
            tapped = new StreamResponseBodyFeature(responseTap, originalResponse);
            context.Features.Set<IHttpResponseBodyFeature>(tapped);
        }

        var entry = Add(request.Scheme, request.Host.Value ?? "", request.Method, ForwardAddress.PathAndQuery(request), 0,
            isWebSocket: isWebSocket, details: Details(over: false), caller: caller);
        var answered = false;
        context.Items[UpdateKey] = () => Update(null);
        context.Response.OnStarting(() =>
        {
            answered = true;
            Update(null);
            return Task.CompletedTask;
        });

        try
        {
            await next();
            // Nobody answered and nobody is waiting any more: the client left first.
            if (!context.Response.HasStarted && context.RequestAborted.IsCancellationRequested)
            {
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
                context.Items[ProblemKey] = Resources.Strings.Request_ClientLeft;
            }
            if (tapped is not null)
                await tapped.CompleteAsync();
        }
        catch when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            throw;
        }
        finally
        {
            if (tapped is not null)
            {
                request.Body = originalBody;
                context.Features.Set(originalResponse);
            }
            answered = true;
            Update(Stopwatch.GetElapsedTime(started));
        }

        void Update(TimeSpan? duration) =>
            entry.Update(answered ? context.Response.StatusCode : 0, context.Items.ContainsKey(FromProxyKey), Details(over: duration is not null), duration);

        // The bodies only when it is over: until then another thread may be writing to them.
        RequestDetails Details(bool over)
        {
            var (responseHeaders, responseCut) = Headers(context.Response.Headers);
            var proxied = context.Features.Get<IReverseProxyFeature>();
            // A service's internal route carries the service's id; a route's id is the route's.
            var routeConfig = proxied?.Route.Config;
            var routeId = (routeConfig?.Metadata?.GetValueOrDefault(ProxyConfigMapper.ServiceKey) ?? routeConfig?.RouteId) is { } id
                && Guid.TryParseExact(id, "N", out var guid) ? guid : (Guid?)null;
            return new RequestDetails
            {
                RequestHeaders = requestHeaders,
                ResponseHeaders = responseHeaders,
                HeadersCut = requestCut || responseCut,
                Target = proxied?.ProxiedDestination?.Model.Config.Address ?? context.Items[FolderKey] as string,
                Sent = context.Items[SentKey] as string,
                Problem = context.Items[ProblemKey] as string,
                Changed = context.Items[ChangedKey] is List<KeyValuePair<string, string>> changed ? [.. changed] : [],
                RouteId = routeId ?? context.Items[RouteKey] as Guid?,
                RequestBytes = requestTap?.Count ?? request.ContentLength ?? 0,
                ResponseBytes = responseTap?.Count ?? 0,
                RequestBody = over ? Body(requestTap) : null,
                ResponseBody = over && CapturedBodies.IsText(context.Response.ContentType) ? Body(responseTap) : null,
            };
        }
    }

    private static CapturedBody? Body(TapStream? tap) =>
        tap?.Captured is { Length: > 0 } bytes ? new CapturedBody(bytes, tap.Cut) : null;

    /// <summary>Every name and value, one pair per value, until <see cref="HeaderLimit"/>.</summary>
    private static (IReadOnlyList<KeyValuePair<string, string>> Headers, bool Cut) Headers(IHeaderDictionary headers)
    {
        var result = new List<KeyValuePair<string, string>>();
        var size = 0;
        foreach (var (name, values) in headers)
        {
            foreach (var value in values)
            {
                size += name.Length + (value?.Length ?? 0);
                if (size > HeaderLimit)
                    return (result, true);
                result.Add(new(name, value ?? ""));
            }
        }
        return (result, false);
    }

    // YARP upgrades on its own, without ASP.NET's WebSocket middleware, so context.WebSockets
    // never sees these: read the handshake instead. HTTP/1.1 asks with Upgrade, HTTP/2 with an
    // extended CONNECT.
    private static bool IsWebSocket(HttpContext context)
    {
        var request = context.Request;
        if (context.Features.Get<IHttpExtendedConnectFeature>() is { IsExtendedConnect: true } connect)
            return string.Equals(connect.Protocol, "websocket", StringComparison.OrdinalIgnoreCase);
        return HttpMethods.IsGet(request.Method)
            && request.Headers.Upgrade.Any(value => string.Equals(value, "websocket", StringComparison.OrdinalIgnoreCase));
    }
}
