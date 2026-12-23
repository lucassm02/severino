using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Severino.Core.Configuration;
using Severino.Proxy;
using Severino.Proxy.Certificates;

namespace Severino.Tests.Proxy;

/// <summary>An app that only knows itself as localhost:port, seen through the proxy.</summary>
public sealed class AnswerTests : IAsyncLifetime
{
    private readonly RequestLog _log = new();
    private readonly CertificateAuthority _ca = CertificateAuthority.Create(["sev", "loja"], TimeProvider.System);
    private readonly int _http = TestBackend.FreePort();
    private readonly int _https = TestBackend.FreePort();
    private WebApplication _backend = null!;
    private int _port;
    private ProxyServer _proxy = null!;
    private X509Certificate2 _leaf = null!;
    private X509Certificate2 _serviceLeaf = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        _backend = builder.Build();
        _backend.Map("/entrar", (HttpContext c) =>
        {
            c.Response.StatusCode = 302;
            c.Response.Headers.Location = $"http://{c.Request.Host}/painel";
            c.Response.Headers.Append("Set-Cookie", "sessao=1; Domain=localhost; Path=/painel; HttpOnly");
            c.Response.Headers.Append("Set-Cookie", "tema=claro; Path=/");
            c.Response.Headers.StrictTransportSecurity = "max-age=31536000";
        });
        _backend.MapFallback("{**all}", (HttpContext c) => string.Join('\n', c.Request.Headers.Select(h => $"{h.Key.ToLowerInvariant()}: {h.Value}")));
        await _backend.StartAsync();
        _port = TestBackend.PortOf(_backend);
        _leaf = _ca.IssueLeaf("meuapp.sev", TimeProvider.System);
        _serviceLeaf = _ca.IssueLeaf("pedidos.loja", TimeProvider.System);
        _proxy = new ProxyServer(NullLoggerFactory.Instance, name => name == "pedidos.loja" ? _serviceLeaf : _leaf, _log);
    }

    public async Task DisposeAsync()
    {
        await _proxy.DisposeAsync();
        await _backend.DisposeAsync();
        _leaf.Dispose();
        _serviceLeaf.Dispose();
        _ca.Dispose();
    }

    private RouteEntry Route() => new() { Domain = "meuapp.sev", Target = $"http://localhost:{_port}", Https = true };

    private Task StartAsync(RouteEntry route) => _proxy.StartAsync(_http, _https, [route]);

    private async Task<HttpResponseMessage> GetAsync(string url, params (string Name, string Value)[] headers)
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, context.InitialRequestMessage.RequestUri!.Scheme == "https" ? _https : _http, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        return await client.SendAsync(request);
    }

    private static string Raw(HttpResponseMessage response, string name) =>
        response.Headers.NonValidated.TryGetValues(name, out var values) ? string.Join(" | ", values) : "";

    [Fact]
    public async Task A_login_stays_on_the_route()
    {
        await StartAsync(Route());

        using var response = await GetAsync("https://meuapp.sev/entrar");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("https://meuapp.sev/painel", Raw(response, "Location"));
        Assert.Equal("sessao=1; Path=/painel; HttpOnly | tema=claro; Path=/", Raw(response, "Set-Cookie"));
        Assert.Equal("", Raw(response, "Strict-Transport-Security"));
    }

    [Fact]
    public async Task What_changed_is_in_the_details()
    {
        await StartAsync(Route());

        using (await GetAsync("https://meuapp.sev/entrar"))
        using (await GetAsync("https://meuapp.sev/"))
        {
            var entries = _log.Since(-1);
            Assert.Equal(
            [
                new("Location", $"http://localhost:{_port}/painel"),
                new("Set-Cookie", "sessao=1; Domain=localhost; Path=/painel; HttpOnly"),
                new("Strict-Transport-Security", "max-age=31536000"),
            ], entries[0].Details!.Changed);
            Assert.Equal("https://meuapp.sev/painel", entries[0].Details!.Header(response: true, "Location"));
            Assert.Empty(entries[1].Details!.Changed);
        }
    }

    [Fact]
    public async Task A_route_with_its_path_taken_out_puts_it_back()
    {
        await StartAsync(Route() with { Path = "/api", StripPath = true });

        using var response = await GetAsync("http://meuapp.sev/api/entrar");
        Assert.Equal("http://meuapp.sev/api/painel", Raw(response, "Location"));
        Assert.Contains("Path=/api/painel", Raw(response, "Set-Cookie"));

        using var echo = await GetAsync("http://meuapp.sev/api/eco", ("X-Forwarded-Prefix", "/falso"));
        Assert.Contains("x-forwarded-prefix: /api\n", await echo.Content.ReadAsStringAsync() + "\n");
    }

    [Fact]
    public async Task Without_a_path_taken_out_there_is_no_prefix()
    {
        await StartAsync(Route());

        using var echo = await GetAsync("https://meuapp.sev/eco", ("X-Forwarded-Prefix", "/falso"), ("X-Forwarded-For", "203.0.113.9"));
        var headers = await echo.Content.ReadAsStringAsync();

        Assert.DoesNotContain("x-forwarded-prefix", headers);
        Assert.Contains("x-forwarded-proto: https", headers);
        Assert.Contains("x-forwarded-host: meuapp.sev", headers);
        Assert.DoesNotContain("203.0.113.9", headers);
    }

    [Fact]
    public async Task A_header_rule_has_the_last_word()
    {
        await StartAsync(Route() with
        {
            Rules = new()
            {
                RequestHeaders = [new() { Name = "X-Forwarded-Proto", Value = "http" }],
                ResponseHeaders = [new() { Name = "Strict-Transport-Security", Value = "max-age=60" }],
            },
        });

        using var response = await GetAsync("https://meuapp.sev/entrar");
        Assert.Equal("max-age=60", Raw(response, "Strict-Transport-Security"));
        using var echo = await GetAsync("https://meuapp.sev/eco");
        Assert.Contains("x-forwarded-proto: http\n", await echo.Content.ReadAsStringAsync() + "\n");
    }

    [Theory]
    [InlineData("api.empresa.com", "api.empresa.com")]
    [InlineData(" api.empresa.com:8080 ", "api.empresa.com:8080")]
    public async Task The_target_gets_the_host_written_in_the_route(string host, string expected)
    {
        await StartAsync(Route() with { HostHeader = host, PreserveHost = true });

        using var echo = await GetAsync("https://meuapp.sev/eco");
        var headers = await echo.Content.ReadAsStringAsync();
        Assert.Contains($"host: {expected}\n", headers + "\n");
        Assert.Contains("x-forwarded-host: meuapp.sev", headers);

        using var response = await GetAsync("https://meuapp.sev/entrar");
        Assert.Equal("https://meuapp.sev/painel", Raw(response, "Location"));
    }

    [Fact]
    public async Task Over_https_the_certificate_is_asked_for_by_that_host()
    {
        string? asked = null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(o => o.ServerCertificateSelector = (_, name) =>
        {
            asked = name;
            return _leaf;
        })));
        await using var secure = builder.Build();
        secure.MapFallback("{**all}", (HttpContext c) => c.Request.Host.Value);
        await secure.StartAsync();

        await StartAsync(Route() with { Target = $"https://127.0.0.1:{TestBackend.PortOf(secure)}", IgnoreTargetCertErrors = true, HostHeader = "api.empresa.com" });
        using var response = await GetAsync("https://meuapp.sev/");

        Assert.Equal("api.empresa.com", await response.Content.ReadAsStringAsync());
        Assert.Equal("api.empresa.com", asked);
    }

    [Fact]
    public async Task A_service_over_https_does_not_send_the_client_to_http()
    {
        var service = new ServiceRoute
        {
            Names = ["pedidos.loja"],
            Address = "127.77.9.9",
            Https = true,
            Ports = [new ServicePort { Port = 8080, TargetHost = "127.0.0.1", TargetPort = _port, Http = true }],
        };
        await _proxy.StartAsync(_http, _https, [], [service]);

        // The app gets "Host: pedidos.loja" and answers http://pedidos.loja, where nothing listens.
        using var response = await GetAsync("https://pedidos.loja/entrar");

        Assert.Equal("https://pedidos.loja/painel", Raw(response, "Location"));
        Assert.StartsWith("sessao=1; Path=/painel; HttpOnly", Raw(response, "Set-Cookie"));
    }
}
