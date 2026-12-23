using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Severino.App.ViewModels;
using Severino.Core.Configuration;
using Severino.Core.Routes;
using Severino.Proxy;

namespace Severino.Tests.Proxy;

/// <summary>What reaches the target is what the client sent, and what goes wrong on the way is told apart.</summary>
public sealed class ForwardingTests : IAsyncLifetime
{
    private static readonly string Hash = AccessSecrets.HashPassword("segredo");

    private readonly RequestLog _log = new();
    private readonly int _port = TestBackend.FreePort();
    private WebApplication _backend = null!;
    private int _backendPort;
    private ProxyServer _proxy = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        _backend = builder.Build();
        _backend.UseWebSockets();
        _backend.Map("/silent", (HttpContext c) => Task.Delay(Timeout.Infinite, c.RequestAborted).ContinueWith(_ => { }, TaskScheduler.Default));
        _backend.Map("/upload", async (HttpContext c) =>
        {
            using var body = new MemoryStream();
            await c.Request.Body.CopyToAsync(body);
            return body.Length.ToString();
        });
        _backend.Map("/sse", async (HttpContext c) =>
        {
            c.Response.ContentType = "text/event-stream";
            await c.Response.Body.FlushAsync();
            await Task.Delay(1200);
            await c.Response.WriteAsync("data: tarde\n\n");
        });
        _backend.Map("/ws", async (HttpContext c) =>
        {
            using var ws = await c.WebSockets.AcceptWebSocketAsync();
            await Task.Delay(1200);
            await ws.SendAsync("tarde"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        });
        // An app with its own Basic Auth, and a cookie of its own.
        _backend.Map("/basic", (HttpContext c) =>
        {
            c.Response.Cookies.Append("app", "1");
            c.Response.StatusCode = c.Request.Headers.Authorization == Basic("guest", "guest").ToString() ? 200 : 401;
        });
        // The path exactly as it came, whatever it is.
        _backend.MapFallback("{**all}", (HttpContext c) => c.Features.Get<IHttpRequestFeature>()!.RawTarget);
        await _backend.StartAsync();
        _backendPort = TestBackend.PortOf(_backend);

        _proxy = new ProxyServer(NullLoggerFactory.Instance, null, _log) { AnswerTimeout = TimeSpan.FromMilliseconds(500) };
        _client = Client();
        await _proxy.StartAsync(_port, [Route()]);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _proxy.DisposeAsync();
        await _backend.DisposeAsync();
    }

    private static AuthenticationHeaderValue Basic(string user, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

    private RouteEntry Route(string path = "", bool strip = false, RouteAccess? access = null, string? target = null) => new()
    {
        Domain = "meuapp.sev", Path = path, StripPath = strip, Target = target ?? $"http://127.0.0.1:{_backendPort}", Access = access ?? new(),
    };

    private SocketsHttpHandler Handler(CookieContainer? cookies = null) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = cookies is not null,
        CookieContainer = cookies ?? new(),
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, _port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        },
    };

    private HttpClient Client(CookieContainer? cookies = null) => new(Handler(cookies));

    /// <summary>The path goes out as written: no client-side cleaning.</summary>
    private static Uri Exact(string path) =>
        new("http://meuapp.sev" + path, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });

    [Theory]
    [InlineData("/api/queues/%2F/fila")]
    [InlineData("/api/queues/%2f/fila?x=%2F")]
    [InlineData("/bucket/a%2Bb%3Ac?assinatura=a%2Bb+c%20d")]
    [InlineData("/a%252Fb")]
    [InlineData("/%41%7Eb//c/")]
    [InlineData("/a%C3%A7%C3%A3o/x;v=1@y")]
    [InlineData("/")]
    public async Task The_path_arrives_as_it_was_written(string path) =>
        Assert.Equal(path, await _client.GetStringAsync(Exact(path)));

    [Theory]
    [InlineData("/fila/api/queues/%2F/x?y=%2F", "/api/queues/%2F/x?y=%2F")]
    [InlineData("/%66ila/a%2Bb", "/a%2Bb")]
    [InlineData("/fila?a=1", "/?a=1")]
    [InlineData("/fila/", "/")]
    public async Task A_route_that_takes_its_path_out_keeps_the_rest(string path, string expected)
    {
        _proxy.UpdateRoutes([Route("/fila", strip: true)]);

        Assert.Equal(expected, await _client.GetStringAsync(Exact(path)));
    }

    [Fact]
    public async Task A_target_with_a_path_goes_before_the_requests()
    {
        _proxy.UpdateRoutes([Route(target: $"http://127.0.0.1:{_backendPort}/base/")]);

        Assert.Equal("/base/api/%2F/x", await _client.GetStringAsync(Exact("/api/%2F/x")));
    }

    [Theory]
    [InlineData("/x/../admin/users")]
    [InlineData("/x/%2e%2E/admin/users")]
    [InlineData("/%61dmin/users")]
    public async Task Another_way_to_write_a_protected_path_still_asks_for_the_password(string path)
    {
        _proxy.UpdateRoutes([Route(), Route("/admin", access: new RouteAccess { Mode = AccessMode.Basic, User = "ana", PasswordHash = Hash })]);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync(Exact(path))).StatusCode);
    }

    [Theory]
    [InlineData("/admin%2Fusers", "/admin%252Fusers")]
    [InlineData("/x%2F..%2Fadmin", "/x%252F..%252Fadmin")]
    [InlineData("/%2Fadmin", "/%252Fadmin")]
    [InlineData("/x%2Fy", "/x%2Fy")]
    [InlineData("/x/./y/../z", "/x/z")]
    public async Task An_encoded_slash_never_reaches_into_another_route(string path, string expected)
    {
        _proxy.UpdateRoutes([Route(), Route("/admin", access: new RouteAccess { Mode = AccessMode.Basic, User = "ana", PasswordHash = Hash })]);

        Assert.Equal(expected, await _client.GetStringAsync(Exact(path)));
    }

    [Fact]
    public async Task The_log_shows_the_path_asked_for_and_the_address_that_went_out()
    {
        _proxy.UpdateRoutes([Route("/fila", strip: true)]);
        await _client.GetStringAsync(Exact("/fila/a%2Bb/%2F"));

        var entry = await LastAsync();
        Assert.Equal("/fila/a%2Bb/%2F", entry.PathAndQuery);
        Assert.Equal($"http://127.0.0.1:{_backendPort}/a%2Bb/%2F", entry.Details!.Sent);
        Assert.Null(entry.Details.Problem);
        Assert.Contains(new RequestDetailsViewModel(new RequestItemViewModel(entry), null, false).General, l => l.Value == entry.Details.Sent);

        Assert.Equal(200, await RequestExport.ReplayAsync(entry, _port, null));
        Assert.Equal(entry.Details.Sent, (await LastAsync(after: entry.Sequence)).Details!.Sent);
    }

    [Fact]
    public async Task A_target_that_does_not_answer_gets_504_and_the_log_says_why()
    {
        using var response = await _client.GetAsync(Exact("/silent"));

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        var entry = await LastAsync();
        Assert.True(entry.FromProxy);
        Assert.Contains($"127.0.0.1:{_backendPort}", entry.Details!.Problem);
    }

    [Fact]
    public async Task An_upload_slower_than_the_limit_is_not_cut()
    {
        using var content = new SlowContent(pieces: 8, TimeSpan.FromMilliseconds(150));

        using var response = await _client.PostAsync(Exact("/upload"), content);

        Assert.Equal("8", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_open_event_stream_may_stay_silent_past_the_limit() =>
        Assert.Equal("data: tarde\n\n", await _client.GetStringAsync(Exact("/sse")));

    [Fact]
    public async Task An_open_websocket_may_stay_silent_past_the_limit()
    {
        using var socket = new ClientWebSocket();
        using var invoker = new HttpMessageInvoker(Handler());
        await socket.ConnectAsync(new Uri("ws://meuapp.sev/ws"), invoker, CancellationToken.None);

        var buffer = new byte[16];
        var received = await socket.ReceiveAsync(buffer, CancellationToken.None);

        Assert.Equal("tarde", Encoding.UTF8.GetString(buffer, 0, received.Count));
    }

    [Fact]
    public async Task After_the_routes_basic_auth_the_app_can_use_its_own()
    {
        _proxy.UpdateRoutes([Route(access: new RouteAccess { Mode = AccessMode.Basic, User = "ana", PasswordHash = Hash })]);
        var cookies = new CookieContainer();
        using var browser = Client(cookies);

        // The app's password alone does not get past the door.
        Assert.Contains("meuapp.sev", (await SendAsync(browser, "/basic", Basic("guest", "guest"))).Headers.WwwAuthenticate.ToString());

        // The route's does, and the app then asks for its own; its cookie comes along with the session.
        using var first = await SendAsync(browser, "/basic", Basic("ana", "segredo"));
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Empty(first.Headers.WwwAuthenticate);
        Assert.Equal(2, cookies.GetCookies(new Uri("http://meuapp.sev/")).Count);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, "/basic", Basic("guest", "guest"))).StatusCode);

        // Without the session, still nothing.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(_client, "/basic", Basic("guest", "guest"))).StatusCode);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string path, AuthenticationHeaderValue authorization) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Get, Exact(path)) { Headers = { Authorization = authorization } });

    [Fact]
    public async Task A_target_that_is_up_but_does_not_speak_http_is_not_called_down()
    {
        // RabbitMQ's answer to an HTTP request on its AMQP port.
        using var queue = new TcpListener(IPAddress.Loopback, 0);
        queue.Start();
        _ = Task.Run(async () =>
        {
            using var client = await queue.AcceptTcpClientAsync();
            Assert.True(await client.GetStream().ReadAsync(new byte[1024]) > 0);
            await client.GetStream().WriteAsync("AMQP\0\0\x09\x01"u8.ToArray());
        });
        _proxy.UpdateRoutes([Route(target: $"http://127.0.0.1:{((IPEndPoint)queue.LocalEndpoint).Port}")]);

        using var response = await _client.GetAsync(Exact("/"));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("O destino não respondeu em HTTP", await response.Content.ReadAsStringAsync());
        Assert.Contains("aceitou a conexão", (await LastAsync()).Details!.Problem);
    }

    [Fact]
    public async Task An_https_target_without_tls_is_told_apart_too()
    {
        _proxy.UpdateRoutes([Route(target: $"https://127.0.0.1:{_backendPort}")]);

        using var response = await _client.GetAsync(Exact("/"));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("O HTTPS do destino falhou", await response.Content.ReadAsStringAsync());
    }

    /// <summary>The log is written after the answer goes out, so the client may get here first.</summary>
    private async Task<RequestEntry> LastAsync(long after = -1)
    {
        for (var i = 0; i < 100; i++)
        {
            if (_log.Since(after) is [.., var last])
                return last;
            await Task.Delay(20);
        }
        throw new TimeoutException("Nothing was logged.");
    }

    /// <summary>One byte at a time.</summary>
    private sealed class SlowContent(int pieces, TimeSpan pause) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var i = 0; i < pieces; i++)
            {
                await stream.WriteAsync(new byte[1]);
                await stream.FlushAsync();
                await Task.Delay(pause);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
