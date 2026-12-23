using System.Collections.Concurrent;
using System.Net;
using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Dns;
using Severino.Core.Resources;

namespace Severino.Core.Routes;

/// <param name="Result">What changed; null when the source could not be asked.</param>
/// <param name="Error">Why the source could not be asked, in words for the person.</param>
/// <param name="Added">New services that came in on their own, where the source is set to do so.</param>
public sealed record RefreshOutcome(RefreshResult? Result, string? Error = null, IReadOnlyList<ServiceRoute>? Added = null)
{
    public DateTimeOffset At { get; init; } = DateTimeOffset.Now;

    public IReadOnlyList<ServiceRoute> AddedServices => Added ?? [];

    /// <summary>"2 serviços com portas novas · não encontrados agora: velho".</summary>
    public string Describe()
    {
        if (Error is not null || Result is null)
            return Error ?? "";
        var parts = new List<string>();
        if (Result.Updated.Count > 0)
            parts.Add(Result.Updated.Count == 1 ? Strings.Refresh_OneNewPorts : string.Format(Strings.Refresh_ManyNewPorts, Result.Updated.Count));
        if (AddedServices.Count > 0)
            parts.Add(string.Format(Strings.Refresh_Added, Names(AddedServices)));
        if (parts.Count == 0)
            parts.Add(Strings.Refresh_NothingChanged);
        if (Result.Stopped.Count > 0)
            parts.Add(string.Format(Strings.Refresh_Stopped, Names(Result.Stopped)));
        if (Result.Missing.Count > 0)
            parts.Add(string.Format(Strings.Refresh_Missing, Names(Result.Missing)));
        return string.Join(" · ", parts);
    }

    private static string Names(IReadOnlyList<ServiceRoute> routes) => string.Join(", ", routes.Select(r => r.Names[0]));
}

/// <summary>
/// "Atualizar" for one source: asks kubectl or docker again and moves the routes from it to the
/// ports of now, keeping their names. Services that are new there are suggested or added, as the
/// source is set. Used by the button and by <see cref="ServiceWatcher"/>.
/// </summary>
public sealed class ServiceRefresher(ServiceDiscovery discovery, ServiceRouteService services, DnsService? dns = null)
{
    private readonly ConcurrentDictionary<string, RefreshOutcome> _last = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<DiscoveredService>> _found = new();

    /// <summary>Raised, on any thread, when what a source last answered changes: an error, or services gone or new.</summary>
    public event EventHandler? Reported;

    /// <summary>Raised, on any thread, every time a source was asked, changed or not.</summary>
    public event EventHandler? Asked;

    /// <summary>One source, whatever the service: same tool, same place, same context.</summary>
    public static string Key(ServiceOrigin o) => $"{o.Kind}|{o.Source}|{o.Context}";

    /// <summary>What the source last answered, to the button or to the watcher; null before the first time.</summary>
    public RefreshOutcome? LastOf(ServiceOrigin origin) => _last.GetValueOrDefault(Key(origin));

    /// <summary>The services of the last answer that are new, as the config is now.</summary>
    public IReadOnlyList<DiscoveredService> NewOf(ServiceOrigin origin) =>
        _found.TryGetValue(Key(origin), out var found) ? services.NewIn(origin, found) : [];

    /// <summary>Imports what <see cref="NewOf"/> has, with the source's own choices.</summary>
    public IReadOnlyList<PlannedService> AddNew(ServiceOrigin origin) => Add(origin, NewOf(origin));

    /// <summary>Takes the new services as seen: they are not suggested again.</summary>
    public void DismissNew(ServiceOrigin origin)
    {
        var seen = NewOf(origin);
        services.UpdateSource(origin, s => ServiceSources.Learn(s, seen));
    }

    public string DockerContextOf(ServiceOrigin origin) => services.SourceOf(origin).DockerContext;

    public Task<bool> IsRunningAsync(CommandSource source, CancellationToken cancellationToken) => discovery.IsRunningAsync(source, cancellationToken);

    public void Report(ServiceOrigin origin, RefreshOutcome outcome)
    {
        var before = LastOf(origin);
        _last[Key(origin)] = outcome;
        if (before?.Error != outcome.Error || !Gone(before).SequenceEqual(Gone(outcome)))
            Reported?.Invoke(this, EventArgs.Empty);
        Asked?.Invoke(this, EventArgs.Empty);
    }

    private static IEnumerable<(Guid, bool)> Gone(RefreshOutcome? outcome) =>
        outcome?.Result is { } r ? r.Missing.Select(m => (m.Id, false)).Concat(r.Stopped.Select(s => (s.Id, true))) : [];

    public async Task<RefreshOutcome> RefreshAsync(ServiceOrigin origin, CancellationToken cancellationToken)
    {
        var (found, error) = await AskAsync(origin, cancellationToken);
        if (found is null)
        {
            var failed = new RefreshOutcome(null, error);
            Report(origin, failed);
            return failed;
        }

        var newBefore = NewOf(origin).Select(s => s.Id).ToList();
        var result = services.Refresh(origin, found);
        var source = services.SourceOf(origin);
        if (source.Known is null)
            services.UpdateSource(origin, s => s.Known is null ? ServiceSources.Learn(s, found) : s);
        _found[Key(origin)] = found;

        IReadOnlyList<ServiceRoute> added = [];
        if (source.NewServices == NewServices.Add)
        {
            // One by a port-forward keeps a kubectl running, so it is only suggested.
            added = [.. Add(origin, [.. NewOf(origin).Where(s => s.CanImport)]).Select(p => p.Route).OfType<ServiceRoute>()];
        }
        var outcome = new RefreshOutcome(result, Added: added);
        Report(origin, outcome);
        if (!newBefore.SequenceEqual(NewOf(origin).Select(s => s.Id)))
            Reported?.Invoke(this, EventArgs.Empty);
        return outcome;
    }

    private IReadOnlyList<PlannedService> Add(ServiceOrigin origin, IReadOnlyList<DiscoveredService> added)
    {
        if (added.Count == 0)
            return [];
        var source = services.SourceOf(origin);
        var plan = services.Import([.. added.Select(s => new ServiceCandidate(s, origin with { Namespace = s.Namespace, Name = s.Name }))],
            new(source.Environment, source.Names));
        // Seen, so removing one later does not bring it back.
        var imported = plan.Where(p => p.Route is not null).Select(p => p.Candidate.Service).ToList();
        if (imported.Count > 0)
            services.UpdateSource(origin, s => ServiceSources.Learn(s, imported));
        return plan;
    }

    private async Task<(IReadOnlyList<DiscoveredService>? Found, string? Error)> AskAsync(ServiceOrigin origin, CancellationToken cancellationToken)
    {
        var source = CommandSource.FromId(origin.Source);
        if (origin.Kind == ServiceKind.Docker)
        {
            var docker = await discovery.DockerContainersAsync(source, DockerContextOf(origin), cancellationToken);
            return docker.Error is null ? (docker.Containers, null) : (null, docker.Error);
        }

        // Keep the node the routes use, when it is still one of the cluster's; a node kept by
        // its DNS name is asked by its IP and written back by name.
        var node = services.Services.Where(s => !s.PortForward && s.Origin is { } o && ServiceImport.SameSource(o, origin))
            .SelectMany(r => r.Ports).Select(p => p.TargetHost).FirstOrDefault();
        string? nodeName = null;
        if (node is not null && !IPAddress.TryParse(node, out _) && dns?.Destinations().FirstOrDefault(d => d.Name == node) is { } destination)
        {
            nodeName = node;
            node = destination.Address;
        }
        var result = await discovery.KubernetesServicesAsync(source, origin.Context, node, cancellationToken);
        if (result.Error is not null)
            return (null, result.Error);
        return (nodeName is not null && result.Node is { } address ? DiscoveredService.UseName(result.Services, address, nodeName) : result.Services, null);
    }
}
