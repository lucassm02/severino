using System.Net;
using Severino.App.Resources;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Routes;
using Severino.Core.Wsl;
using Severino.Proxy;

namespace Severino.App.Services;

/// <summary>
/// What the WSL distros get: what Severino can answer at this moment. Services keep their
/// 127.77 address, and web routes use <see cref="RoutesAddress"/>, both on the same ports as on
/// Windows, so a URL is the same on both sides.
/// </summary>
/// <param name="Destinations">Endpoint in the distro ("127.77.0.1:443") → where Severino takes it on Windows.</param>
/// <param name="LeftOut">Names or ports that stay out, each with its reason.</param>
public sealed record WslPlan(WslAgentConfig Config, IReadOnlyDictionary<string, IPEndPoint> Destinations, IReadOnlyList<string> LeftOut)
{
    /// <summary>In the distro, 127.0.0.1 is the distro itself. Services are numbered from .2 on.</summary>
    public const string RoutesAddress = "127.77.0.1";

    /// <param name="effective">With the items of other environments off.</param>
    public static WslPlan For(SeverinoConfig effective, ProxyStatus http, ProxyStatus https, IReadOnlyList<ServicePortStatus> ports)
    {
        var destinations = new SortedDictionary<string, IPEndPoint>(StringComparer.Ordinal);
        var names = new List<WslAgentName>();
        var leftOut = new List<string>();

        var domains = RouteRules.ActiveDomains(effective.Routes);
        foreach (var status in new[] { http, https }.Where(s => domains.Count > 0 && s.State == ProxyState.Running))
            destinations[$"{RoutesAddress}:{status.Port}"] = new(IPAddress.Loopback, status.Port);
        if (domains.Count > 0 && http.State != ProxyState.Running)
            leftOut.Add(string.Format(Strings.Wsl_LeftOutRoutes, http.Detail ?? Strings.Wsl_ProxyStopped));
        foreach (var domain in domains)
        {
            if (DomainName.IsWildcard(domain))
                leftOut.Add(string.Format(Strings.Wsl_LeftOutWildcard, domain));
            else
                names.Add(new(domain, RoutesAddress));
        }

        foreach (var port in ports)
        {
            if (port.TunnelPort is { } entry)
                destinations.TryAdd($"{port.Address}:{port.Port}", new(IPAddress.Parse(port.Address), entry));
            else
                leftOut.Add(string.Format(Strings.Wsl_LeftOutPort, port.Name, port.Port, port.Detail));
        }
        foreach (var service in effective.Services.Where(s => s.Enabled))
            names.AddRange(service.Names.Select(n => new WslAgentName(n, service.Address)));

        var answering = destinations.Keys.Select(e => e[..e.LastIndexOf(':')]).ToHashSet(StringComparer.Ordinal);
        return new(new([.. destinations.Keys], [.. names.Where(n => answering.Contains(n.Address))]), destinations, leftOut);
    }
}
