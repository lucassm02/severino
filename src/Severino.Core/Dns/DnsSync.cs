using Microsoft.Extensions.Logging;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Helper;
using Severino.Core.Resources;
using Severino.Core.Routes;

namespace Severino.Core.Dns;

/// <param name="Pending">Entries with a public address the Helper is holding back until an administrator approves them.</param>
public sealed record DnsSyncStatus(HostsSyncState State, string? Detail = null, IReadOnlyList<HostEntry>? Pending = null)
{
    public IReadOnlyList<HostEntry> PendingEntries => Pending ?? [];
}

/// <summary>
/// Keeps the hosts DNS block equal to the enabled DNS entries. Unlike the routes block it is
/// never emptied on exit or pause: the entries stand in for lines written by hand.
/// </summary>
public sealed class DnsSync : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);

    private readonly ConfigService _config;
    private readonly IHelperClient _helper;
    private readonly ILogger<DnsSync> _logger;
    private readonly ExternalHosts? _file;
    private readonly TimeSpan _checkInterval;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _timer;
    private IReadOnlyList<HostEntry>? _synced;
    private bool _stopped;

    /// <param name="file">The hosts file, to notice when another program changes the block; null checks nothing.</param>
    public DnsSync(ConfigService config, IHelperClient helper, ILogger<DnsSync> logger, ExternalHosts? file = null, TimeSpan? checkInterval = null)
    {
        _file = file;
        _checkInterval = checkInterval ?? CheckInterval;
        _config = config;
        _helper = helper;
        _logger = logger;
        _timer = new Timer(_ => _ = CheckAsync());
    }

    public DnsSyncStatus Status { get; private set; } = new(HostsSyncState.Pending);

    /// <summary>Raised on a thread-pool thread.</summary>
    public event EventHandler<DnsSyncStatus>? StatusChanged;

    public void Start()
    {
        _config.Changed += OnConfigChanged;
        _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    /// <summary>What the block should hold now: only the active environment counts.</summary>
    private static IReadOnlyList<HostEntry> Wanted(SeverinoConfig config) => DnsRules.BlockEntries(Environments.Effective(config).DnsEntries);

    /// <summary>On the timer: sends the block when the entries changed, the last try failed, or the file lost it.</summary>
    private async Task CheckAsync()
    {
        if (_stopped)
            return;
        var wanted = Wanted(_config.Current);
        if (Status.State == HostsSyncState.Synced && _synced is not null && _synced.SequenceEqual(wanted))
        {
            if (_file?.Holds(wanted, Status.PendingEntries, dns: true) != false)
            {
                Rest();
                return;
            }
            _logger.LogWarning("The DNS block in the hosts file was changed by another program; writing it again");
        }
        await SyncAsync();
    }

    /// <summary>In sync: only the file is worth looking at from time to time.</summary>
    private void Rest() => _timer.Change(_file is null ? Timeout.InfiniteTimeSpan : _checkInterval, Timeout.InfiniteTimeSpan);

    /// <summary>Sends the block again, e.g. right after an approval.</summary>
    public async Task SyncAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_stopped)
                return;
            var entries = Wanted(_config.Current);
            var status = await SendAsync(entries, cancellationToken);
            if (status.State == HostsSyncState.Synced)
            {
                _synced = entries;
                Rest();
            }
            else
            {
                _synced = null;
                _timer.Change(RetryInterval, Timeout.InfiniteTimeSpan);
            }
            SetStatus(status);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// "Limpar tudo": takes the DNS block out and stops following the entries, which stay in the
    /// config for the next start. Best effort, the Helper may be gone.
    /// </summary>
    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        _config.Changed -= OnConfigChanged;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _stopped = true;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            SetStatus(await SendAsync([], cancellationToken));
            _synced = null;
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
        if (_synced is not null && _synced.SequenceEqual(Wanted(e)))
            return;
        _timer.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    private async Task<DnsSyncStatus> SendAsync(IReadOnlyList<HostEntry> entries, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _helper.SendAsync(HelperRequest.SyncDns(entries), cancellationToken);
            if (response.ProtocolVersion != HelperProtocol.Version)
                return new(HostsSyncState.Failed, string.Format(Strings.Helper_OtherVersion, response.HelperVersion));
            if (!response.Ok)
                return new(HostsSyncState.Failed, response.Error);
            _logger.LogInformation("DNS block synced with {Count} entries, {Pending} awaiting approval", entries.Count, response.Pending?.Count ?? 0);
            return new(HostsSyncState.Synced, Pending: response.Pending);
        }
        catch (HelperUnavailableException ex)
        {
            if (Status.State != HostsSyncState.HelperUnavailable)
                _logger.LogWarning(ex, "Helper unavailable for the DNS block");
            return new(HostsSyncState.HelperUnavailable, ex.Message);
        }
    }

    private void SetStatus(DnsSyncStatus status)
    {
        if (status.State == Status.State && status.Detail == Status.Detail && status.PendingEntries.SequenceEqual(Status.PendingEntries))
            return;
        Status = status;
        StatusChanged?.Invoke(this, status);
    }
}
