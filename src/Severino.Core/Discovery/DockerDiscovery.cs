using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Resources;

namespace Severino.Core.Discovery;

/// <summary>A <c>docker context</c>: a name for an engine, here or on another machine.</summary>
/// <param name="Host">Where its published ports answer: 127.0.0.1, or the other machine.</param>
public sealed record DockerContext(string Name, bool Current, string Host);

/// <summary>
/// Reads <c>docker inspect</c> (or a pasted <c>docker ps --format json</c>) into service route
/// candidates. Only ports published on the host count: Docker's internal DNS is not used
/// (decided 2026-10-10).
/// </summary>
public static partial class DockerDiscovery
{
    private const string ProjectLabel = "com.docker.compose.project";
    private const string ServiceLabel = "com.docker.compose.service";
    private const string NumberLabel = "com.docker.compose.container-number";
    private const string OneOffLabel = "com.docker.compose.oneoff";

    /// <summary>The container ports web apps usually listen on.</summary>
    private static readonly HashSet<int> WebPorts = [80, 3000, 4200, 5000, 5173, 8000, 8080, 8081, 8888];

    /// <param name="Ports">The published TCP ports; empty when there is none or it is not known yet.</param>
    /// <param name="Unreachable">Why there is no port, when it is not just that none was published.</param>
    private sealed record Container(string Name, IReadOnlyDictionary<string, string> Labels, bool Running, bool Unhealthy, IReadOnlyList<ServicePort> Ports, string? Unreachable = null)
    {
        public string? Project => Labels.GetValueOrDefault(ProjectLabel);
        public string? Service => Labels.GetValueOrDefault(ServiceLabel);
        public int Number => int.TryParse(Labels.GetValueOrDefault(NumberLabel), out var number) ? number : 0;
    }

    /// <summary>One context per line, as <c>docker context ls --format json</c> prints them.</summary>
    public static IReadOnlyList<DockerContext> Contexts(string jsonLines)
    {
        var result = new List<DockerContext>();
        foreach (var line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (String(root, "Name") is { Length: > 0 } name)
                result.Add(new(name, root.TryGetProperty("Current", out var current) && current.ValueKind == JsonValueKind.True, HostOf(String(root, "DockerEndpoint"))));
        }
        return result;
    }

    /// <summary>The machine of an endpoint like ssh://eu@servidor or tcp://10.0.0.5:2376; 127.0.0.1 for a local socket.</summary>
    public static string HostOf(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "ssh" or "tcp" or "http" or "https" && uri.Host.Length > 0 && !uri.IsLoopback
            ? uri.Host.Trim('[', ']')
            : "127.0.0.1";

    /// <summary>One container per line, as <c>docker ps --format json</c> prints them.</summary>
    public static IReadOnlyList<DiscoveredService> Containers(string psJsonLines)
    {
        var result = new List<Container>();
        foreach (var line in psJsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            result.Add(new((String(root, "Names") ?? "").Split(',')[0], Labels(String(root, "Labels") ?? ""),
                Running: String(root, "State") is null or "running", Unhealthy: false, PublishedPorts(String(root, "Ports") ?? "")));
        }
        return Group(result);
    }

    /// <summary>
    /// The array <c>docker inspect</c> prints. Stopped containers come too when they belong to a
    /// Compose project or publish a port.
    /// </summary>
    /// <param name="host">Where the engine's published ports answer, see <see cref="DockerContext"/>.</param>
    public static IReadOnlyList<DiscoveredService> Inspected(string inspectJson, string host = "127.0.0.1")
    {
        using var doc = JsonDocument.Parse(inspectJson);
        var result = new List<Container>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Object(item, "Config", "Labels") is { } labelObject)
                foreach (var label in labelObject.EnumerateObject())
                    labels[label.Name] = label.Value.GetString() ?? "";
            // "docker compose run": a one-off command, not the service.
            if (string.Equals(labels.GetValueOrDefault(OneOffLabel), "True", StringComparison.OrdinalIgnoreCase))
                continue;

            var state = Object(item, "State");
            var status = state is { } s ? String(s, "Status") : null;
            var running = status is "running" or "restarting" or "paused";
            var health = Object(item, "State", "Health") is { } h ? String(h, "Status") : null;
            var bindings = Object(item, "HostConfig", "PortBindings");
            var published = Bindings(running ? Object(item, "NetworkSettings", "Ports") : bindings);
            if (!running && published.Count == 0 && !labels.ContainsKey(ServiceLabel))
                continue;

            string? unreachable = null;
            var ports = new List<ServicePort>();
            foreach (var (port, hostIp, hostPort) in published)
            {
                if (hostPort == 0)
                    unreachable ??= Strings.Docker_PortWhenStarted;
                else if (Address(hostIp, host) is not { } address)
                    unreachable ??= string.Format(Strings.Docker_RemoteLoopback, host);
                else if (ports.All(p => p.Port != port))
                    ports.Add(new() { Port = port, TargetHost = address, TargetPort = hostPort });
            }
            // On the host's own network, what the image exposes answers on the host as it is.
            if (Object(item, "HostConfig") is { } hostConfig && String(hostConfig, "NetworkMode") == "host" && Object(item, "Config", "ExposedPorts") is { } exposed)
                ports.AddRange(exposed.EnumerateObject().Select(p => TcpPort(p.Name)).OfType<int>().Order()
                    .Select(p => new ServicePort { Port = p, TargetHost = host, TargetPort = p }));

            result.Add(new((String(item, "Name") ?? "").TrimStart('/'), labels, running, health == "unhealthy", ports, unreachable));
        }
        return Group(result);
    }

    /// <summary>
    /// "80/tcp": [{ "HostIp": "0.0.0.0", "HostPort": "8080" }]. TCP only, by container port, the
    /// IPv4 binding first. Port 0 stands for one Docker picks when the container starts.
    /// </summary>
    private static List<(int Port, string HostIp, int HostPort)> Bindings(JsonElement? ports)
    {
        var result = new List<(int Port, string HostIp, int HostPort)>();
        if (ports is not { } map)
            return result;
        foreach (var entry in map.EnumerateObject())
        {
            if (TcpPort(entry.Name) is not { } port || entry.Value.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var binding in entry.Value.EnumerateArray())
                result.Add((port, String(binding, "HostIp") ?? "", int.TryParse(String(binding, "HostPort"), out var hostPort) ? hostPort : 0));
        }
        return [.. result.OrderBy(b => b.Port).ThenBy(b => b.HostIp.Contains(':'))];
    }

    private static int? TcpPort(string key) =>
        key.Split('/') is [var number, "tcp"] && int.TryParse(number, out var port) ? port : null;

    /// <summary>
    /// Where a binding answers from here: every address of the engine's machine becomes
    /// <paramref name="host"/>; a given address stays. Null for the loopback of another machine.
    /// </summary>
    private static string? Address(string hostIp, string host)
    {
        if (hostIp.Length == 0 || !IPAddress.TryParse(hostIp, out var ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return host;
        if (!IPAddress.IsLoopback(ip) || host == "127.0.0.1")
            return hostIp;
        return null;
    }

    /// <summary>
    /// One entry for each Compose service, however many containers it has, and one for each other
    /// container. The first replica that is running and publishes a port stands for the service.
    /// </summary>
    private static IReadOnlyList<DiscoveredService> Group(IReadOnlyList<Container> containers) =>
        [.. containers
            .GroupBy(c => c.Service is { } service ? (c.Project ?? "", service) : ("", c.Name))
            .Select(g => Describe(g.OrderByDescending(c => c.Running).ThenByDescending(c => c.Ports.Count > 0).ThenBy(c => c.Number).ThenBy(c => c.Name, StringComparer.Ordinal).ToList()))
            .OrderBy(c => c.Namespace, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal)];

    private static DiscoveredService Describe(IReadOnlyList<Container> replicas)
    {
        var chosen = replicas[0];
        var project = chosen.Service is null ? "" : chosen.Project ?? "";
        var name = chosen.Service ?? chosen.Name;
        var names = new[] { name, project.Length > 0 ? $"{name}.{project}" : null, chosen.Name }
            .Select(n => n is not null && DomainName.TryNormalize(n, out var normalized, out _, allowSingleLabel: true) ? normalized : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var ports = names.Count == 0 ? [] : chosen.Ports;
        var unreachable = names.Count == 0 ? Strings.Docker_BadName
            : ports.Count > 0 ? null
            : chosen.Unreachable ?? Strings.Docker_NoPublishedPort;
        var running = replicas.Count(c => c.Running);
        var note = !chosen.Running ? (ports.Count > 0 ? Strings.Docker_Stopped : null)
            : chosen.Unhealthy ? Strings.Docker_Unhealthy
            : running > 1 && ports.Count > 0 ? string.Format(Strings.Docker_Replicas, running, chosen.Name)
            : null;
        return new(ServiceKind.Docker, project, name, names, ports, null, "Docker", unreachable,
            HttpPorts: [.. ports.Select(p => p.Port).Where(WebPorts.Contains)], Note: note, Stopped: !chosen.Running);
    }

    /// <summary>
    /// The TCP ports published on the host, as "container port → 127.0.0.1:host port". IPv4
    /// and IPv6 bindings of the same port count once; ranges are expanded.
    /// </summary>
    public static IReadOnlyList<ServicePort> PublishedPorts(string ports)
    {
        var result = new List<ServicePort>();
        foreach (Match match in PortMapping().Matches(ports))
        {
            if (!string.Equals(match.Groups["proto"].Value, "tcp", StringComparison.OrdinalIgnoreCase))
                continue;
            var address = Address(match.Groups["ip"].Value.Trim('[', ']'), "127.0.0.1")!;
            var hostStart = int.Parse(match.Groups["host"].Value);
            var containerStart = int.Parse(match.Groups["container"].Value);
            var count = match.Groups["hostEnd"].Success ? int.Parse(match.Groups["hostEnd"].Value) - hostStart + 1 : 1;
            for (var i = 0; i < count; i++)
            {
                var mapping = new ServicePort { Port = containerStart + i, TargetHost = address, TargetPort = hostStart + i };
                if (!result.Any(p => p.Port == mapping.Port))
                    result.Add(mapping);
            }
        }
        return result;
    }

    /// <summary>
    /// docker ps joins labels with commas, and a value may hold commas itself (a Compose file
    /// list): a piece without '=' belongs to the value before it.
    /// </summary>
    private static Dictionary<string, string> Labels(string text)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        string? last = null;
        foreach (var piece in text.Split(','))
        {
            var equals = piece.IndexOf('=');
            if (equals > 0 && !piece[..equals].Contains(' '))
            {
                last = piece[..equals];
                labels[last] = piece[(equals + 1)..];
            }
            else if (last is not null)
                labels[last] += "," + piece;
        }
        return labels;
    }

    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The object at a path, or null when any step of it is missing or null.</summary>
    private static JsonElement? Object(JsonElement root, params ReadOnlySpan<string> path)
    {
        foreach (var name in path)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out root))
                return null;
        }
        return root.ValueKind == JsonValueKind.Object ? root : null;
    }

    // "0.0.0.0:24600->4000/tcp", "[::]:8000-8001->80-81/tcp"; a bare "5432/tcp" is not published.
    [GeneratedRegex(@"(?<ip>\[[^\]]*\]|[\d.]+):(?<host>\d+)(?:-(?<hostEnd>\d+))?->(?<container>\d+)(?:-\d+)?/(?<proto>\w+)")]
    private static partial Regex PortMapping();
}
