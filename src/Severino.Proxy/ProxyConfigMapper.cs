using Severino.Core.Configuration;
using Severino.Core.Routes;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Severino.Proxy;

/// <summary>Turns Severino routes, and the HTTP ports of services, into YARP routes and clusters, one cluster per route.</summary>
public static class ProxyConfigMapper
{
    public const string DomainKey = "severino.domain";
    public const string TargetKey = "severino.target";

    /// <summary>On a service's internal routes: the service's id, for the request log.</summary>
    public const string ServiceKey = "severino.service";

    /// <summary>On a route that takes its path out before forwarding: that path.</summary>
    public const string StripKey = "severino.strip";

    /// <summary>On a route with a Host of its own for the target.</summary>
    public const string HostKey = "severino.host";

    /// <summary>
    /// YARP's own limit for a silent connection, out of the way: it would also cut an idle WebSocket
    /// or SSE. How long a target may take to answer is <see cref="ProxyServer.AnswerTimeout"/>.
    /// </summary>
    public static readonly TimeSpan ActivityTimeout = TimeSpan.FromDays(24);

    /// <summary>Enabled routes only; invalid ones and ones that would loop back into the proxy are skipped.</summary>
    public static (IReadOnlyList<RouteConfig> Routes, IReadOnlyList<ClusterConfig> Clusters) Map(IReadOnlyList<RouteEntry> routes, int proxyPort, int? httpsPort = null,
        IReadOnlyList<ServiceRoute>? services = null)
    {
        var yarpRoutes = new List<RouteConfig>();
        var clusters = new List<ClusterConfig>();

        foreach (var route in routes.Where(r => r.Enabled))
        {
            // A folder is served by the proxy itself, not forwarded: no cluster (see ProxyServer.ServeFolderAsync).
            if (RouteRules.FolderOf(route.Target) is not null)
                continue;
            if (!RouteRules.Validate(route, routes, proxyPort, httpsPort).IsValid || !RouteRules.TryParseTarget(route.Target, out var target, out _))
                continue;

            var domain = RouteRules.Normalize(route.Domain)!;
            var id = route.Id.ToString("N");

            // "/api" takes "/api" and everything below it; routing precedence puts the longer,
            // literal path ahead of the domain's catch-all.
            var path = RouteRules.NormalizePath(route.Path) ?? "";
            var stripped = route.StripPath ? path : "";
            var host = RouteRules.NormalizeHostHeader(route.HostHeader);
            var transforms = new List<IReadOnlyDictionary<string, string>>();
            // Off by default YARP sends the destination's Host, which keeps Vite and webpack-dev-server
            // happy; X-Forwarded-Host still carries the original.
            if (route.PreserveHost && host is null)
                transforms.Add(new Dictionary<string, string> { ["RequestHeaderOriginalHost"] = "true" });
            if (stripped.Length > 0)
                transforms.Add(new Dictionary<string, string> { ["PathRemovePrefix"] = stripped });
            transforms.AddRange(ForwardedHeaders(stripped));
            // The route's own headers.
            transforms.AddRange(HeaderTransforms(route.Rules));

            var metadata = new Dictionary<string, string> { [DomainKey] = domain, [TargetKey] = target.ToString() };
            if (stripped.Length > 0)
                metadata[StripKey] = stripped;
            if (host is not null)
                metadata[HostKey] = host;

            yarpRoutes.Add(new RouteConfig
            {
                RouteId = id,
                ClusterId = id,
                Match = new RouteMatch { Hosts = [domain], Path = path + "/{**catch-all}" },
                Metadata = metadata,
                Transforms = transforms.Count > 0 ? transforms : null,
            });

            clusters.Add(new ClusterConfig
            {
                ClusterId = id,
                Destinations = new Dictionary<string, DestinationConfig> { ["target"] = new() { Address = target.ToString(), Host = host } },
                HttpRequest = new ForwarderRequestConfig { ActivityTimeout = ActivityTimeout },
                HttpClient = new HttpClientConfig { DangerousAcceptAnyServerCertificate = route.IgnoreTargetCertErrors },
            });
        }

        foreach (var service in (services ?? []).Where(s => s.Enabled))
        {
            foreach (var port in service.Ports.Where(p => p.Http))
            {
                var id = ServiceRouteId(service, port.Port);
                var target = $"http://{(port.TargetHost.Contains(':') ? $"[{port.TargetHost}]" : port.TargetHost)}:{port.TargetPort}/";
                // Host with its port: the forwarder brought the app's own Host here, so the
                // service's ports tell themselves apart. https://name (443) is the main port's.
                var hosts = service.Names.Select(n => $"{n}:{port.Port}").ToList();
                if (ServiceHttp.ExtraTlsPort(service) is { } tls && ServiceHttp.Main(service) == port)
                    hosts.AddRange(service.Names.Select(n => $"{n}:{tls}"));

                // The app's Host goes on to the destination, as it does through the tunnel.
                var transforms = new List<IReadOnlyDictionary<string, string>> { new Dictionary<string, string> { ["RequestHeaderOriginalHost"] = "true" } };
                transforms.AddRange(ForwardedHeaders(""));
                transforms.AddRange(HeaderTransforms(service.Rules));

                yarpRoutes.Add(new RouteConfig
                {
                    RouteId = id,
                    ClusterId = id,
                    Match = new RouteMatch { Hosts = hosts, Path = "/{**catch-all}" },
                    Metadata = new Dictionary<string, string> { [DomainKey] = service.Names[0], [TargetKey] = target, [ServiceKey] = service.Id.ToString("N") },
                    Transforms = transforms,
                });
                clusters.Add(new ClusterConfig
                {
                    ClusterId = id,
                    Destinations = new Dictionary<string, DestinationConfig> { ["target"] = new() { Address = target } },
                    HttpRequest = new ForwarderRequestConfig { ActivityTimeout = ActivityTimeout },
                });
            }
        }

        return (yarpRoutes, clusters);
    }

    /// <summary>The internal route of one HTTP port of a service.</summary>
    public static string ServiceRouteId(ServiceRoute service, int port) => $"svc-{service.Id:N}-{port}";

    /// <summary>
    /// The X-Forwarded headers, written out so they come before the rules: YARP adds its own last,
    /// over a rule for the same header. An app that builds links reads the path taken out of its
    /// requests from X-Forwarded-Prefix.
    /// </summary>
    private static IEnumerable<IReadOnlyDictionary<string, string>> ForwardedHeaders(string stripped)
    {
        yield return new Dictionary<string, string> { ["X-Forwarded"] = "Set" };
        if (stripped.Length > 0)
            yield return new Dictionary<string, string> { ["RequestHeader"] = "X-Forwarded-Prefix", ["Set"] = stripped };
    }

    /// <summary>The rules' headers as YARP transforms: an empty value takes the header out.</summary>
    private static IEnumerable<IReadOnlyDictionary<string, string>> HeaderTransforms(TrafficRules rules)
    {
        foreach (var header in rules.RequestHeaders)
        {
            yield return header.Value.Length == 0
                ? new Dictionary<string, string> { ["RequestHeaderRemove"] = header.Name.Trim() }
                : new Dictionary<string, string> { ["RequestHeader"] = header.Name.Trim(), ["Set"] = header.Value };
        }
        foreach (var header in rules.ResponseHeaders)
        {
            yield return header.Value.Length == 0
                ? new Dictionary<string, string> { ["ResponseHeaderRemove"] = header.Name.Trim(), ["When"] = "Always" }
                : new Dictionary<string, string> { ["ResponseHeader"] = header.Name.Trim(), ["Set"] = header.Value, ["When"] = "Always" };
        }
    }
}
