using System.Net;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Resources;

namespace Severino.Core.Routes;

public sealed record RouteErrors(string? Domain, string? Target, string? Path = null, string? Rules = null, string? Access = null, string? Host = null, string? Health = null)
{
    public bool IsValid => Domain is null && Target is null && Path is null && Rules is null && Access is null && Host is null && Health is null;
}

/// <summary>Validation shared by the route form and the proxy.</summary>
public static class RouteRules
{
    /// <summary>
    /// Checks <paramref name="route"/> against the other routes; ignores the one with the same id.
    /// <paramref name="services"/>, <paramref name="dnsNames"/> and <paramref name="external"/> (hosts
    /// lines outside Severino) hold names a web route cannot take. Items of another environment
    /// than the route's do not count; <paramref name="dnsNames"/> comes already filtered.
    /// </summary>
    public static RouteErrors Validate(RouteEntry route, IReadOnlyList<RouteEntry> routes, int proxyPort, int? httpsPort = null, IReadOnlyList<ServiceRoute>? services = null,
        IReadOnlySet<string>? dnsNames = null, IReadOnlySet<string>? external = null)
    {
        string? domainError = null;
        string? pathError = null;
        if (!TryNormalizePath(route.Path, out var path, out var pathReason))
            pathError = pathReason;
        if (!TryNormalize(route.Domain, out var domain, out var reason))
            domainError = reason;
        else if (path is not null && routes.Any(r => r.Id != route.Id && Normalize(r.Domain) == domain && NormalizePath(r.Path) == path
                     && Environments.Clash(r.Environment, route.Environment)))
            domainError = path.Length == 0 ? Strings.Route_DomainTaken : string.Format(Strings.Route_PathTaken, domain + path);
        else if (services?.Any(s => s.Names.Contains(domain) && Environments.Clash(s.Environment, route.Environment)) == true)
            domainError = Strings.Route_IsService;
        else if (dnsNames?.Contains(domain) == true)
            domainError = Strings.Route_IsDns;
        else if (external?.Contains(domain) == true)
            domainError = string.Format(Dns.DnsRules.ExternalClash, Strings.Route_ExternalClash);

        string? targetError = null;
        if (!TryParseTarget(route.Target, out var target, out var targetReason))
            targetError = targetReason;
        else if (IsLoop(target, domain, routes, proxyPort, httpsPort))
            targetError = Strings.Route_Loop;

        return new RouteErrors(domainError, targetError, pathError, ValidateRules(route.Rules), ValidateAccess(route.Access),
            string.IsNullOrWhiteSpace(route.HostHeader) || NormalizeHostHeader(route.HostHeader) is not null ? null : Strings.Route_BadHost,
            NormalizeHealthPath(route.HealthPath) is not null ? null : Strings.Route_BadHealthPath);
    }

    /// <summary>
    /// The path the health check asks the target for, from its root: "health" becomes "/health", and
    /// a query may follow. Empty for none; null when it cannot be one.
    /// </summary>
    public static string? NormalizeHealthPath(string? path)
    {
        var value = (path ?? "").Trim();
        if (value.Length == 0)
            return "";
        if (value.Contains("://", StringComparison.Ordinal) || value.Any(c => c is '#' or '\\' || char.IsWhiteSpace(c) || char.IsControl(c)))
            return null;
        return "/" + value.TrimStart('/');
    }

    /// <summary>The first reason the access cannot be used, or null. Secrets come already hashed.</summary>
    public static string? ValidateAccess(RouteAccess access)
    {
        switch (access.Mode)
        {
            case AccessMode.Login or AccessMode.Basic:
                if (string.IsNullOrWhiteSpace(access.User))
                    return Strings.Access_UserRequired;
                if (access.Mode == AccessMode.Basic && access.User.Contains(':'))
                    return Strings.Access_UserColon;
                return AccessSecrets.IsPasswordHash(access.PasswordHash) ? null : Strings.Access_PasswordRequired;
            case AccessMode.Header:
                var name = access.HeaderName.Trim();
                if (name.Length == 0 || !name.All(IsTokenChar) || FixedHeaders.Contains(name))
                    return string.Format(Strings.Access_BadHeader, name.Length == 0 ? "\"\"" : name);
                return AccessSecrets.IsKeyHash(access.HeaderHash) ? null : Strings.Access_KeyRequired;
            default:
                return null;
        }
    }

    /// <summary>
    /// A Host header written by hand: a name or IP, with a port or not, as it goes on the wire
    /// ("ação.com" becomes punycode). Null when there is none, or it cannot be one.
    /// </summary>
    public static string? NormalizeHostHeader(string? host)
    {
        var value = (host ?? "").Trim();
        if (value.Length == 0 || value.Any(c => c is '/' or '\\' or '?' or '#' or '@' or '%' || char.IsWhiteSpace(c) || char.IsControl(c))
            || !Uri.TryCreate("http://" + value, UriKind.Absolute, out var uri) || uri.HostNameType == UriHostNameType.Unknown || uri.Host.Length == 0)
            return null;
        var name = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        return value.EndsWith($":{uri.Port}", StringComparison.Ordinal) ? $"{name}:{uri.Port}" : name;
    }

    /// <summary>The statuses a simulated failure may answer with.</summary>
    public static readonly IReadOnlyList<int> FailStatuses = [429, 500, 502, 503, 504];

    public const int MaxDelayMs = 30_000;

    /// <summary>The connection's own headers, and Host: the proxy and the route decide those.</summary>
    private static readonly HashSet<string> FixedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "Content-Length", "Upgrade", "TE", "Trailer", "Proxy-Connection",
    };

    /// <summary>Why the rules cannot be used as they are; null when they can.</summary>
    public static string? ValidateRules(TrafficRules rules)
    {
        foreach (var header in rules.RequestHeaders.Concat(rules.ResponseHeaders))
        {
            var name = header.Name.Trim();
            if (name.Length == 0 || !name.All(IsTokenChar))
                return string.Format(Strings.Rules_BadHeader, name);
            if (FixedHeaders.Contains(name))
                return string.Format(Strings.Rules_FixedHeader, name);
            if (header.Value.Any(c => c is '\r' or '\n'))
                return string.Format(Strings.Rules_BadHeaderValue, name);
        }
        if (rules.DelayMs is < 0 or > MaxDelayMs)
            return string.Format(Strings.Rules_BadDelay, MaxDelayMs);
        if (rules.FailPercent is < 0 or > 100)
            return Strings.Rules_BadPercent;
        if (rules.FailPercent > 0 && !FailStatuses.Contains(rules.FailStatus))
            return string.Format(Strings.Rules_BadStatus, string.Join(", ", FailStatuses));
        return null;
    }

    // RFC 9110 token: letters, digits and !#$%&'*+-.^_`|~
    private static bool IsTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

    /// <summary>The folder a route serves, for a target like <c>file:///C:/projetos/site/dist</c>; null for a server.</summary>
    public static string? FolderOf(string? target) =>
        Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc && System.IO.Path.IsPathFullyQualified(uri.LocalPath)
            ? uri.LocalPath
            : null;

    /// <summary>The target for a folder: <c>C:\projetos\site\dist</c> as <c>file:///C:/projetos/site/dist</c>.</summary>
    public static string FolderTarget(string folder) =>
        System.IO.Path.IsPathFullyQualified(folder.Trim()) ? new Uri(System.IO.Path.GetFullPath(folder.Trim())).AbsoluteUri : folder;

    /// <summary>
    /// A server (<c>http://</c> or <c>https://</c>, no query) or a local folder (<c>file:///C:/…</c>).
    /// The folder does not have to exist yet: the route waits for it, like for a server.
    /// </summary>
    public static bool TryParseTarget(string? value, out Uri target, out string? error)
    {
        target = null!;
        if (FolderOf(value) is not null)
        {
            target = new Uri(value!);
            error = null;
            return true;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.HostNameType == UriHostNameType.Unknown || uri.Host.Length == 0)
        {
            error = Strings.Route_TargetRequired;
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            error = Strings.Route_TargetScheme;
            return false;
        }
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
        {
            error = Strings.Route_TargetExtras;
            return false;
        }

        target = uri;
        error = null;
        return true;
    }

    /// <summary>
    /// True when the target would come back into the proxy: one of its ports, and a host that resolves
    /// to it (loopback, *.localhost, or any routed domain, which the hosts file sends to loopback).
    /// </summary>
    public static bool IsLoop(Uri target, string? routeDomain, IReadOnlyList<RouteEntry> routes, int proxyPort, int? httpsPort = null)
    {
        if (target.Port != proxyPort && target.Port != httpsPort)
            return false;

        var host = target.IdnHost.ToLowerInvariant();
        if (IPAddress.TryParse(host, out var ip))
            return IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);

        return host == "localhost"
            || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host == routeDomain
            || routes.Any(r => Normalize(r.Domain) == host);
    }

    /// <summary>The distinct, normalized domains of enabled routes: what the hosts block should hold.</summary>
    public static IReadOnlyList<string> ActiveDomains(IEnumerable<RouteEntry> routes) =>
        [.. routes
            .Where(r => r.Enabled)
            .Select(r => Normalize(r.Domain))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    public static string? Normalize(string domain) =>
        TryNormalize(domain, out var normalized, out _) ? normalized : null;

    /// <summary>A domain, or a wildcard like *.meuapp.sev that covers every name below it.</summary>
    public static bool TryNormalize(string? domain, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? normalized,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error) =>
        DomainName.IsWildcard(domain)
            ? DomainName.TryNormalizeWildcard(domain, out normalized, out error)
            : DomainName.TryNormalize(domain, out normalized, out error);

    /// <summary>
    /// A route's path: empty for the whole domain, else "/api" style, segments of letters, digits
    /// and <c>-._~</c>, no trailing slash. Null when it cannot be one.
    /// </summary>
    public static string? NormalizePath(string? path) => TryNormalizePath(path, out var normalized, out _) ? normalized : null;

    public static bool TryNormalizePath(string? path, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? normalized,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
    {
        normalized = null;
        var value = (path ?? "").Trim().TrimEnd('/');
        if (value.Length == 0)
        {
            normalized = "";
            error = null;
            return true;
        }
        if (!value.StartsWith('/'))
            value = "/" + value;
        var segments = value[1..].Split('/');
        if (segments.Any(s => s.Length == 0 || !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~')))
        {
            error = Strings.Route_BadPath;
            return false;
        }
        normalized = value;
        error = null;
        return true;
    }

    /// <summary>
    /// The routes for a request's host: those of the exact domain first, else those of the most
    /// specific wildcard above it, so api.meuapp.sev beats *.meuapp.sev.
    /// </summary>
    public static IReadOnlyList<RouteEntry> ForHost(IEnumerable<RouteEntry> routes, string host)
    {
        if (Normalize(host) is not { } name)
            return [];
        var enabled = routes.Where(r => r.Enabled).Select(r => (Route: r, Domain: Normalize(r.Domain))).Where(r => r.Domain is not null).ToList();
        var exact = enabled.Where(r => r.Domain == name).Select(r => r.Route).ToList();
        if (exact.Count > 0)
            return exact;
        var wildcard = enabled.Where(r => DomainName.IsWildcard(r.Domain) && DomainName.MatchesWildcard(r.Domain!, name))
            .OrderByDescending(r => r.Domain!.Length)
            .FirstOrDefault().Domain;
        return wildcard is null ? [] : [.. enabled.Where(r => r.Domain == wildcard).Select(r => r.Route)];
    }

    /// <summary>
    /// The route for a request: by host (see <see cref="ForHost"/>), then the longest path that
    /// <paramref name="path"/> starts with, segment by segment. Without a path, the domain's root route.
    /// </summary>
    public static RouteEntry? Find(IEnumerable<RouteEntry> routes, string host, string? path = null)
    {
        var candidates = ForHost(routes, host);
        var requested = path ?? "/";
        return candidates
            .Select(r => (Route: r, Path: NormalizePath(r.Path)))
            .Where(r => r.Path is not null && (r.Path.Length == 0 || requested.Equals(r.Path, StringComparison.OrdinalIgnoreCase)
                || requested.StartsWith(r.Path + "/", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(r => r.Path!.Length)
            .FirstOrDefault().Route;
    }
}
