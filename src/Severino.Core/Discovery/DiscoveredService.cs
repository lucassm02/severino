using Severino.Core.Configuration;

namespace Severino.Core.Discovery;

/// <summary>
/// A Kubernetes service or a Docker container that could become a service route: the names the
/// app would call it by, and where each port really answers.
/// </summary>
/// <param name="Namespace">Kubernetes namespace, or Compose project ("" for a plain container).</param>
/// <param name="Name">Service name, or Compose service (container name without Compose).</param>
/// <param name="Names">Every route name, normalized and shortest first; see <see cref="NamesIn"/>.</param>
/// <param name="Ports">Empty when it cannot be reached from outside; <paramref name="Unreachable"/> says why.</param>
/// <param name="Ready">Kubernetes: whether any pod is ready; null when unknown or for Docker.</param>
/// <param name="Kind">How it is reached, as shown in the list: "NodePort", "LoadBalancer", "Docker"…</param>
/// <param name="ClusterPorts">A Kubernetes service's TCP ports, which a kubectl port-forward can reach.</param>
/// <param name="HttpPorts">The ports that look like HTTP, by what the source says of them; a hint, never applied on its own.</param>
/// <param name="Note">Something to know before importing it, in words for the person.</param>
/// <param name="Stopped">A container that exists but is not running.</param>
public sealed record DiscoveredService(
    ServiceKind Source,
    string Namespace,
    string Name,
    IReadOnlyList<string> Names,
    IReadOnlyList<ServicePort> Ports,
    bool? Ready,
    string Kind,
    string? Unreachable = null,
    IReadOnlyList<int>? ClusterPorts = null,
    IReadOnlyList<int>? HttpPorts = null,
    string? Note = null,
    bool Stopped = false)
{
    /// <summary>"loja/pedidos": what tells it apart inside its source.</summary>
    public string Id => $"{Namespace}/{Name}";

    /// <summary>Reachable as it is: a node port, a load balancer, a published container port.</summary>
    public bool CanImport => Ports.Count > 0;

    /// <summary>Not reachable as it is, but a kubectl port-forward that Severino keeps running reaches it.</summary>
    public bool CanForward => !CanImport && ClusterPorts is { Count: > 0 };

    /// <summary>The names of the chosen forms; all of them when it has none of those.</summary>
    public IReadOnlyList<string> NamesIn(IReadOnlyCollection<NameForm> forms)
    {
        var chosen = Names.Where(n => forms.Contains(FormOf(n))).ToList();
        return chosen.Count > 0 ? chosen : Names;
    }

    private NameForm FormOf(string name) =>
        name.Equals(Name, StringComparison.OrdinalIgnoreCase) ? NameForm.Short
        : name.Equals($"{Name}.{Namespace}", StringComparison.OrdinalIgnoreCase) ? NameForm.Qualified
        : NameForm.Full;

    /// <summary>
    /// The same services with <paramref name="address"/> as destination replaced by <paramref name="name"/>,
    /// a DNS name for the node: the routes then follow the name when its IP changes.
    /// </summary>
    public static IReadOnlyList<DiscoveredService> UseName(IReadOnlyList<DiscoveredService> services, string address, string name) =>
        [.. services.Select(s => s.Ports.Any(p => p.TargetHost == address)
            ? s with { Ports = [.. s.Ports.Select(p => p.TargetHost == address ? p with { TargetHost = name } : p)] }
            : s)];
}
