using Microsoft.AspNetCore.Http;

namespace Severino.Proxy;

/// <summary>
/// How long a target may take to start answering. It counts from the last byte the client sent, so a
/// slow upload is not cut, and ends when the answer's headers arrive: from then on a WebSocket, SSE
/// or a slow download may stay silent for as long as both sides keep the connection.
/// </summary>
internal sealed class AnswerTimeout
{
    private static readonly object Key = new();

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _client;
    private readonly TimeSpan _limit;
    private bool _over;

    private AnswerTimeout(CancellationToken client, TimeSpan limit)
    {
        _client = client;
        _limit = limit;
        _source = CancellationTokenSource.CreateLinkedTokenSource(client);
        _source.CancelAfter(limit);
    }

    public static async Task ApplyAsync(HttpContext context, Func<Task> next, TimeSpan limit)
    {
        // A gRPC stream may only answer when it has something to say, and its deadlines are its own.
        if (IsGrpc(context.Request))
        {
            await next();
            return;
        }

        var (client, body) = (context.RequestAborted, context.Request.Body);
        var timeout = new AnswerTimeout(client, limit);
        context.Items[Key] = timeout;
        context.RequestAborted = timeout._source.Token;
        context.Request.Body = new TapStream(body, 0, timeout.Restart);
        try
        {
            await next();
        }
        finally
        {
            timeout.End();
            context.RequestAborted = client;
            context.Request.Body = body;
            timeout._source.Dispose();
        }
    }

    /// <summary>The target's headers arrived.</summary>
    public static void Answered(HttpContext context) => (context.Items[Key] as AnswerTimeout)?.End();

    /// <summary>The target took too long, and it was not the client who gave up.</summary>
    public static bool Expired(HttpContext context) => context.Items[Key] is AnswerTimeout { TimedOut: true };

    public static bool IsGrpc(HttpRequest request) =>
        request.ContentType is { } type && type.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase)
        && !type.StartsWith("application/grpc-web", StringComparison.OrdinalIgnoreCase);

    private bool TimedOut { get; set; }

    private void Restart()
    {
        lock (_gate)
        {
            if (!_over)
                _source.CancelAfter(_limit);
        }
    }

    private void End()
    {
        lock (_gate)
        {
            if (_over)
                return;
            _over = true;
            TimedOut = _source.IsCancellationRequested && !_client.IsCancellationRequested;
            _source.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }
}
