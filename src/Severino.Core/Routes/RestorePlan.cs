using Severino.Core.Configuration;

namespace Severino.Core.Routes;

/// <summary>Going back to a copy of the config: what it does to each route, service and DNS entry of now.</summary>
/// <param name="Items">Only what changes. Added comes back, Removed leaves, Changed goes back to how it was.</param>
public sealed record RestorePlan(DateTimeOffset Time, SeverinoConfig Copy, IReadOnlyList<ProjectItem> Items)
{
    /// <summary>
    /// The copies worth going back to, newest first: those that differ from now, and one of each run
    /// of equal ones (the newest), since a change of theme also leaves a copy.
    /// </summary>
    public static IReadOnlyList<RestorePlan> For(SeverinoConfig now, IEnumerable<ConfigBackup> backups)
    {
        var plans = new List<RestorePlan>();
        var last = now;
        foreach (var backup in backups)
        {
            if (Changes(last, backup.Config).Count == 0)
                continue;
            last = backup.Config;
            var items = Changes(now, backup.Config);
            if (items.Count > 0)
                plans.Add(new(backup.Time, backup.Config, items));
        }
        return plans;
    }

    /// <summary>
    /// <paramref name="current"/> with the names of the copy: routes, services, DNS entries, sources,
    /// projects and the active environment. Ports, theme, WSL and the other settings stay.
    /// </summary>
    public SeverinoConfig Apply(SeverinoConfig current) => current with
    {
        Routes = Copy.Routes,
        Services = Copy.Services,
        DnsEntries = Copy.DnsEntries,
        Sources = Copy.Sources,
        Settings = current.Settings with { ActiveEnvironment = Copy.Settings.ActiveEnvironment },
        State = current.State with { Projects = Copy.State.Projects },
    };

    private static List<ProjectItem> Changes(SeverinoConfig from, SeverinoConfig to) =>
        [.. ProjectFiles.Compare(from, to).Where(i => i.Change != ProjectChange.Unchanged)];
}
