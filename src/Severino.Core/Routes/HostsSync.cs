using Microsoft.Extensions.Logging;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Helper;
using Severino.Core.Resources;

namespace Severino.Core.Routes;

public enum HostsSyncState
{
    Pending,
    Synced,
    /// <summary>The Helper is not installed, not running, or refused this user.</summary>
    HelperUnavailable,
    /// <summary>The Helper answered but could not apply the change.</summary>
    Failed,
}

/// <param name="Pending">Route wildcards whose suffix waits for an administrator's approval.</param>
public sealed record HostsSyncStatus(HostsSyncState State, string? Detail = null, IReadOnlyList<HostEntry>? Pending = null)
{
    public IReadOnlyList<HostEntry> PendingEntries => Pending ?? [];
}

/// <summary>
/// Keeps the hosts block equal to the enabled routes. Changes are debounced and retried while
/// the Helper is unavailable. Pausing empties the block until resumed; on exit it is cleared.
/// </summary>
public sealed class HostsSync : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    private readonly ConfigService _config;
    private readonly IHelperClient _helper;
    private readonly ILogger<HostsSync> _logger;
    private readonly Dns.ExternalHosts? _file;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _timer;
    private IReadOnlyList<HostEntry>? _synced;
    private bool _stopped;
    private bool _paused;

    /// <param name="file">The hosts file, to notice when another program changes the block; null checks nothing.</param>
    public HostsSync(ConfigService config, IHelperClient helper, ILogger<HostsSync> logger, Dns.ExternalHosts? file = null)
    {
        _file = file;
        _config = config;
        _helper = helper;
        _logger = logger;
        _timer = new Timer(_ => _ = SyncAsync());
    }

    public HostsSyncStatus Status { get; private set; } = new(HostsSyncState.Pending);

    /// <summary>Raised on a thread-pool thread.</summary>
    public event EventHandler<HostsSyncStatus>? StatusChanged;

    public void Start()
    {
        _config.Changed += OnConfigChanged;
        _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Syncs now instead of waiting for the debounce; used by tests and on demand.</summary>
    public async Task SyncAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_stopped || _paused)
                return;

            var entries = HostsEntries.For(Environments.Effective(_config.Current));
            var upToDate = Status.State == HostsSyncState.Synced && _synced is not null && _synced.SequenceEqual(entries);
            if (upToDate && _file?.Holds(entries, Status.Pending, dns: false) == false)
            {
                _logger.LogWarning("The hosts block was changed by another program; writing it again");
                upToDate = false;
            }

            // Nothing to write: still ping, so a Helper that stopped shows up in the status bar.
            var status = upToDate
                ? await PingAsync(cancellationToken)
                : await SendAsync(entries, cancellationToken);
            // A ping says nothing about approvals: what the last sync reported still holds.
            if (upToDate && status.State == HostsSyncState.Synced)
                status = status with { Pending = Status.Pending };

            if (status.State == HostsSyncState.Synced)
            {
                _synced = entries;
                _timer.Change(HeartbeatInterval, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _timer.Change(RetryInterval, Timeout.InfiniteTimeSpan);
            }
            SetStatus(status);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops syncing for good and removes the block. Best effort: the Helper may be gone.</summary>
    public Task ClearAsync(CancellationToken cancellationToken) => EmptyAsync(stopForGood: true, cancellationToken);

    /// <summary>Removes the block until <see cref="Resume"/>, so the route domains resolve as on the internet.</summary>
    public Task PauseAsync(CancellationToken cancellationToken) => EmptyAsync(stopForGood: false, cancellationToken);

    /// <summary>Writes the block back and follows the routes again.</summary>
    public void Resume()
    {
        if (_stopped || !_paused)
            return;
        _paused = false;
        _config.Changed += OnConfigChanged;
        _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private async Task EmptyAsync(bool stopForGood, CancellationToken cancellationToken)
    {
        _config.Changed -= OnConfigChanged;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _stopped |= stopForGood;
            _paused = true;
            var status = await SendAsync([], cancellationToken);
            _synced = status.State == HostsSyncState.Synced ? [] : null;
            SetStatus(status);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _config.Changed -= OnConfigChanged;
        _timer.Dispose();
    }

    private void OnConfigChanged(object? sender, SeverinoConfig e)
    {
        if (_synced is not null && _synced.SequenceEqual(HostsEntries.For(Environments.Effective(e))))
            return;
        _timer.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    private Task<HostsSyncStatus> PingAsync(CancellationToken cancellationToken) =>
        RequestAsync(HelperRequest.Ping(), cancellationToken);

    private async Task<HostsSyncStatus> SendAsync(IReadOnlyList<HostEntry> entries, CancellationToken cancellationToken)
    {
        var status = await RequestAsync(HelperRequest.Sync(entries), cancellationToken);
        if (status.State == HostsSyncState.Synced)
            _logger.LogInformation("Hosts synced with {Count} entries", entries.Count);
        return status;
    }

    private async Task<HostsSyncStatus> RequestAsync(HelperRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _helper.SendAsync(request, cancellationToken);
            if (response.ProtocolVersion != HelperProtocol.Version)
                return new(HostsSyncState.Failed, string.Format(Strings.Helper_OtherVersion, response.HelperVersion));
            if (!response.Ok)
                return new(HostsSyncState.Failed, response.Error);

            return new(HostsSyncState.Synced, Pending: response.Pending);
        }
        catch (HelperUnavailableException ex)
        {
            // Retried every few seconds while the Helper is missing: log the details only once.
            if (Status.State == HostsSyncState.HelperUnavailable)
                _logger.LogDebug("Helper still unavailable: {Reason}", ex.Message);
            else
                _logger.LogWarning(ex, "Helper unavailable");
            return new(HostsSyncState.HelperUnavailable, ex.Message);
        }
    }

    private void SetStatus(HostsSyncStatus status)
    {
        if (status.State == Status.State && status.Detail == Status.Detail && status.PendingEntries.SequenceEqual(Status.PendingEntries))
            return;
        Status = status;
        StatusChanged?.Invoke(this, status);
    }
}
