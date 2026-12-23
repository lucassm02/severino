using Microsoft.AspNetCore.Http;
using Severino.Proxy.Resources;
using Yarp.ReverseProxy.Forwarder;

namespace Severino.Proxy;

/// <summary>Why a request got no answer from its target, as far as the connection tells.</summary>
public enum ForwardFailure
{
    /// <summary>Nothing accepted the connection.</summary>
    Down,

    /// <summary>The port is open, but HTTPS did not go through: the certificate, or no TLS at all.</summary>
    Tls,

    /// <summary>The port is open, but what came back is not an HTTP answer.</summary>
    NotHttp,

    /// <summary>Connected, and no answer in time.</summary>
    TimedOut,
}

internal static class ForwardFailures
{
    public static ForwardFailure Of(HttpContext context, IForwarderErrorFeature error)
    {
        if (error.Error == ForwarderError.RequestTimedOut || AnswerTimeout.Expired(context))
            return ForwardFailure.TimedOut;
        for (var exception = error.Exception; exception is not null; exception = exception.InnerException)
        {
            switch (exception)
            {
                case HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }:
                    return ForwardFailure.Down;
                case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }:
                    return ForwardFailure.Tls;
                case HttpRequestException { HttpRequestError: HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded
                    or HttpRequestError.HttpProtocolError or HttpRequestError.VersionNegotiationError }:
                case IOException:
                    return ForwardFailure.NotHttp;
            }
        }
        return ForwardFailure.Down;
    }

    /// <summary>One sentence for the request log; {0} is the name and {1} the target.</summary>
    public static string Sentence(ForwardFailure failure) => failure switch
    {
        ForwardFailure.Tls => Strings.Error_TlsLead,
        ForwardFailure.NotHttp => Strings.Error_NotHttpLead,
        ForwardFailure.TimedOut => Strings.Error_TimeoutLead,
        _ => Strings.Error_BadGatewayLead,
    };
}
