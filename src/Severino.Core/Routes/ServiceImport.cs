using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Resources;

namespace Severino.Core.Routes;

/// <summary>A discovered service picked for import, with where it came from.</summary>
public sealed record ServiceCandidate(DiscoveredService Service, ServiceOrigin Origin);

/// <param name="Route">What will be saved; null when <paramref name="Error"/> says why not.</param>
/// <param name="Replaces">The route already imported from the same origin, which gets the new ports and keeps its names.</param>
/// <param name="DroppedNames">Names left out because another route, or an earlier candidate, has them.</param>
public sealed record PlannedService(ServiceCandidate Candidate, ServiceRoute? Route, ServiceRoute? Replaces, IReadOnlyList<string> DroppedNames, string? Error)
{
    /// <summary>"redis já está em outra rota" style note for the list; null when nothing to say.</summary>
    public string? Warning => Error ?? (DroppedNames.Count == 0 ? null
        : DroppedNames.Count == 1 ? string.Format(Strings.Import_NameDropped, DroppedNames[0])
        : string.Format(Strings.Import_NamesDropped, string.Join(", ", DroppedNames)));
}

/// <param name="Missing">Routes whose service is gone, or cannot be reached any more.</param>
/// <param name="Stopped">Routes whose container is there, but not running.</param>
public sealed record RefreshResult(IReadOnlyList<ServiceRoute> Updated, IReadOnlyList<ServiceRoute> Missing, IReadOnlyList<ServiceRoute> Stopped);

/// <summary>How new services come in.</summary>
/// <param name="Environment">Where they go; empty for always on.</param>
/// <param name="Names">Which forms of their names they get; null for all.</param>
/// <param name="MarkHttp">Marks the ports that look like HTTP, which then go through the proxy.</param>
public sealed record ImportChoices(string Environment = "", IReadOnlyList<NameForm>? Names = null, bool MarkHttp = false);

/// <summary>Turns discovered services into service routes, without clashing with what exists.</summary>
public static class ServiceImport
{
    /// <summary>Origins that "Atualizar" can ask again: same tool, same place, same context.</summary>
    public static bool SameSource(ServiceOrigin a, ServiceOrigin b) =>
        a.Kind == b.Kind && a.Source == b.Source && a.Context == b.Context;

    /// <summary>The same service of the same source.</summary>
    public static bool SameService(ServiceOrigin a, ServiceOrigin b) =>
        SameSource(a, b) && a.Namespace == b.Namespace && a.Name == b.Name;

    /// <summary>
    /// What importing <paramref name="candidates"/> would do, in order. A service imported before
    /// from the same origin is updated in place. A new one takes the next address and the names
    /// nobody has yet, so two namespaces with a <c>redis</c> each still both import: the second
    /// keeps <c>redis.ns</c> and the longer names. Names of DNS entries and of hosts lines outside
    /// Severino (<paramref name="otherNames"/>) are taken too. New services go into
    /// the environment of <paramref name="choices"/>, and only names of that one, or of none, are taken.
    /// </summary>
    public static IReadOnlyList<PlannedService> Plan(IReadOnlyList<ServiceCandidate> candidates, IReadOnlyList<ServiceRoute> services, IReadOnlyList<RouteEntry> webRoutes,
        IEnumerable<string>? otherNames = null, ImportChoices? choices = null)
    {
        choices ??= new();
        var environment = choices.Environment;
        var taken = services.Where(s => Environments.Clash(s.Environment, environment)).SelectMany(s => s.Names)
            .Concat(webRoutes.Where(r => Environments.Clash(r.Environment, environment)).Select(r => RouteRules.Normalize(r.Domain)).OfType<string>())
            .Concat(otherNames ?? [])
            .ToHashSet(StringComparer.Ordinal);
        var addresses = services.ToList();
        var plan = new List<PlannedService>();

        foreach (var candidate in candidates)
        {
            var service = candidate.Service;
            if (!service.CanImport && !service.CanForward)
            {
                plan.Add(new(candidate, null, null, [], service.Unreachable ?? Strings.Import_NoOutsideAccess));
                continue;
            }

            // The one of this environment first; another environment may have a copy of its own.
            if (services.Where(s => s.Origin is { } o && SameService(o, candidate.Origin) && Environments.Clash(s.Environment, environment))
                    .OrderByDescending(s => Environments.Same(s.Environment, environment)).FirstOrDefault() is { } existing)
            {
                var moved = Reach(existing, service, addresses) with { Origin = candidate.Origin };
                addresses.Add(moved); // its local ports, if it got any, are taken now
                plan.Add(new(candidate, moved, existing, [], null));
                continue;
            }

            var wanted = choices.Names is { } forms ? service.NamesIn(forms) : service.Names;
            var names = wanted.Where(n => !taken.Contains(n)).ToList();
            var dropped = wanted.Where(taken.Contains).ToList();
            if (names.Count == 0)
            {
                plan.Add(new(candidate, null, null, dropped, Strings.Import_AllNamesTaken));
                continue;
            }

            var route = new ServiceRoute
            {
                Names = names,
                Address = ServiceRules.NextAddress(addresses),
                Ports = MarkHttp(service.CanImport ? service.Ports : ForwardPorts(service, addresses, []), choices.MarkHttp ? service.HttpPorts : null),
                Origin = candidate.Origin,
                PortForward = !service.CanImport,
                Environment = environment.Trim(),
            };
            addresses.Add(route);
            taken.UnionWith(names);
            plan.Add(new(candidate, route, null, dropped, null));
        }
        return plan;
    }

    private static IReadOnlyList<ServicePort> MarkHttp(IReadOnlyList<ServicePort> ports, IReadOnlyList<int>? http) =>
        http is null ? ports : [.. ports.Select(p => http.Contains(p.Port) ? p with { Http = true } : p)];

    /// <summary>
    /// Each port goes through a kubectl port-forward on a local port of its own. Those already in
    /// <paramref name="forwarded"/> keep theirs.
    /// </summary>
    private static IReadOnlyList<ServicePort> ForwardPorts(DiscoveredService service, IEnumerable<ServiceRoute> all, IReadOnlyList<ServicePort> forwarded)
    {
        var free = new Queue<int>(ServiceRules.NextForwardPorts(all, service.ClusterPorts!.Count));
        return [.. service.ClusterPorts.Select(port => forwarded.FirstOrDefault(p => p.Port == port)
            ?? new ServicePort { Port = port, TargetHost = "127.0.0.1", TargetPort = free.Dequeue() })];
    }

    /// <summary>
    /// <paramref name="existing"/> with the ports that reach the service as it is now: straight to
    /// them, or through a port-forward once it is ClusterIP only. One forwarded already keeps its
    /// local ports. Never a route without ports.
    /// </summary>
    private static ServiceRoute Reach(ServiceRoute existing, DiscoveredService service, IEnumerable<ServiceRoute> all) =>
        service.CanImport ? existing with { Ports = ServiceHttp.KeepHttp(service.Ports, existing.Ports), PortForward = false }
        : existing with { Ports = ServiceHttp.KeepHttp(ForwardPorts(service, all, existing.PortForward ? existing.Ports : []), existing.Ports), PortForward = true };

    /// <summary>
    /// New ports for the routes that came from <paramref name="source"/>, matched by namespace and
    /// name. Names stay as the person left them. Routes whose service is gone or stopped are
    /// reported, not removed. One by a port-forward stays so, even with a node port to go to: the
    /// import tested that port, and this does not.
    /// </summary>
    public static RefreshResult Refresh(IReadOnlyList<ServiceRoute> services, ServiceOrigin source, IReadOnlyList<DiscoveredService> found)
    {
        var updated = new List<ServiceRoute>();
        var missing = new List<ServiceRoute>();
        var stopped = new List<ServiceRoute>();
        var all = services.ToList();
        foreach (var route in services.Where(s => s.Origin is { } o && SameSource(o, source)))
        {
            var match = found.FirstOrDefault(f => f.Namespace == route.Origin!.Namespace && f.Name == route.Origin.Name);
            if (match is { Stopped: true })
                stopped.Add(route);
            else if (match is null || !match.CanImport && !match.CanForward)
                missing.Add(route);
            else if (Reach(route, route.PortForward ? Forwarded(match) : match, all) is var moved
                && (moved.PortForward != route.PortForward || !moved.Ports.SequenceEqual(route.Ports)))
            {
                updated.Add(moved);
                all.Add(moved);
            }
        }
        return new(updated, missing, stopped);
    }

    /// <summary>The service as a port-forward sees it, whatever other way there is to reach it.</summary>
    private static DiscoveredService Forwarded(DiscoveredService service) =>
        service.ClusterPorts is { Count: > 0 } ? service with { Ports = [] } : service;
}
