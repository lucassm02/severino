using System.Text.Json;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Resources;

namespace Severino.Core.Discovery;

/// <summary>A host name some Ingress of the cluster answers for, like staging.empresa.com.br.</summary>
/// <param name="Ingresses">"namespace/name" of the Ingresses that use the host.</param>
/// <param name="Address">The controller's address, when an Ingress status gives it.</param>
/// <param name="Tls">The Ingress has a certificate for the host: controllers then send HTTP to HTTPS.</param>
/// <param name="Target">Where the controller answers for this host; null when it could not be found.</param>
/// <param name="Answers">False when the target did not answer from here.</param>
public sealed record IngressHost(string Host, IReadOnlyList<string> Ingresses, string? Address, bool Tls = false, string? Target = null, bool Answers = true);

/// <summary>Reads kubectl's JSON into service route candidates.</summary>
public static class KubernetesDiscovery
{
    /// <summary>What the services of the usual Ingress controllers have in their names.</summary>
    private static readonly string[] Controllers = ["ingress", "traefik", "haproxy", "contour", "envoy", "kong"];

    /// <summary>Every host of every Ingress rule, once each, with the Ingresses that use it.</summary>
    public static IReadOnlyList<IngressHost> Ingresses(string ingressesJson)
    {
        using var doc = JsonDocument.Parse(ingressesJson);
        var hosts = new Dictionary<string, (List<string> Ingresses, string? Address, bool Tls)>(StringComparer.Ordinal);
        foreach (var item in Items(doc.RootElement))
        {
            var metadata = item.GetProperty("metadata");
            var id = $"{(metadata.TryGetProperty("namespace", out var ns) ? ns.GetString() : "default")}/{metadata.GetProperty("name").GetString()}";
            var address = FirstLoadBalancerAddress(item);
            if (!item.TryGetProperty("spec", out var spec) || !spec.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
                continue;
            var secured = TlsHosts(spec);
            foreach (var rule in rules.EnumerateArray())
            {
                if (!rule.TryGetProperty("host", out var hostElement) || hostElement.GetString() is not { Length: > 0 } raw)
                    continue;
                var valid = DomainName.IsWildcard(raw) ? DomainName.TryNormalizeWildcard(raw, out var host, out _) : DomainName.TryNormalize(raw, out host, out _);
                if (!valid)
                    continue;
                if (!hosts.TryGetValue(host!, out var entry))
                    entry = ([], null, false);
                if (!entry.Ingresses.Contains(id))
                    entry.Ingresses.Add(id);
                hosts[host!] = (entry.Ingresses, entry.Address ?? address, entry.Tls || secured.Contains(raw));
            }
        }
        return [.. hosts.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => new IngressHost(h.Key, h.Value.Ingresses, h.Value.Address, h.Value.Tls))];
    }

    private static HashSet<string> TlsHosts(JsonElement spec)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!spec.TryGetProperty("tls", out var tls) || tls.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var entry in tls.EnumerateArray())
            if (entry.TryGetProperty("hosts", out var names) && names.ValueKind == JsonValueKind.Array)
                result.UnionWith(names.EnumerateArray().Select(n => n.GetString()).OfType<string>());
        return result;
    }

    /// <summary>
    /// Where the Ingress controller may answer for <paramref name="host"/>, the likeliest first: the
    /// address in the status of its own Ingress, or of another one, then the service of a known
    /// controller (its external IP, load balancer or node port). HTTPS for a host with a
    /// certificate, since the controller would only redirect plain HTTP.
    /// </summary>
    public static IReadOnlyList<ServicePort> IngressTargets(IngressHost host, IReadOnlyList<IngressHost> hosts, IReadOnlyList<DiscoveredService> services)
    {
        var port = host.Tls ? 443 : 80;
        var addresses = new[] { host.Address }.Concat(hosts.Select(h => h.Address)).OfType<string>()
            .Select(a => new ServicePort { Port = port, TargetHost = a, TargetPort = port });
        var controllers = services.Where(s => Controllers.Any(c => s.Name.Contains(c, StringComparison.Ordinal)))
            .OrderByDescending(s => s.Name.Contains("controller", StringComparison.Ordinal))
            .SelectMany(s => s.Ports.Where(p => p.Port == port).Select(p => p with { Http = false }));
        return [.. addresses.Concat(controllers).Distinct()];
    }

    public static string IngressUrl(ServicePort target) =>
        $"{(target.Port == 443 ? "https" : "http")}://{(target.TargetHost.Contains(':') ? $"[{target.TargetHost}]" : target.TargetHost)}:{target.TargetPort}";

    /// <summary>The four names a service answers to inside the cluster, short first.</summary>
    public static IReadOnlyList<string> NameVariants(string name, string @namespace) =>
        [.. new[] { name, $"{name}.{@namespace}", $"{name}.{@namespace}.svc", $"{name}.{@namespace}.svc.cluster.local" }
            .Select(n => DomainName.TryNormalize(n, out var normalized, out _, allowSingleLabel: true) ? normalized : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)];

    /// <summary>Internal IPs of the nodes, in the order kubectl lists them.</summary>
    public static IReadOnlyList<string> NodeAddresses(string nodesJson)
    {
        using var doc = JsonDocument.Parse(nodesJson);
        var result = new List<string>();
        foreach (var node in Items(doc.RootElement))
        {
            if (!node.TryGetProperty("status", out var status) || !status.TryGetProperty("addresses", out var addresses))
                continue;
            foreach (var address in addresses.EnumerateArray())
            {
                if (address.GetProperty("type").GetString() == "InternalIP" && address.GetProperty("address").GetString() is { } ip)
                {
                    result.Add(ip);
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>"namespace/name" of the services with at least one ready endpoint.</summary>
    public static IReadOnlySet<string> ReadyServices(string endpointSlicesJson)
    {
        using var doc = JsonDocument.Parse(endpointSlicesJson);
        var ready = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in Items(doc.RootElement))
        {
            var metadata = slice.GetProperty("metadata");
            if (!metadata.TryGetProperty("labels", out var labels) || !labels.TryGetProperty("kubernetes.io/service-name", out var service))
                continue;
            if (!slice.TryGetProperty("endpoints", out var endpoints) || endpoints.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var endpoint in endpoints.EnumerateArray())
            {
                if (endpoint.TryGetProperty("conditions", out var conditions) && conditions.TryGetProperty("ready", out var isReady) && isReady.ValueKind == JsonValueKind.True)
                {
                    ready.Add($"{metadata.GetProperty("namespace").GetString()}/{service.GetString()}");
                    break;
                }
            }
        }
        return ready;
    }

    /// <summary>The host of the API server URL, like 192.168.203.100 for https://192.168.203.100:6443.</summary>
    public static string? ServerHost(string serverUrl) =>
        Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var uri) ? uri.Host : null;

    /// <summary>
    /// Every service, importable or not. The destination of each TCP port, in order of preference:
    /// a load balancer IP, an external IP (as an ingress controller often has), or the NodePort
    /// on <paramref name="nodeAddress"/>. Only ClusterIP, with neither, needs a port-forward.
    /// </summary>
    public static IReadOnlyList<DiscoveredService> Services(string servicesJson, string? nodeAddress, IReadOnlySet<string>? ready)
    {
        using var doc = JsonDocument.Parse(servicesJson);
        var result = new List<DiscoveredService>();
        foreach (var item in Items(doc.RootElement))
        {
            var metadata = item.GetProperty("metadata");
            var name = metadata.GetProperty("name").GetString() ?? "";
            var @namespace = metadata.TryGetProperty("namespace", out var ns) ? ns.GetString() ?? "default" : "default";
            var spec = item.GetProperty("spec");
            var type = spec.TryGetProperty("type", out var t) ? t.GetString() ?? "ClusterIP" : "ClusterIP";
            var isReady = ready is null ? (bool?)null : ready.Contains($"{@namespace}/{name}");

            var loadBalancer = FirstLoadBalancerAddress(item);
            var external = spec.TryGetProperty("externalIPs", out var ips) && ips.ValueKind == JsonValueKind.Array
                ? ips.EnumerateArray().Select(i => i.GetString()).FirstOrDefault(i => !string.IsNullOrEmpty(i))
                : null;

            var ports = new List<ServicePort>();
            var clusterPorts = new List<int>();
            var httpPorts = new List<int>();
            var kind = type;
            if (spec.TryGetProperty("ports", out var portList) && portList.ValueKind == JsonValueKind.Array)
            {
                foreach (var port in portList.EnumerateArray())
                {
                    var protocol = port.TryGetProperty("protocol", out var p) ? p.GetString() : "TCP";
                    if (!string.Equals(protocol, "TCP", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var number = port.GetProperty("port").GetInt32();
                    clusterPorts.Add(number);
                    if (LooksHttp(port, number))
                        httpPorts.Add(number);
                    if (loadBalancer is not null)
                        ports.Add(new() { Port = number, TargetHost = loadBalancer, TargetPort = number });
                    else if (external is not null)
                    {
                        ports.Add(new() { Port = number, TargetHost = external, TargetPort = number });
                        kind = "externalIPs";
                    }
                    else if (nodeAddress is not null && port.TryGetProperty("nodePort", out var nodePort))
                    {
                        ports.Add(new() { Port = number, TargetHost = nodeAddress, TargetPort = nodePort.GetInt32() });
                        kind = "NodePort"; // also a LoadBalancer still waiting for its address
                    }
                }
            }

            var unreachable = ports.Count > 0 ? null
                : type == "ExternalName" ? Strings.Kube_ExternalName
                : type is "NodePort" or "LoadBalancer" && nodeAddress is null ? Strings.Kube_PickNode
                : Strings.Kube_ClusterIpOnly;
            result.Add(new(ServiceKind.Kubernetes, @namespace, name, NameVariants(name, @namespace), ports, isReady, kind, unreachable,
                type == "ExternalName" ? null : clusterPorts, httpPorts));
        }
        return [.. result.OrderBy(s => s.Namespace, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// By what the port says of itself: its appProtocol, then its name, as service meshes read it
    /// ("http", "http-web"); only a port that says nothing goes by its number. gRPC and HTTP/2
    /// are left out, since they would not go through the proxy as plain HTTP.
    /// </summary>
    private static bool LooksHttp(JsonElement port, int number)
    {
        if (port.TryGetProperty("appProtocol", out var protocol) && protocol.GetString() is { Length: > 0 } app)
            return app.ToLowerInvariant() is "http" or "kubernetes.io/ws";
        if (port.TryGetProperty("name", out var nameElement) && nameElement.GetString() is { Length: > 0 } name)
        {
            if (name is "http" || name.StartsWith("http-", StringComparison.Ordinal))
                return true;
            if (new[] { "http2", "https", "grpc", "tcp", "tls", "h2c" }.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
                return false;
        }
        return number is 80 or 8080;
    }

    private static string? FirstLoadBalancerAddress(JsonElement service)
    {
        if (!service.TryGetProperty("status", out var status) || !status.TryGetProperty("loadBalancer", out var lb)
            || !lb.TryGetProperty("ingress", out var ingress) || ingress.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var entry in ingress.EnumerateArray())
        {
            if (entry.TryGetProperty("ip", out var ip) && ip.GetString() is { Length: > 0 } address)
                return address;
            if (entry.TryGetProperty("hostname", out var host) && host.GetString() is { Length: > 0 } hostname)
                return hostname;
        }
        return null;
    }

    private static IEnumerable<JsonElement> Items(JsonElement root) =>
        root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];
}
