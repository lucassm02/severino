using System.Collections.Concurrent;
using System.Net.Sockets;
using Severino.Core.Configuration;
using Severino.Core.Routes;

namespace Severino.Proxy;

/// <summary>Opens a TCP connection to each enabled route's target on an interval.</summary>
public sealed class HealthMonitor : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long a port-forwarded connection must stay open: kubectl accepts first and closes when the pod does not answer.</summary>
    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Guid, Status> _status = new();
    private readonly Lock _gate = new();
    private IReadOnlyList<Probe> _probes = [];
    private Task? _loop;
    private bool _disposed;

    public HealthMonitor(TimeSpan? interval = null) => _interval = interval ?? TimeSpan.FromSeconds(5);

    /// <summary>Raised on a thread-pool thread when a route's target goes up or down, or other ports of it do.</summary>
    public event EventHandler<RouteHealth>? Changed;

    /// <summary>Last result per route; routes not checked yet are missing.</summary>
    public bool? IsUp(Guid routeId) => _status.TryGetValue(routeId, out var status) ? status.Down.Count == 0 : null;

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
                probes.Add(new(route.Id, [new(0, target.IdnHost, target.Port)]));
        }
        foreach (var service in (services ?? []).Where(s => s.Enabled && s.Ports.Count > 0))
            probes.Add(new(service.Id, [.. service.Ports.Select(p => new Endpoint(p.Port, p.TargetHost, p.TargetPort))], service.PortForward));

        _probes = probes;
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
        }
        if (cancellationToken.IsCancellationRequested || !_probes.Contains(probe))
            return;

        // Checks for the same route can overlap (Update plus the timer); only the first to see
        // a new value reports it.
        bool changed;
        lock (_gate)
        {
            changed = !_status.TryGetValue(probe.Id, out var before) || !before.Down.SequenceEqual(status.Down);
            _status[probe.Id] = status;
        }
        if (changed)
            Changed?.Invoke(this, new RouteHealth(probe.Id, status.Down.Count == 0));
    }

    /// <param name="Port">What the app calls, to name it when it is down.</param>
    private sealed record Endpoint(int Port, string Host, int TargetPort);

    private sealed record Probe(Guid Id, IReadOnlyList<Endpoint> Ends, bool Forwarded = false, string? Folder = null);

    private sealed record Status(int Ports, IReadOnlyList<int> Down);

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
