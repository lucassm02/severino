using Microsoft.Extensions.Logging.Abstractions;
using Severino.App.Services;
using Severino.App.ViewModels;
using Severino.Core.Certificates;
using Severino.Core.Configuration;
using Severino.Core.Domains;
using Severino.Core.Routes;
using Severino.Proxy.Certificates;
using Severino.Tests.Certificates;
using Severino.Tests.Routes;

namespace Severino.Tests.App;

public sealed class RouteEditorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "severino-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigService _config;
    private readonly RouteService _routes;
    private readonly HttpsService _https;

    public RouteEditorTests()
    {
        _config = new ConfigService(new ConfigStore(Path.Combine(_dir, "config")));
        _config.Load();
        _routes = new RouteService(_config);
        var ca = new LocalCa(new CaStore(Path.Combine(_dir, "ca")), new FakeTrustStore(), TimeProvider.System, NullLogger<LocalCa>.Instance);
        _https = new HttpsService(_config, ca, new TldDirectory(_config, new FakeDns()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private RouteEditorViewModel Open(RouteEntry? existing = null) =>
        new(_routes, new DomainInspector(new FakeDns()), _https, new Navigation(), existing, isCopy: false);

    [Fact]
    public async Task The_path_is_typed_in_the_address()
    {
        var form = Open();
        form.Domain = "https://meuapp.sev/api/";
        form.TargetPort = "8080";
        form.StripPath = true;

        Assert.True(form.HasPath);
        Assert.Equal("/api", form.Path);
        await form.SaveCommand.ExecuteAsync(null);

        var route = Assert.Single(_config.Current.Routes);
        Assert.Equal(("meuapp.sev", "/api", true), (route.Domain, route.Path, route.StripPath));
        Assert.Equal("meuapp.sev/api", Open(route).Domain);
    }

    [Fact]
    public async Task The_path_of_the_target_survives_an_edit()
    {
        var saved = _routes.Save(new RouteEntry { Domain = "api.sev", Target = "http://localhost:3000/v1/api", HealthPath = "/health?full=1" });

        var form = Open(saved);
        Assert.Equal(("localhost", "3000", "/v1/api"), (form.TargetHost, form.TargetPort, form.TargetPath));
        Assert.True(form.ShowAdvanced);
        form.TargetPort = "4000";
        await form.SaveCommand.ExecuteAsync(null);

        var route = Assert.Single(_config.Current.Routes);
        Assert.Equal(("http://localhost:4000/v1/api", "/health?full=1"), (route.Target, route.HealthPath));
        Assert.EndsWith("localhost:4000/v1/api", new RouteItemViewModel(route, (_, _) => { }).TargetDisplay);

        form = Open(route);
        form.TargetPath = "v2";
        form.HealthPath = "saude";
        await form.SaveCommand.ExecuteAsync(null);
        route = Assert.Single(_config.Current.Routes);
        Assert.Equal(("http://localhost:4000/v2", "/saude"), (route.Target, route.HealthPath));

        form = Open(route);
        form.TargetPath = "";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Equal("http://localhost:4000", Assert.Single(_config.Current.Routes).Target);
    }

    [Theory]
    [InlineData("/v1?x=1", "", true)]
    [InlineData("", "http://localhost/health", false)]
    [InlineData("", "/minha saude", false)]
    public async Task A_path_that_cannot_be_one_is_refused(string targetPath, string healthPath, bool target)
    {
        var form = Open();
        form.Domain = "api.sev";
        form.TargetPath = targetPath;
        form.HealthPath = healthPath;

        await form.SaveCommand.ExecuteAsync(null);

        Assert.Empty(_config.Current.Routes);
        Assert.Equal((target, !target), (form.TargetError is not null, form.HealthError is not null));
    }

    [Fact]
    public async Task Without_a_path_nothing_is_stripped()
    {
        var form = Open();
        form.Domain = "meuapp.sev";
        form.StripPath = true;

        Assert.False(form.HasPath);
        await form.SaveCommand.ExecuteAsync(null);

        Assert.False(Assert.Single(_config.Current.Routes).StripPath);
    }

    [Fact]
    public async Task The_host_sent_to_the_target_is_chosen_in_the_form()
    {
        var form = Open();
        form.Domain = "api.sev";
        Assert.True(form.IsTargetHost);

        form.IsCustomHost = true;
        await form.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(form.HostError);
        Assert.Empty(_config.Current.Routes);

        form.HostHeader = "api.empresa.com/v1";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(form.HostError);
        Assert.True(form.ShowAdvanced);

        form.HostHeader = " api.empresa.com ";
        Assert.Null(form.HostError);
        await form.SaveCommand.ExecuteAsync(null);
        var route = Assert.Single(_config.Current.Routes);
        Assert.Equal(("api.empresa.com", false), (route.HostHeader, route.PreserveHost));

        // Reading it back, and leaving it for another choice.
        var again = Open(route);
        Assert.True(again.IsCustomHost && again.ShowAdvanced);
        again.IsOriginalHost = true;
        await again.SaveCommand.ExecuteAsync(null);
        route = Assert.Single(_config.Current.Routes);
        Assert.Equal(("", true), (route.HostHeader, route.PreserveHost));
        Assert.True(Open(route).IsOriginalHost);
    }

    [Fact]
    public void A_database_port_suggests_a_service()
    {
        var form = Open();
        form.Domain = "banco.sev";
        form.TargetPort = "5432";

        Assert.Equal("Criar como serviço", form.KindSwitchLabel);
        Assert.Contains("PostgreSQL", form.KindHint);
        form.SwitchKindCommand.Execute(null);
        Assert.Equal(new NameKindSwitch(NameKind.Service, "banco.sev", "localhost", 5432), form.SwitchRequested);
    }

    [Fact]
    public void A_network_ip_on_port_80_suggests_a_dns_entry()
    {
        var form = Open();
        form.Domain = "sql.interno";
        form.TargetHost = "10.0.0.8";
        form.TargetPort = "80";

        Assert.Equal("Criar entrada DNS", form.KindSwitchLabel);
        form.SwitchKindCommand.Execute(null);
        Assert.Equal(new NameKindSwitch(NameKind.Dns, "sql.interno", "10.0.0.8", 80), form.SwitchRequested);

        form.TargetPort = "8080";
        Assert.Null(form.KindHint);
        form.TargetHost = "localhost";
        form.TargetPort = "80";
        Assert.Null(form.KindHint);
    }

    [Fact]
    public void Editing_a_route_suggests_nothing()
    {
        var form = Open(_routes.Save(new RouteEntry { Domain = "banco.sev", Target = "http://localhost:5432" }));

        Assert.Null(form.KindHint);
    }

    [Theory]
    [InlineData(5432, "PostgreSQL")]
    [InlineData(6379, "Redis")]
    [InlineData(5671, "RabbitMQ")]
    [InlineData(1883, "MQTT")]
    [InlineData(3000, null)]
    [InlineData(8080, null)]
    public void Known_ports_that_do_not_speak_http(int port, string? program) =>
        Assert.Equal(program, KnownPorts.NonHttpProgram(port));

    /// <summary>Names never resolve, and only "sev" is not a TLD on the internet.</summary>
    private sealed class FakeDns : IDnsResolver
    {
        public Task<DnsLookupResult> LookupAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(new DnsLookupResult(DnsLookupOutcome.NotFound));

        public Task<bool?> TldExistsAsync(string tld, CancellationToken cancellationToken) =>
            Task.FromResult<bool?>(tld != "sev");
    }

    [Fact]
    public async Task The_password_is_saved_as_a_hash_and_kept_when_left_blank()
    {
        var form = Open();
        form.Domain = "meuapp.sev";
        form.TargetPort = "3000";
        form.IsLoginAccess = true;
        form.AccessUser = "ana";
        form.AccessPassword = "segredo";
        await form.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(_config.Current.Routes).Access;
        Assert.Equal((AccessMode.Login, "ana"), (saved.Mode, saved.User));
        Assert.True(AccessSecrets.VerifyPassword("segredo", saved.PasswordHash));
        Assert.DoesNotContain("segredo", File.ReadAllText(Path.Combine(_dir, "config", ConfigStore.FileName)));

        var again = Open(_config.Current.Routes[0]);
        Assert.True(again.ShowAccess);
        Assert.Equal("", again.AccessPassword);
        again.IsBasicAccess = true;
        await again.SaveCommand.ExecuteAsync(null);
        Assert.Equal((AccessMode.Basic, saved.PasswordHash), (_config.Current.Routes[0].Access.Mode, _config.Current.Routes[0].Access.PasswordHash));
    }

    [Fact]
    public async Task A_password_mode_without_a_password_says_so()
    {
        var form = Open();
        form.Domain = "meuapp.sev";
        form.TargetPort = "3000";
        form.IsLoginAccess = true;
        form.AccessUser = "ana";
        await form.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Preencha a senha.", form.AccessError);
        Assert.Empty(_config.Current.Routes);
    }
}
