using Microsoft.AspNetCore.Http;
using Severino.Core.Routes;

namespace Severino.Proxy;

/// <summary>
/// Turns what an app says about its own address into the address the client used. Behind the proxy
/// an app on http://localhost:3000 sends redirects and cookies for localhost:3000: the browser would
/// leave the route, or refuse the cookie. Only the app's own address changes; the rest is left alone.
/// </summary>
/// <param name="target">Where the route forwards to, maybe with a path of its own.</param>
/// <param name="host">The Host the target gets when the route has one written by hand, e.g. "api.empresa.com".</param>
/// <param name="stripped">The route's path, when it is taken out before forwarding; empty otherwise.</param>
internal sealed class PublicAddresses(Uri target, string? host, string stripped)
{
    private readonly string _base = target.AbsolutePath.TrimEnd('/');
    private readonly HostString _host = new(host ?? "");

    /// <summary>The Location for the client, or null when it is right as it came.</summary>
    public string? Location(HttpRequest request, string value)
    {
        if (!request.Host.HasValue)
            return null;

        if (value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal))
            return Public(value) is { } path && path != value ? path : null;

        // "//localhost:3000/x" has the scheme of the request it answers.
        var absolute = value.StartsWith("//", StringComparison.Ordinal) ? target.Scheme + ":" + value : value;
        if (!Uri.TryCreate(absolute, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.UserInfo.Length > 0)
            return null;
        // The text and not the parsed URL, which would change the encoding of the rest.
        var start = absolute.IndexOf("://", StringComparison.Ordinal) + 3;
        if (start < 3)
            return null;
        var end = absolute.IndexOfAny(['/', '?', '#'], start);
        var (authority, rest) = end < 0 ? (absolute[start..], "") : (absolute[start..end], absolute[end..]);

        string? result = null;
        var own = IsTarget(uri, authority);
        if (own)
            result = Public(rest.StartsWith('/') ? rest : "/" + rest) is { } path ? $"{request.Scheme}://{request.Host.Value}{path}" : null;
        // The app got the client's Host but does not know about the HTTPS in front of it.
        else if (request.IsHttps && uri.Scheme == Uri.UriSchemeHttp && authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase))
            result = $"https://{authority}{rest}";

        // An app that insists on another scheme would send the client back to where it is, forever.
        return result == Current(request) && (!own || uri.Scheme != target.Scheme) ? null : result;
    }

    /// <summary>
    /// The Set-Cookie for the client, or null when it is right as it came. A Domain that does not
    /// cover the name the client called makes the browser refuse the cookie: without it, the cookie
    /// is that name's. A Path follows the route's, except "/", which pages outside the route may read.
    /// </summary>
    public string? Cookie(HttpRequest request, string value)
    {
        var parts = value.Split(';');
        var kept = new List<string>(parts.Length) { parts[0] };
        var changed = false;
        foreach (var part in parts.Skip(1))
        {
            var equals = part.IndexOf('=');
            var name = (equals < 0 ? part : part[..equals]).Trim();
            var content = equals < 0 ? "" : part[(equals + 1)..].Trim();
            if (name.Equals("Domain", StringComparison.OrdinalIgnoreCase) && content.TrimStart('.') is { Length: > 0 } domain && !Covers(domain, request.Host.Host))
            {
                changed = true;
                continue;
            }
            if (name.Equals("Path", StringComparison.OrdinalIgnoreCase) && content.Length > 1 && content[0] == '/' && Public(content) is { } path && path != content)
            {
                changed = true;
                kept.Add($" {name}={path}");
                continue;
            }
            kept.Add(part);
        }
        return changed ? string.Join(';', kept) : null;
    }

    private static string Current(HttpRequest request) => $"{request.Scheme}://{request.Host.Value}{ForwardAddress.PathAndQuery(request)}";

    private static bool Covers(string domain, string name) =>
        name.Equals(domain, StringComparison.OrdinalIgnoreCase) || name.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    /// <summary>The target by its own address, or by the Host the route gives it.</summary>
    private bool IsTarget(Uri uri, string authority)
    {
        // Behind an address without a port, "https://name" is how an app told about HTTPS calls itself.
        var noPort = target.IsDefaultPort && uri.IsDefaultPort && !authority.EndsWith($":{uri.Port}", StringComparison.Ordinal);
        if (SameMachine(uri) && (uri.Port == target.Port || noPort))
            return true;
        return _host.HasValue && uri.Host.Equals(_host.Host, StringComparison.OrdinalIgnoreCase)
            && (uri.Port == target.Port || (_host.Port is { } port ? uri.Port == port : uri.IsDefaultPort));
    }

    /// <summary>localhost, 127.0.0.1, [::1] and 0.0.0.0, which some dev servers print, are the same place.</summary>
    private bool SameMachine(Uri uri) =>
        uri.IdnHost.Equals(target.IdnHost, StringComparison.OrdinalIgnoreCase) || (target.IsLoopback && (uri.IsLoopback || uri.Host is "0.0.0.0" or "[::]"));

    /// <summary>A path of the target as the client reaches it; null when the route does not lead there.</summary>
    private string? Public(string pathAndRest)
    {
        var end = pathAndRest.IndexOfAny(['?', '#']);
        var (path, rest) = end < 0 ? (pathAndRest, "") : (pathAndRest[..end], pathAndRest[end..]);
        // An app that knows its prefix (X-Forwarded-Prefix, or its own setting) already says it.
        if (stripped.Length > 0 && Under(path, stripped))
            return pathAndRest;
        if (_base.Length > 0)
        {
            if (!Under(path, _base))
                return null;
            path = path[_base.Length..];
        }
        return stripped + (path.Length == 0 ? "/" : path) + rest;
    }

    private static bool Under(string path, string parent) =>
        path.StartsWith(parent, StringComparison.OrdinalIgnoreCase) && (path.Length == parent.Length || path[parent.Length] == '/');
}
