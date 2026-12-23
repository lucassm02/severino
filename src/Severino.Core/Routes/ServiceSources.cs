using Severino.Core.Configuration;
using Severino.Core.Discovery;

namespace Severino.Core.Routes;

/// <summary>
/// The clusters and Docker engines services came from (see <see cref="ServiceSource"/>): the
/// choices kept for each one, and which of its services are new there.
/// </summary>
public static class ServiceSources
{
    public static bool IsFor(ServiceSource source, ServiceOrigin origin) =>
        source.Kind == origin.Kind && source.Place == origin.Source && source.Context == origin.Context;

    /// <summary>
    /// The source of <paramref name="origin"/> as it was saved. One imported from before sources
    /// existed gets the defaults, in the environment all its services share.
    /// </summary>
    public static ServiceSource For(SeverinoConfig config, ServiceOrigin origin)
    {
        if (config.Sources.FirstOrDefault(s => IsFor(s, origin)) is { } saved)
            return saved;
        var environments = Imported(config, origin).Select(s => s.Environment.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new()
        {
            Kind = origin.Kind,
            Place = origin.Source,
            Context = origin.Context,
            Environment = environments is [var only] ? only : "",
        };
    }

    /// <summary>The config with <paramref name="source"/> saved, in place of the one for the same cluster or engine.</summary>
    public static SeverinoConfig Put(SeverinoConfig config, ServiceSource source)
    {
        var sources = config.Sources.ToList();
        var index = sources.FindIndex(s => s.Kind == source.Kind && s.Place == source.Place && s.Context == source.Context);
        if (index >= 0)
            sources[index] = source;
        else
            sources.Add(source);
        return config with { Sources = sources };
    }

    /// <summary><paramref name="source"/> with these services seen, so none of them is new any more.</summary>
    public static ServiceSource Learn(ServiceSource source, IEnumerable<DiscoveredService> seen) =>
        source with { Known = [.. (source.Known ?? []).Union(seen.Select(s => s.Id), StringComparer.Ordinal).Order(StringComparer.Ordinal)] };

    /// <summary>
    /// The services to suggest: seen for the first time, reachable, and in a namespace, or Compose
    /// project, that some imported service came from. A container of no project never is one: it is
    /// often just a test.
    /// </summary>
    public static IReadOnlyList<DiscoveredService> NewIn(SeverinoConfig config, ServiceOrigin origin, IReadOnlyList<DiscoveredService> found)
    {
        var source = For(config, origin);
        if (source.Known is null || source.NewServices == NewServices.Ignore)
            return [];
        var imported = Imported(config, origin).Select(s => s.Origin!).ToList();
        var followed = imported.Select(o => o.Namespace).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        var known = source.Known.Concat(imported.Select(o => $"{o.Namespace}/{o.Name}")).ToHashSet(StringComparer.Ordinal);
        return [.. found.Where(f => followed.Contains(f.Namespace) && !known.Contains(f.Id) && !f.Stopped && (f.CanImport || f.CanForward))];
    }

    private static IEnumerable<ServiceRoute> Imported(SeverinoConfig config, ServiceOrigin origin) =>
        config.Services.Where(s => s.Origin is { } o && ServiceImport.SameSource(o, origin));
}
