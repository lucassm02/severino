using Microsoft.Extensions.Logging.Abstractions;
using Severino.App.Services;
using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Network;
using Severino.Core.Wsl;
using Severino.Proxy;
using Severino.Tests.Proxy;
using Severino.Tests.Wsl;

namespace Severino.Tests.App;

public sealed class WslCallersTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "severino-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeWslShell _shell = new();
    private readonly FakeWslRunner _runner = new();
    private readonly FakeAgentHost _agents = new();
    private readonly string _address = $"127.77.{Random.Shared.Next(100, 250)}.249";
    private ConfigService _config = null!;
    private ServiceForwarder _services = null!;
    private ProxyServer _proxy = null!;
    private WslCallers _wsl = null!;
    private int _servicePort;

    private ServiceRoute Service(string name, int port) => new()
    {
        Names = [name, $"{name}.loja"],
        Address = _address,
        Ports = [new ServicePort { Port = port, TargetHost = "127.0.0.1", TargetPort = 1 }],
    };

    public async Task InitializeAsync()
    {
        _config = new ConfigService(new ConfigStore(_dir));
        _config.Load();
        _servicePort = TestBackend.FreePort();
        _config.Update(c => c with
        {
            Settings = c.Settings with { WslDistros = ["Ubuntu", "Debian"] },
            Services = [Service("pedidos", _servicePort)],
        });
        _runner.Running.Add("Ubuntu");
        _proxy = new ProxyServer(NullLoggerFactory.Instance);
        _services = new ServiceForwarder(NullLoggerFactory.Instance);
        await _services.UpdateAsync(_config.Current.Services);
        _wsl = Create(settle: TimeSpan.Zero);
    }

    private WslCallers Create(TimeSpan settle) => new(_config, _shell, _agents, new ServiceDiscovery(_runner), _proxy, _services, new LocalCallers(), NullLogger<WslCallers>.Instance, settle);

    public async Task DisposeAsync()
    {
        await _wsl.DisposeAsync();
        await _services.DisposeAsync();
        await _proxy.DisposeAsync();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task A_running_distro_gets_one_agent_with_what_answers_and_a_stopped_one_waits()
    {
        await _wsl.SyncAsync(CancellationToken.None);
        await _wsl.SyncAsync(CancellationToken.None);

        var (distro, agent) = Assert.Single(_agents.Started);
        Assert.Equal("Ubuntu", distro);
        await WaitUntil(() => _wsl.Statuses[0].State == WslCallerState.Applied);
        var config = Assert.Single(agent.Configs);
        Assert.Equal([$"{_address}:{_servicePort}"], config.Endpoints);
        Assert.Equal([new("pedidos", _address), new("pedidos.loja", _address)], config.Names);
        Assert.Equal([new("Ubuntu", WslCallerState.Applied, 2, null, "1.2.3"), new("Debian", WslCallerState.Stopped)], _wsl.Statuses);
        Assert.Equal(["Ubuntu"], _config.Current.State.WslAgentDistros);
    }

    [Fact]
    public async Task A_change_reaches_the_running_agent()
    {
        _wsl.Start();
        await WaitUntil(() => _agents.Started.Count == 1 && _agents.Started[0].Agent.Configs.Count == 1);

        _config.Update(c => c with { Services = [Service("api", _servicePort)] });
        await _services.UpdateAsync(_config.Current.Services);

        await WaitUntil(() => _agents.Started[0].Agent.Configs[^1].Names is [{ Name: "api" }, { Name: "api.loja" }]);
        Assert.Single(_agents.Started);
    }

    [Fact]
    public async Task A_distro_that_stopped_gets_a_new_agent_only_when_it_is_back()
    {
        await _wsl.SyncAsync(CancellationToken.None);
        _runner.Running.Clear();
        _agents.Started[0].Agent.Die("");
        await WaitUntil(() => _wsl.Statuses[0].State == WslCallerState.Stopped);
        await _wsl.SyncAsync(CancellationToken.None);
        Assert.Single(_agents.Started);

        _runner.Running.Add("Ubuntu");
        await _wsl.SyncAsync(CancellationToken.None);

        Assert.Equal(2, _agents.Started.Count);
    }

    [Fact]
    public async Task Right_after_the_agent_ends_the_distro_is_left_alone()
    {
        await using var wsl = Create(settle: TimeSpan.FromMinutes(1));
        await wsl.SyncAsync(CancellationToken.None);
        _agents.Started[0].Agent.Die("");
        await WaitUntil(() => wsl.Statuses[0].State == WslCallerState.Stopped);

        await wsl.SyncAsync(CancellationToken.None); // wsl --shutdown still lists it as running

        Assert.Single(_agents.Started);
    }

    [Fact]
    public async Task An_agent_that_keeps_ending_is_given_up_on_with_its_last_words()
    {
        for (var i = 0; i < 3; i++)
        {
            await _wsl.SyncAsync(CancellationToken.None);
            Assert.Equal(i + 1, _agents.Started.Count);
            await WaitUntil(() => _wsl.Statuses[0].State == WslCallerState.Applied);
            _agents.Started[i].Agent.Die("no space left");
            await WaitUntil(() => _wsl.Statuses[0].State != WslCallerState.Applied);
        }

        await _wsl.SyncAsync(CancellationToken.None);

        Assert.Equal(3, _agents.Started.Count);
        Assert.Equal(new("Ubuntu", WslCallerState.Failed, Detail: "no space left"), _wsl.Statuses[0]);
    }

    [Fact]
    public async Task A_failure_to_start_is_shown_and_not_retried_until_asked()
    {
        _agents.Error = "no agent for this machine";

        await _wsl.SyncAsync(CancellationToken.None);
        await _wsl.SyncAsync(CancellationToken.None);

        Assert.Equal(1, _agents.Attempts);
        Assert.Equal(new("Ubuntu", WslCallerState.Failed, Detail: "no agent for this machine"), _wsl.Statuses[0]);

        _agents.Error = null;
        await _wsl.RetryAsync();
        await WaitUntil(() => _wsl.Statuses[0].State == WslCallerState.Applied);
    }

    [Fact]
    public async Task An_agent_of_another_protocol_is_refused()
    {
        _agents.Create = () => new FakeAgent(protocol: 99);

        await _wsl.SyncAsync(CancellationToken.None);

        Assert.Equal(WslCallerState.Failed, _wsl.Statuses[0].State);
        Assert.True(_agents.Started[0].Agent.StoppedFromHere);
    }

    [Fact]
    public async Task A_distro_no_longer_chosen_loses_the_agent_and_its_file()
    {
        await _wsl.SyncAsync(CancellationToken.None);

        _config.Update(c => c with { Settings = c.Settings with { WslDistros = ["Debian"] } });
        await _wsl.SyncAsync(CancellationToken.None);

        Assert.True(_agents.Started[0].Agent.StoppedFromHere);
        Assert.Equal(("Ubuntu", WslAgentScript.Remove("Ubuntu")), Assert.Single(_shell.Runs));
        Assert.Empty(_config.Current.State.WslAgentDistros);
    }

    [Fact]
    public async Task Refused_ports_are_shown_and_those_another_distro_serves_are_not()
    {
        _agents.Create = () => new FakeAgent { Answer = c => new(true, 2, [new("127.77.0.9:80", "in use"), new("127.77.0.8:80", WslAgentStatus.HeldByAnother)]) };

        await _wsl.SyncAsync(CancellationToken.None);

        await WaitUntil(() => _wsl.Statuses[0].State == WslCallerState.Partial);
        Assert.Equal("127.77.0.9:80: in use", _wsl.Statuses[0].Detail);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }
}

public sealed class WslPlanTests
{
    private static readonly SeverinoConfig Config = new()
    {
        Routes =
        [
            new RouteEntry { Domain = "meuapp.sev", Target = "http://127.0.0.1:3000" },
            new RouteEntry { Domain = "*.loja.sev", Target = "http://127.0.0.1:3000" },
            new RouteEntry { Domain = "off.sev", Target = "http://127.0.0.1:3000", Enabled = false },
        ],
        Services = [new ServiceRoute { Names = ["banco"], Address = "127.77.0.2" }, new ServiceRoute { Names = ["fila"], Address = "127.77.0.3" }],
    };

    private static readonly ServicePortStatus Database = new(Guid.Empty, "banco", "127.77.0.2", 5432, ProxyState.Running, TunnelPort: 5432);
    private static readonly ServicePortStatus Queue = new(Guid.Empty, "fila", "127.77.0.3", 5672, ProxyState.PortInUse, "taken");

    [Fact]
    public void Routes_use_the_ports_of_the_proxy_and_what_does_not_answer_stays_out()
    {
        var plan = WslPlan.For(Config, new(ProxyState.Running, 80), new(ProxyState.Running, 8443), [Database, Queue]);

        Assert.Equal(["127.77.0.1:80", "127.77.0.1:8443", "127.77.0.2:5432"], plan.Config.Endpoints);
        Assert.Equal([new("meuapp.sev", "127.77.0.1"), new("banco", "127.77.0.2")], plan.Config.Names);
        Assert.Equal("127.0.0.1:8443", plan.Destinations["127.77.0.1:8443"].ToString());
        Assert.Equal("127.77.0.2:5432", plan.Destinations["127.77.0.2:5432"].ToString());
        Assert.Equal(2, plan.LeftOut.Count);
        Assert.Contains("*.loja.sev", plan.LeftOut[0]);
        Assert.Contains("taken", plan.LeftOut[1]);
    }

    [Fact]
    public void A_port_taken_on_Windows_still_goes_in_through_the_tunnels_own()
    {
        var plan = WslPlan.For(Config, new(ProxyState.Running, 80), new(ProxyState.Stopped, 443), [Queue with { TunnelPort = 50123 }]);

        Assert.Equal("127.77.0.3:50123", plan.Destinations["127.77.0.3:5672"].ToString());
        Assert.Contains(new("fila", "127.77.0.3"), plan.Config.Names);
        Assert.DoesNotContain(plan.LeftOut, l => l.Contains("fila"));
    }

    [Fact]
    public void Without_the_proxy_only_services_go()
    {
        var plan = WslPlan.For(Config, new(ProxyState.PortInUse, 80, "port 80 is taken"), new(ProxyState.Stopped, 443), [Database]);

        Assert.Equal(["127.77.0.2:5432"], plan.Config.Endpoints);
        Assert.Equal([new("banco", "127.77.0.2")], plan.Config.Names);
        Assert.Contains("port 80 is taken", plan.LeftOut[0]);
    }
}
