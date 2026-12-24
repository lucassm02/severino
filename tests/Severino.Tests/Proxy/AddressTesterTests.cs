using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Severino.App.ViewModels;
using Severino.Core.Configuration;
using Severino.Core.Network;
using Severino.Proxy;
using Severino.Proxy.Certificates;

namespace Severino.Tests.Proxy;

public sealed class AddressTesterTests : IAsyncLifetime
{
    private readonly CertificateAuthority _ca = CertificateAuthority.Create(["sev"], TimeProvider.System);
    private readonly int _http = TestBackend.FreePort();
    private readonly int _https = TestBackend.FreePort();
    private readonly Dictionary<string, string> _hosts = [];
    private WebApplication _app = null!;
    private X509Certificate2 _leaf = null!;
    private ProxyServer _proxy = null!;
    private int _port;
    private int _answered;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.MapFallback("{**all}", (HttpContext c) =>
        {
            Interlocked.Increment(ref _answered);
            c.Response.StatusCode = c.Request.Path.Value switch { "/erro" => 500, "/nada" => 404, "/entrar" => 302, _ => 200 };
            if (c.Request.Path == "/entrar")
                c.Response.Headers.Location = "/login";
        });
        await _app.StartAsync();
        _port = TestBackend.PortOf(_app);
        _leaf = _ca.IssueLeaf("meuapp.sev", TimeProvider.System);
        _proxy = new ProxyServer(NullLoggerFactory.Instance, _ => _leaf, new RequestLog());
    }

    public async Task DisposeAsync()
    {
        await _proxy.DisposeAsync();
        await _app.DisposeAsync();
        _leaf.Dispose();
        _ca.Dispose();
    }

    private RouteEntry Route(string domain = "meuapp.sev") => new() { Domain = domain, Target = $"http://localhost:{_port}" };

    private async Task<IReadOnlyList<AddressStep>> RunAsync(string address, SeverinoConfig config, bool paused = false, ProxySettings? windowsProxy = null, bool start = true)
    {
        if (start)
            await _proxy.StartAsync(_http, _https, Environments.Effective(config).Routes);
        var tester = new AddressTester((name, _) => _hosts.TryGetValue(name, out var ip) ? Task.FromResult(new[] { IPAddress.Parse(ip) }) : throw new SocketException((int)SocketError.HostNotFound));
        return await tester.RunAsync(AddressTester.Parse(address)!, new(config, paused, _proxy.Status, _proxy.HttpsStatus, windowsProxy ?? ProxySettings.None));
    }

    private static string Results(IEnumerable<AddressStep> steps) => string.Join(' ', steps.Select(s => $"{s.Kind}:{s.Result}"));

    [Theory]
    [InlineData("meuapp.sev", "meuapp.sev", null, null, "/")]
    [InlineData(" https://MeuApp.sev/api?x=1 ", "meuapp.sev", "https", null, "/api?x=1")]
    [InlineData("banco.interno:5432", "banco.interno", null, 5432, "/")]
    [InlineData("pedidos:80", "pedidos", null, 80, "/")]
    [InlineData("https://meuapp.sev:443/", "meuapp.sev", "https", 443, "/")]
    public void Reads_what_was_typed(string text, string host, string? scheme, int? port, string path) =>
        Assert.Equal(new TestedAddress(host, scheme, port, path), AddressTester.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("ftp://meuapp.sev")]
    [InlineData("meu app")]
    [InlineData("banco:porta")]
    public void Refuses_what_is_not_an_address(string text) => Assert.Null(AddressTester.Parse(text));

    [Fact]
    public async Task A_route_that_works_passes_every_step()
    {
        _hosts["meuapp.sev"] = "127.0.0.1";

        var steps = await RunAsync("meuapp.sev", new SeverinoConfig { Routes = [Route()] });

        Assert.Equal("Name:Ok Resolution:Ok Port:Ok Target:Ok Answer:Ok", Results(steps));
        Assert.Equal("Tudo certo", AddressTestViewModel.Conclude([.. steps.Select(s => new AddressStepRow(s))]));
    }

    [Theory]
    [InlineData("meuapp.sev/erro", AddressStepResult.Failed)]
    [InlineData("meuapp.sev/nada", AddressStepResult.Warning)]
    [InlineData("meuapp.sev/entrar", AddressStepResult.Ok)]
    public async Task The_answer_is_the_last_word(string address, AddressStepResult expected)
    {
        _hosts["meuapp.sev"] = "127.0.0.1";

        Assert.Equal(expected, (await RunAsync(address, new SeverinoConfig { Routes = [Route()] }))[^1].Result);
    }

    [Fact]
    public async Task A_name_that_does_not_get_here_still_tests_the_app()
    {
        var config = new SeverinoConfig { Routes = [Route()] };

        Assert.Equal("Name:Ok Resolution:Failed Target:Ok", Results(await RunAsync("meuapp.sev", config)));

        _hosts["meuapp.sev"] = "93.184.215.14";
        var steps = await RunAsync("meuapp.sev", config, start: false);
        Assert.Equal("Name:Ok Resolution:Failed Target:Ok", Results(steps));
        Assert.Contains("93.184.215.14", steps[1].Text);
        Assert.Equal(0, _answered);
    }

    [Fact]
    public async Task An_app_that_is_down_is_told_apart_from_the_way_to_it()
    {
        _hosts["meuapp.sev"] = "127.0.0.1";

        var steps = await RunAsync("meuapp.sev", new SeverinoConfig { Routes = [Route() with { Target = $"http://localhost:{TestBackend.FreePort()}" }] });

        Assert.Equal("Name:Ok Resolution:Ok Port:Ok Target:Failed", Results(steps));
        Assert.Equal("O problema está em: Destino", AddressTestViewModel.Conclude([.. steps.Select(s => new AddressStepRow(s))]));
    }

    [Fact]
    public async Task A_certificate_windows_does_not_trust_is_the_problem()
    {
        _hosts["meuapp.sev"] = "127.0.0.1";

        var steps = await RunAsync("https://meuapp.sev", new SeverinoConfig { Routes = [Route() with { Https = true }] });

        Assert.Equal("Name:Ok Resolution:Ok Port:Ok Certificate:Failed Target:Ok Answer:Ok", Results(steps));
    }

    [Fact]
    public async Task Https_off_is_told_before_the_certificate()
    {
        _hosts["meuapp.sev"] = "127.0.0.1";
        await _proxy.StartAsync(_http, null, [Route()]);

        var steps = await RunAsync("https://meuapp.sev", new SeverinoConfig { Routes = [Route()] }, start: false);

        Assert.Equal("Name:Ok Resolution:Ok Port:Failed Target:Ok", Results(steps));
    }

    [Fact]
    public async Task What_severino_is_not_serving_stops_at_the_name()
    {
        var off = new SeverinoConfig { Routes = [Route() with { Enabled = false }] };
        var elsewhere = new SeverinoConfig { Routes = [Route() with { Environment = "staging" }], Settings = new AppSettings { ActiveEnvironment = "producao" } };
        var onlyApi = new SeverinoConfig { Routes = [Route() with { Path = "/api" }] };

        Assert.Contains("desligado", Assert.Single(await RunAsync("meuapp.sev", off)).Text);
        Assert.Contains("staging", Assert.Single(await RunAsync("meuapp.sev", elsewhere)).Text);
        Assert.Contains("/painel", Assert.Single(await RunAsync("meuapp.sev/painel", onlyApi)).Text);
        Assert.Contains("pausado", Assert.Single(await RunAsync("meuapp.sev", new SeverinoConfig { Routes = [Route()] }, paused: true)).Text);
    }

    [Fact]
    public async Task The_windows_proxy_is_a_warning()
    {
        _hosts["meuapp.sev"] = "127.0.0.1";

        var steps = await RunAsync("meuapp.sev", new SeverinoConfig { Routes = [Route()] }, windowsProxy: new(true, "proxy.empresa.com:8080", null, null));

        Assert.Equal("Name:Ok Resolution:Warning Port:Ok Target:Ok Answer:Ok", Results(steps));
    }

    [Fact]
    public async Task Another_port_of_a_route_goes_straight_to_the_app()
    {
        _hosts["meuapp.sev"] = "127.0.0.1";

        var steps = await RunAsync($"http://meuapp.sev:{_port}", new SeverinoConfig { Routes = [Route()] });

        Assert.Equal("Name:Warning Resolution:Ok Port:Ok Answer:Ok", Results(steps));
    }

    [Fact]
    public async Task A_service_is_tested_by_its_port()
    {
        using var front = new TcpListener(IPAddress.Loopback, 0);
        front.Start();
        var port = ((IPEndPoint)front.LocalEndpoint).Port;
        var service = new ServiceRoute { Names = ["fila"], Address = "127.0.0.1", Ports = [new ServicePort { Port = port, TargetHost = "127.0.0.1", TargetPort = _port }] };
        var config = new SeverinoConfig { Services = [service] };
        _hosts["fila"] = "127.0.0.1";

        Assert.Equal("Name:Ok Resolution:Ok Port:Ok Target:Ok", Results(await RunAsync("fila", config)));
        var wrong = Assert.Single(await RunAsync("fila:1", config));
        Assert.Equal(AddressStepResult.Failed, wrong.Result);
        Assert.Contains(port.ToString(), wrong.Text);
    }

    [Fact]
    public async Task A_dns_name_without_a_port_is_only_resolved()
    {
        _hosts["banco.interno"] = "10.0.0.8";
        var config = new SeverinoConfig { DnsEntries = [new DnsEntry { Names = ["banco.interno"], Address = "10.0.0.8" }] };

        var steps = await RunAsync("banco.interno", config);

        Assert.Equal("Name:Ok Resolution:Ok Port:Skipped", Results(steps));
        Assert.Equal("O nome está certo; nenhuma porta foi testada", AddressTestViewModel.Conclude([.. steps.Select(s => new AddressStepRow(s))]));
    }

    [Fact]
    public async Task A_name_from_outside_is_followed_all_the_same()
    {
        _hosts["outro.interno"] = "127.0.0.1";

        Assert.Equal("Name:Skipped Resolution:Ok Port:Ok Answer:Ok", Results(await RunAsync($"http://outro.interno:{_port}/", new SeverinoConfig())));
    }

    [Fact]
    public async Task The_window_shows_the_steps_and_refuses_what_is_not_an_address()
    {
        await _proxy.StartAsync(_http, _https, []);
        var window = new AddressTestViewModel(new AddressTester((_, _) => Task.FromResult(new[] { IPAddress.Loopback })),
            () => new(new SeverinoConfig(), false, _proxy.Status, _proxy.HttpsStatus, ProxySettings.None), "não é");

        await window.RunAsync();
        Assert.NotNull(window.Error);

        window.Address = $"http://outro.interno:{_port}/erro";
        Assert.Null(window.Error);
        await window.RunAsync();
        Assert.Equal(4, window.Steps.Count);
        Assert.Equal("O problema está em: Resposta", window.Conclusion);
        Assert.False(window.IsRunning);
    }
}
