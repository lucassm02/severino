using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Transforms;

namespace Severino.Proxy;

/// <summary>
/// Makes an app's answer fit the name the client called: redirects and cookies with the app's own
/// address (see <see cref="PublicAddresses"/>), and no Strict-Transport-Security, which the browser
/// would remember after HTTPS is turned off. What changed stays in the request's details.
/// </summary>
internal sealed class AnswerTransform(PublicAddresses addresses) : ResponseTransform
{
    public override ValueTask ApplyAsync(ResponseTransformContext context)
    {
        var (request, headers) = (context.HttpContext.Request, context.HttpContext.Response.Headers);

        if (headers.Location is [{ } location] && addresses.Location(request, location) is { } there)
        {
            RequestLog.MarkChanged(context.HttpContext, HeaderNames.Location, location);
            headers.Location = there;
        }

        if (headers.SetCookie is { Count: > 0 } cookies)
        {
            var changed = cookies.Select(c => c is null ? null : addresses.Cookie(request, c)).ToArray();
            if (changed.Any(c => c is not null))
            {
                foreach (var (original, _) in cookies.Zip(changed).Where(c => c.Second is not null))
                    RequestLog.MarkChanged(context.HttpContext, HeaderNames.SetCookie, original!);
                headers.SetCookie = new StringValues([.. cookies.Zip(changed, (original, now) => now ?? original)]);
            }
        }

        if (headers.StrictTransportSecurity is { Count: > 0 } hsts)
        {
            RequestLog.MarkChanged(context.HttpContext, HeaderNames.StrictTransportSecurity, hsts.ToString());
            headers.Remove(HeaderNames.StrictTransportSecurity);
        }
        return ValueTask.CompletedTask;
    }
}
