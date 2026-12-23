using System.IO;
using System.Net;
using Microsoft.Extensions.Logging;
using Severino.App.Resources;
using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Network;
using Severino.Core.Wsl;
using Severino.Proxy;

namespace Severino.App.Services;

public enum WslCallerState
{
    /// <summary>The distro is not running; the agent starts when it does.</summary>
    Stopped,
    Starting,
    Applied,
    /// <summary>Running, with something left out.</summary>
    Partial,
    Failed,
    /// <summary>Severino is paused: the distro resolves the names as without it.</summary>
    Paused,
}

/// <param name="Count">Names in the distro.</param>
/// <param name="Detail">What went wrong or stayed out, one per line.</param>
/// <param name="Version">The agent's.</param>
public sealed record WslCallerStatus(string Distro, WslCallerState State, int Count = 0, string? Detail = null, string? Version = null);

/// <summary>
/// Lets apps in the chosen WSL distros call the web routes and the services by name, through
/// Severino: an agent in each distro (see <see cref="WslAgentHost"/>) listens for the addresses
/// and brings the connections here, where they enter by the same ports as those of Windows apps.
/// Rules, HTTPS, passwords and the request log are the same for both. A stopped distro is never
/// started for this.
/// </summary>
public sealed class WslCallers(ConfigService config, IWslShell shell, IWslAgentHost agents, ServiceDiscovery discovery, ProxyServer proxy, ServiceForwarder services,
    LocalCallers callers, ILogger<WslCallers> logger, TimeSpan? settle = null) : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);

    /// <summary>An agent that ended sooner than this did not work; after a few of those, it waits for the user.</summary>
    private static readonly TimeSpan WorkedFor = TimeSpan.FromSeconds(30);
    private const int MaxFailures = 3;

    /// <summary>
    /// How long to leave a distro alone after its agent ended. In a <c>wsl --shutdown</c> it still
    /// shows as running for a moment, and a command sent then would start it again.
    /// </summary>
    private readonly TimeSpan _settle = settle ?? TimeSpan.FromSeconds(5);

    // For the sessions, which cannot see the constructor's parameters.
    private readonly LocalCallers _callers = callers;
    private readonly ILogger _logger = logger;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Trouble> _troubles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WslCallerStatus> _status = new(StringComparer.OrdinalIgnoreCase);
    private Task? _loop;
    private volatile bool _paused;

    /// <summary>Raised on a thread-pool thread when a distro's status changes.</summary>
    public event EventHandler? Changed;

    /// <summary>One line per chosen distro.</summary>
    public IReadOnlyList<WslCallerStatus> Statuses
    {
        get
        {
            lock (_status)
                return [.. config.Current.Settings.WslDistros.Select(d => _status.GetValueOrDefault(d) ?? new WslCallerStatus(d, WslCallerState.Stopped))];
        }
    }

    public void Start()
    {
        config.Changed += OnConfigChanged;
        proxy.StatusChanged += OnProxyChanged;
        services.StatusChanged += OnServicesChanged;
        _loop ??= Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>Paused, the distros resolve the names as without Severino.</summary>
    public Task PauseAsync()
    {
        _paused = true;
        return SyncAsync(CancellationToken.None);
    }

    public Task ResumeAsync()
    {
        _paused = false;
        return SyncAsync(CancellationToken.None);
    }

    /// <summary>Starts every agent of a running chosen distro again, working or not.</summary>
    public async Task RetryAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopSessionsAsync([.. _sessions.Values], StopTimeout);
            _troubles.Clear();
        }
        finally
        {
            _gate.Release();
        }
        await SyncAsync(CancellationToken.None);
    }

    /// <summary>On exit: the agents take the names out and leave, waiting at most <paramref name="limit"/>.</summary>
    public async Task StopAsync(TimeSpan limit)
    {
        await StopWatchingAsync();
        await _gate.WaitAsync();
        try
        {
            await StopSessionsAsync([.. _sessions.Values], limit);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>"Limpar tudo": the agents leave, and go away from every distro that got one.</summary>
    public async Task RemoveEverywhereAsync(TimeSpan limit)
    {
        await StopAsync(StopTimeout);
        await RemoveAsync(shell, Holding(config.Current), limit);
        config.Update(c => c with { State = c.State with { WslAgentDistros = [] } });
    }

    /// <summary>Distros that have, or may have, something of Severino's.</summary>
    public static IReadOnlyCollection<string> Holding(SeverinoConfig config) =>
        [.. config.Settings.WslDistros.Union(config.State.WslAgentDistros, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// "Limpar tudo" and <c>--cleanup</c>: takes everything out of <paramref name="distros"/>,
    /// stopped ones included, in parallel.
    /// </summary>
    public static async Task RemoveAsync(IWslShell shell, IReadOnlyCollection<string> distros, TimeSpan limit)
    {
        if (distros.Count == 0)
            return;
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            await Task.WhenAll(distros.Select(d => shell.RunAsRootAsync(d, WslAgentScript.Remove(d), timeout.Token)));
        }
        catch (OperationCanceledException)
        {
            // Without the agent running, its file in a distro that did not answer does nothing.
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(StopTimeout);

    private async Task StopWatchingAsync()
    {
        config.Changed -= OnConfigChanged;
        proxy.StatusChanged -= OnProxyChanged;
        services.StatusChanged -= OnServicesChanged;
        if (!_stop.IsCancellationRequested)
            await _stop.CancelAsync();
        if (_loop is not null)
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void OnConfigChanged(object? sender, SeverinoConfig updated) => _ = SyncAsync(_stop.Token);

    private void OnProxyChanged(object? sender, ProxyStatus status) => _ = Task.Run(() => PublishAsync(_stop.Token));

    private void OnServicesChanged(object? sender, EventArgs e) => _ = Task.Run(() => PublishAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            do
            {
                await SyncAsync(cancellationToken);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>What answers on Windows changed: tells the agents already running.</summary>
    private Task PublishAsync(CancellationToken cancellationToken) => LockedAsync(async () =>
    {
        if (_paused)
            return;
        var plan = CurrentPlan();
        foreach (var session in _sessions.Values)
            await session.PublishAsync(plan);
    }, cancellationToken);

    /// <summary>An agent in every running chosen distro and in no other, each with what answers now.</summary>
    public Task SyncAsync(CancellationToken cancellationToken) => LockedAsync(async () =>
    {
        var chosen = config.Current.Settings.WslDistros;
        await StopSessionsAsync([.. _sessions.Values.Where(s => _paused || s.Ended || !chosen.Contains(s.Distro, StringComparer.OrdinalIgnoreCase))], StopTimeout);

        var leftovers = config.Current.State.WslAgentDistros.Except(chosen, StringComparer.OrdinalIgnoreCase).ToList();
        lock (_status)
        {
            foreach (var distro in _status.Keys.Except(chosen, StringComparer.OrdinalIgnoreCase).ToList())
                _status.Remove(distro);
        }
        if (chosen.Count == 0 && leftovers.Count == 0)
            return;

        var running = (await discovery.SourcesAsync(cancellationToken)).Where(s => s.IsWsl).Select(s => s.Distro!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var distro in leftovers.Where(running.Contains))
        {
            var removed = await shell.RunAsRootAsync(distro, WslAgentScript.Remove(distro), cancellationToken);
            if (removed.Succeeded)
                Track(distro, holds: false);
        }

        var plan = CurrentPlan();
        foreach (var distro in chosen)
        {
            if (_paused)
            {
                SetStatus(new(distro, WslCallerState.Paused));
                continue;
            }
            if (!running.Contains(distro))
            {
                _troubles.Remove(distro);
                if (!_sessions.ContainsKey(distro))
                    SetStatus(new(distro, WslCallerState.Stopped));
                continue;
            }
            if (_sessions.TryGetValue(distro, out var session))
            {
                await session.PublishAsync(plan);
                continue;
            }
            // Given up on, until the distro restarts or the user asks again; or it only just ended.
            if (_troubles.TryGetValue(distro, out var trouble) && (trouble.Failures >= MaxFailures || DateTimeOffset.UtcNow - trouble.At < _settle))
                continue;
            await StartAgentAsync(distro, plan, cancellationToken);
        }
    }, cancellationToken);

    private async Task StartAgentAsync(string distro, WslPlan plan, CancellationToken cancellationToken)
    {
        SetStatus(new(distro, WslCallerState.Starting));
        Track(distro, holds: true);
        IWslAgentLink? link = null;
        try
        {
            link = await agents.StartAsync(distro, cancellationToken);
            var session = new Session(this, distro, link, plan);
            var hello = await session.Tunnel.Hello.WaitAsync(HelloTimeout, cancellationToken);
            if (hello.Protocol != WslTunnel.Protocol)
                throw new WslAgentException(string.Format(Strings.Wsl_AgentVersion, hello.Version));
            session.Version = hello.Version;
            _sessions[distro] = session;
            await session.PublishAsync(plan);
            _logger.LogInformation("WSL agent {Version} running in {Distro}", hello.Version, distro);
        }
        catch (Exception ex) when (ex is WslAgentException or TimeoutException or EndOfStreamException)
        {
            var detail = ex.Message;
            if (link is not null)
            {
                await link.StopAsync(TimeSpan.FromSeconds(1));
                var said = await link.Ended;
                await link.DisposeAsync();
                if (ex is not WslAgentException)
                    detail = said.Length > 0 ? said : Strings.Wsl_NoAnswer;
            }
            // Not tried again every few seconds: that would only keep the distro awake.
            _troubles[distro] = new(MaxFailures, DateTimeOffset.UtcNow);
            _logger.LogWarning("WSL agent in {Distro} did not start: {Error}", distro, detail);
            SetStatus(new(distro, WslCallerState.Failed, Detail: detail));
        }
        catch when (link is not null)
        {
            await link.DisposeAsync();
            throw;
        }
    }

    /// <summary>The agent left on its own: the distro stopped, or it broke.</summary>
    private void OnAgentEnded(Session session, string said)
    {
        _logger.LogInformation("WSL agent in {Distro} ended: {Error}", session.Distro, said.Length > 0 ? said : "no message");
        _ = LockedAsync(async () =>
        {
            if (_sessions.GetValueOrDefault(session.Distro) != session)
                return; // stopped from here
            _sessions.Remove(session.Distro);
            await session.Link.DisposeAsync();
            var worked = DateTimeOffset.UtcNow - session.Since > WorkedFor;
            var failures = worked ? 0 : (_troubles.GetValueOrDefault(session.Distro)?.Failures ?? 0) + 1;
            _troubles[session.Distro] = new(failures, DateTimeOffset.UtcNow);
            SetStatus(failures >= MaxFailures
                ? new(session.Distro, WslCallerState.Failed, Detail: said.Length > 0 ? said : Strings.Wsl_AgentEnded)
                : new(session.Distro, WslCallerState.Stopped));
        }, _stop.Token);
    }

    private async Task StopSessionsAsync(IReadOnlyCollection<Session> sessions, TimeSpan limit)
    {
        foreach (var session in sessions)
            _sessions.Remove(session.Distro);
        await Task.WhenAll(sessions.Select(async session =>
        {
            await session.Link.StopAsync(limit);
            await session.Link.DisposeAsync();
        }));
    }

    private WslPlan CurrentPlan() => WslPlan.For(Environments.Effective(config.Current), proxy.Status, proxy.HttpsStatus, services.Statuses);

    private async Task LockedAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WSL callers sync failed");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Remembers, in the config, whether <paramref name="distro"/> has the agent, so it can be taken out later, even in another run.</summary>
    private void Track(string distro, bool holds)
    {
        if (config.Current.State.WslAgentDistros.Contains(distro, StringComparer.OrdinalIgnoreCase) == holds)
            return;
        config.Update(c =>
        {
            var others = c.State.WslAgentDistros.Where(d => !d.Equals(distro, StringComparison.OrdinalIgnoreCase)).ToList();
            if (holds)
                others.Add(distro);
            return c with { State = c.State with { WslAgentDistros = others } };
        });
    }

    private void SetStatus(WslCallerStatus status)
    {
        lock (_status)
        {
            if (_status.GetValueOrDefault(status.Distro) == status)
                return;
            _status[status.Distro] = status;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed record Trouble(int Failures, DateTimeOffset At);

    /// <summary>A running agent and what it was told last.</summary>
    private sealed class Session
    {
        private readonly WslCallers _owner;
        private volatile WslPlan _plan;
        private bool _told;

        public Session(WslCallers owner, string distro, IWslAgentLink link, WslPlan plan)
        {
            _owner = owner;
            _plan = plan;
            Distro = distro;
            Link = link;
            Tunnel = new WslTunnel(link.FromAgent, link.ToAgent, Destination, $"WSL ({distro})", owner._callers, owner._logger);
            Tunnel.StatusReceived += OnStatus;
            _ = RunAsync();
        }

        public string Distro { get; }
        public IWslAgentLink Link { get; }
        public WslTunnel Tunnel { get; }
        public string? Version { get; set; }
        public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;
        public bool Ended { get; private set; }

        public async Task PublishAsync(WslPlan plan)
        {
            var before = _plan;
            _plan = plan;
            if (_told && plan.Config.Endpoints.SequenceEqual(before.Config.Endpoints) && plan.Config.Names.SequenceEqual(before.Config.Names))
            {
                if (_last is { } status && !plan.LeftOut.SequenceEqual(before.LeftOut))
                    OnStatus(status);
                return;
            }
            _told = true;
            await Tunnel.ConfigureAsync(plan.Config);
        }

        private WslAgentStatus? _last;

        private IPEndPoint? Destination(string endpoint) => _plan.Destinations.GetValueOrDefault(endpoint);

        private void OnStatus(WslAgentStatus status)
        {
            _last = status;
            var lines = new List<string>(_plan.LeftOut);
            lines.AddRange(status.Refused.Where(r => r.Error != WslAgentStatus.HeldByAnother).Select(r => $"{r.Endpoint}: {r.Error}"));
            if (status.Error is { } error)
                lines.Add(error);
            var partial = lines.Count > 0;
            if (!status.Redirect)
                lines.Add(Strings.Wsl_NoIptables);
            _owner.SetStatus(new(Distro, partial ? WslCallerState.Partial : WslCallerState.Applied, status.Names,
                lines.Count > 0 ? string.Join('\n', lines) : null, Version));
        }

        private async Task RunAsync()
        {
            await Tunnel.RunAsync(CancellationToken.None);
            // The tunnel broke with the agent alive: it has nobody to talk to.
            await Link.StopAsync(StopTimeout);
            var said = await Link.Ended;
            Ended = true;
            _owner.OnAgentEnded(this, said);
        }
    }
}
