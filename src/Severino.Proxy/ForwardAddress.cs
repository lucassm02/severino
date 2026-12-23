using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Severino.Proxy;

/// <summary>
/// The path a request is forwarded with: the one the client wrote. ASP.NET decodes the path and
/// YARP encodes it again, which does not give the same text back: RabbitMQ's "/api/queues/%2F/fila"
/// would arrive as "%252F", a vhost that does not exist.
/// </summary>
internal static class ForwardAddress
{
    /// <summary>Path and query as the client sent them; rebuilt from the decoded path when it did not send them alone.</summary>
    public static string PathAndQuery(HttpRequest request) =>
        Raw(request) ?? request.Path.ToUriComponent() + request.QueryString.ToUriComponent();

    /// <summary>
    /// The address below <paramref name="destination"/> with the client's own encoding, without the
    /// first <paramref name="skip"/> segments. "." and ".." are resolved first, as they were to choose
    /// the route: a target must not see a path that another route, maybe with a password, answers for.
    /// Null when the text cannot be used as it came.
    /// </summary>
    public static Uri? Faithful(HttpRequest request, string destination, int skip)
    {
        if (Raw(request) is not { } raw)
            return null;
        var question = raw.IndexOf('?');
        var (path, query) = question < 0 ? (raw, "") : (raw[..question], raw[question..]);
        path = Resolve(path);
        // What is forwarded has to be what the route was chosen by.
        if (PathString.FromUriComponent(path).Value != request.Path.Value)
            return null;

        for (var i = 0; i < skip; i++)
        {
            var slash = path.IndexOf('/', 1);
            path = slash < 0 ? "" : path[slash..];
        }
        return Uri.TryCreate((path.Length > 0 ? destination.TrimEnd('/') : destination) + path + query,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }, out var uri) ? uri : null;
    }

    /// <summary>True when the path has an encoded slash, which some servers read as a plain one.</summary>
    public static bool HasEncodedSlash(PathString path) => path.Value?.Contains("%2F", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The path as a server that decodes %2F would read it.</summary>
    public static string WithPlainSlashes(PathString path) =>
        Resolve("/" + string.Join('/', (path.Value ?? "").Replace("%2F", "/", StringComparison.OrdinalIgnoreCase).Split('/', StringSplitOptions.RemoveEmptyEntries)));

    /// <summary>Null for the forms that are not a path ("*", a whole URL) and for characters a URL cannot carry.</summary>
    private static string? Raw(HttpRequest request) =>
        request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget is { Length: > 0 } raw && raw[0] == '/' && raw.All(c => c is > ' ' and < '\x7f')
            ? raw
            : null;

    /// <summary>Takes "." and ".." out, written plain or as %2E.</summary>
    private static string Resolve(string path)
    {
        var parts = path[1..].Split('/');
        var kept = new List<string>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var name = parts[i].Replace("%2E", ".", StringComparison.OrdinalIgnoreCase);
            if (name is not ("." or ".."))
            {
                kept.Add(parts[i]);
                continue;
            }
            if (name == ".." && kept.Count > 0)
                kept.RemoveAt(kept.Count - 1);
            if (i == parts.Length - 1)
                kept.Add("");
        }
        return "/" + string.Join('/', kept);
    }
}
