using System.Collections.Concurrent;
using System.Net.Sockets;
using Severino.Core.Configuration;
using Severino.Core.Routes;

namespace Severino.Proxy;

/// <summary>
/// Whether each enabled route's target is well. On an interval it opens a TCP connection, and asks
/// for the route's health path when it has one. Without one, Severino asks the app nothing on its own:
/// it goes by the answers that pass through the proxy (see <see cref="Answered"/>).
/// </summary>
public sealed class HealthMonitor : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long a port-forwarded connection must stay open: kubectl accepts first and closes when the pod does not answer.</summary>
    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(2);

    /// <summary>Server errors in a row before a target counts as failing: one broken page among good ones does not.</summary>
    public const int FailingAnswers = 3;

    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Guid, Status> _status = new();

    /// <summary>The server errors in a row each target gave the traffic, and the last one; no entry after a good answer.</summary>
    private readonly Dictionary<Guid, (int Count, int Status)> _errors = [];
    private readonly Lock _gate = new();
    private IReadOnlyList<Probe> _probes = [];
    private Task? _loop;
    private bool _disposed;

    public HealthMonitor(TimeSpan? interval = null) => _interval = interval ?? TimeSpan.FromSeconds(5);

    /// <summary>Raised on a thread-pool thread when a route's target goes up or down, other ports of it do, or its trouble changes.</summary>
    public event EventHandler<RouteHealth>? Changed;

    /// <summary>
    /// Last result per route: the port opens and, with a health path, it answers well there. Routes
    /// not checked yet are missing. Errors only seen in the traffic do not take it down.
    /// </summary>
    public bool? IsUp(Guid routeId) => _status.TryGetValue(routeId, out var status) ? status.Up : null;

    /// <summary>What is wrong with a target whose port opens; null when nothing is known to be.</summary>
    public TargetTrouble? Trouble(Guid routeId)
    {
        lock (_gate)
        {
            if (!_status.TryGetValue(routeId, out var status) || status.Down.Count > 0)
                return null;
            if (status.Checked)
                return status.Trouble;
            return _errors.TryGetValue(routeId, out var errors) && errors.Count >= FailingAnswers ? new(errors.Status, null) : null;
        }
    }

    /// <summary>
    /// An answer a target gave to the traffic, with its own status: never one of Severino's pages.
    /// After <see cref="FailingAnswers"/> server errors in a row the target is in trouble, until it
    /// answers anything else or goes down.
    /// </summary>
    public void Answered(Guid routeId, int status)
    {
        lock (_gate)
        {
            var before = _errors.GetValueOrDefault(routeId);
            if (status < 500)
            {
                if (!_errors.Remove(routeId) || before.Count < FailingAnswers)
                    return;
            }
            else
            {
                _errors[routeId] = (before.Count + 1, status);
                if (before.Count + 1 < FailingAnswers || (before.Count >= FailingAnswers && before.Status == status))
                    return;
            }
        }
        if (IsUp(routeId) is { } up)
            Changed?.Invoke(this, new RouteHealth(routeId, up));
    }

    /// <summary>The ports of a service that do not answer while others do; empty when all do, or none.</summary>
    public IReadOnlyList<int> DownPorts(Guid routeId) =>
        _status.TryGetValue(routeId, out var status) && status.Down.Count < status.Ports ? status.Down : [];

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>
    /// Replaces the routes to watch and checks them right away. A service route is up when the
    /// destination of every port accepts a connection, and keeps it if it goes through a port-forward.
    /// </summary>
    public void Update(IReadOnlyList<RouteEntry> routes, IReadOnlyList<ServiceRoute>? services = null)
    {
        var probes = new List<Probe>();
        foreach (var route in routes.Where(r => r.Enabled))
        {
            if (RouteRules.FolderOf(route.Target) is { } folder)
                probes.Add(new(route.Id, [], Folder: folder));
            else if (RouteRules.TryParseTarget(route.Target, out var target, out _))
                probes.Add(new(route.Id, [new(0, target.IdnHost, target.Port)], Check: CheckOf(route, target)));
        }
        foreach (var service in (services ?? []).Where(s => s.Enabled && s.Ports.Count > 0))
            probes.Add(new(service.Id, [.. service.Ports.Select(p => new Endpoint(p.Port, p.TargetHost, p.TargetPort))], service.PortForward));

        // What the old target answered says nothing about the new one. Compared by what is asked:
        // records with lists are only equal to themselves.
        var before = _probes.ToDictionary(p => p.Id, p => p.Signature);
        var now = probes.ToDictionary(p => p.Id, p => p.Signature);
        _probes = probes;
        lock (_gate)
        {
            foreach (var id in _errors.Keys.Where(id => !now.TryGetValue(id, out var signature) || before.GetValueOrDefault(id) != signature).ToList())
                _errors.Remove(id);
        }
        foreach (var id in _status.Keys.Except(probes.Select(p => p.Id)))
            _status.TryRemove(id, out _);
        _ = CheckAllAsync(_stop.Token);
    }

    /// <summary>Safe to call more than once.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _stop.CancelAsync();
        if (_loop is not null)
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            do
            {
                await CheckAllAsync(cancellationToken);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task CheckAllAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(_probes.Select(p => CheckAsync(p, cancellationToken)));

    private async Task CheckAsync(Probe probe, CancellationToken cancellationToken)
    {
        Status status;
        if (probe.Folder is { } folder)
        {
            // A folder answers while it exists.
            status = new(1, Directory.Exists(folder) ? [] : [0]);
        }
        else
        {
            var answers = await Task.WhenAll(probe.Ends.Select(e => probe.Forwarded
                ? HoldsConnectionAsync(e.Host, e.TargetPort, cancellationToken)
                : CanConnectAsync(e.Host, e.TargetPort, cancellationToken)));
            status = new(probe.Ends.Count, [.. probe.Ends.Where((_, i) => !answers[i]).Select(e => e.Port)]);
            if (probe.Check is { } check && status.Down.Count == 0)
                status = status with { Checked = true, Trouble = await check.RunAsync(cancellationToken) };
        }
        if (cancellationToken.IsCancellationRequested || !_probes.Contains(probe))
            return;

        // Checks for the same route can overlap (Update plus the timer); only the first to see
        // a new value reports it.
        bool changed;
        lock (_gate)
        {
            changed = !_status.TryGetValue(probe.Id, out var before) || !before.Down.SequenceEqual(status.Down) || before.Trouble != status.Trouble;
            _status[probe.Id] = status;
            // It comes back as another run of the app, which starts clean.
            if (status.Down.Count > 0)
                _errors.Remove(probe.Id);
        }
        if (changed)
            Changed?.Invoke(this, new RouteHealth(probe.Id, status.Up));
    }

    /// <param name="Port">What the app calls, to name it when it is down.</param>
    private sealed record Endpoint(int Port, string Host, int TargetPort);

    private sealed record Probe(Guid Id, IReadOnlyList<Endpoint> Ends, bool Forwarded = false, string? Folder = null, HealthCheck? Check = null)
    {
        public string Signature { get; } = $"{string.Join(' ', Ends)} {Folder} {Check}";
    }

    /// <param name="Checked">The health path was asked, so its answer decides, not the traffic.</param>
    private sealed record Status(int Ports, IReadOnlyList<int> Down, bool Checked = false, TargetTrouble? Trouble = null)
    {
        public bool Up => Down.Count == 0 && Trouble is null;
    }

    /// <summary>The route's health path on its target, with the Host the route sends; null without one.</summary>
    private static HealthCheck? CheckOf(RouteEntry route, Uri target)
    {
        if (RouteRules.NormalizeHealthPath(route.HealthPath) is not { Length: > 0 } path || !Uri.TryCreate(target.GetLeftPart(UriPartial.Authority) + path, UriKind.Absolute, out var url))
            return null;
        // A wildcard has no single original name to send.
        var original = route.PreserveHost && RouteRules.Normalize(route.Domain) is { } domain && !domain.StartsWith("*.", StringComparison.Ordinal) ? domain : null;
        return new(url, RouteRules.NormalizeHostHeader(route.HostHeader) ?? original, route.IgnoreTargetCertErrors);
    }

    /// <summary>
    /// True when the connection opens and is still open after a moment, or the other side spoke.
    /// Opening alone says nothing about a port-forward: the local kubectl accepts it before trying the pod.
    /// </summary>
    public static async Task<bool> HoldsConnectionAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connecting.CancelAfter(ConnectTimeout);
        using var holding = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            using var socket = await ParallelConnect.ConnectAsync(host, port, connecting.Token);
            holding.CancelAfter(HoldTime);
            return await socket.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, holding.Token) > 0;
        }
        catch (OperationCanceledException)
        {
            // Quiet and open for the whole time is what a server waiting for its client looks like.
            return holding.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>True when a TCP connection to <paramref name="host"/>:<paramref name="port"/> opens within a second.</summary>
    public static async Task<bool> CanConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            using var socket = await ParallelConnect.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }
}

public sealed record RouteHealth(Guid RouteId, bool IsUp);
