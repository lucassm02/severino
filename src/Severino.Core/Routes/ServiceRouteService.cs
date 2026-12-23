using Severino.Core.Configuration;
using Severino.Core.Discovery;

namespace Severino.Core.Routes;

/// <summary>Create, import, refresh and remove service routes; every change goes through <see cref="ConfigService"/>.</summary>
public sealed class ServiceRouteService(ConfigService config, Dns.ExternalHosts? external = null)
{
    public IReadOnlyList<ServiceRoute> Services => config.Current.Services;

    /// <summary>The environments in use, as suggestions for the editors.</summary>
    public IReadOnlyList<string> EnvironmentNames => Environments.List(config.Current);

    /// <summary>Names an import must leave alone: DNS entries and hosts lines outside Severino.</summary>
    private IEnumerable<string> OtherNames(SeverinoConfig c, string environment) =>
        Dns.DnsRules.Names(c.DnsEntries, environment).Concat(external?.Names ?? Enumerable.Empty<string>());

    /// <summary>The cluster or engine of <paramref name="origin"/>, with the choices kept for it.</summary>
    public ServiceSource SourceOf(ServiceOrigin origin) => ServiceSources.For(config.Current, origin);

    /// <summary>Changes what is kept for a source, saving it when it was not yet.</summary>
    public void UpdateSource(ServiceOrigin origin, Func<ServiceSource, ServiceSource> change) =>
        config.Update(c =>
        {
            var before = ServiceSources.For(c, origin);
            var after = change(before);
            return after == before && c.Sources.Contains(before) ? c : ServiceSources.Put(c, after);
        });

    /// <summary>What <paramref name="found"/> has of new, to suggest (see <see cref="ServiceSources.NewIn"/>).</summary>
    public IReadOnlyList<DiscoveredService> NewIn(ServiceOrigin origin, IReadOnlyList<DiscoveredService> found) =>
        ServiceSources.NewIn(config.Current, origin, found);

    public IReadOnlyList<PlannedService> Plan(IReadOnlyList<ServiceCandidate> candidates, ImportChoices? choices = null) =>
        ServiceImport.Plan(candidates, Services, config.Current.Routes, OtherNames(config.Current, choices?.Environment ?? ""), choices);

    /// <summary>Saves the plan's routes in one change, planned again against the config as it is now.</summary>
    public IReadOnlyList<PlannedService> Import(IReadOnlyList<ServiceCandidate> candidates, ImportChoices? choices = null)
    {
        IReadOnlyList<PlannedService> plan = [];
        config.Update(c =>
        {
            plan = ServiceImport.Plan(candidates, c.Services, c.Routes, OtherNames(c, choices?.Environment ?? ""), choices);
            if (plan.All(p => p.Route is null))
                return c;
            var services = c.Services.ToList();
            foreach (var planned in plan.Where(p => p.Route is not null))
            {
                var index = services.FindIndex(s => s.Id == planned.Route!.Id);
                if (index >= 0)
                    services[index] = planned.Route!;
                else
                    services.Add(planned.Route!);
            }
            return c with { Services = services };
        });
        return plan;
    }

    public (ServiceRoute? Normalized, string? Error) Validate(ServiceRoute route) =>
        ServiceRules.Validate(route, Services, config.Current.Routes, Dns.DnsRules.Names(config.Current.DnsEntries, route.Environment), external?.Names);

    /// <summary>Adds the route, or replaces the one with the same id.</summary>
    /// <exception cref="ArgumentException">The route does not pass <see cref="Validate"/>.</exception>
    public ServiceRoute Save(ServiceRoute route)
    {
        var (saved, error) = Validate(route);
        if (saved is null)
            throw new ArgumentException(error, nameof(route));
        Replace([saved]);
        return saved;
    }

    /// <summary>Applies <see cref="ServiceImport.Refresh"/> for the routes from <paramref name="source"/>.</summary>
    public RefreshResult Refresh(ServiceOrigin source, IReadOnlyList<DiscoveredService> found)
    {
        var result = ServiceImport.Refresh(Services, source, found);
        Replace(result.Updated);
        return result;
    }

    public void SetEnabled(Guid id, bool enabled)
    {
        if (Services.FirstOrDefault(s => s.Id == id) is { } route && route.Enabled != enabled)
            Replace([route with { Enabled = enabled }]);
    }

    /// <summary>Removes the routes and returns them, for <see cref="Restore"/>.</summary>
    public IReadOnlyList<ServiceRoute> Remove(IReadOnlyCollection<Guid> ids)
    {
        IReadOnlyList<ServiceRoute> removed = [];
        config.Update(c =>
        {
            removed = [.. c.Services.Where(s => ids.Contains(s.Id))];
            return removed.Count == 0 ? c : c with { Services = [.. c.Services.Where(s => !ids.Contains(s.Id))] };
        });
        return removed;
    }

    /// <summary>
    /// Puts removed routes back, except those whose names were taken meanwhile. One whose address
    /// went to another route gets a new one.
    /// </summary>
    public int Restore(IReadOnlyList<ServiceRoute> removed)
    {
        var restored = 0;
        config.Update(c =>
        {
            var services = c.Services.ToList();
            foreach (var original in removed)
            {
                var route = services.Any(s => s.Address == original.Address)
                    ? original with { Address = ServiceRules.NextAddress(services) }
                    : original;
                if (services.Any(s => s.Id == route.Id) || ServiceRules.Validate(route, services, c.Routes, Dns.DnsRules.Names(c.DnsEntries, route.Environment), external?.Names).Error is not null)
                    continue;
                services.Add(route);
                restored++;
            }
            return c with { Services = services };
        });
        return restored;
    }

    private void Replace(IReadOnlyList<ServiceRoute> routes)
    {
        if (routes.Count == 0)
            return;
        config.Update(c =>
        {
            var services = c.Services.ToList();
            foreach (var route in routes)
            {
                var index = services.FindIndex(s => s.Id == route.Id);
                if (index >= 0)
                    services[index] = route;
                else
                    services.Add(route);
            }
            return c with { Services = services };
        });
    }
}
