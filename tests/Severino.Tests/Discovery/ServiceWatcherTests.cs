using Microsoft.Extensions.Logging.Abstractions;
using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Routes;

namespace Severino.Tests.Discovery;

public sealed class ServiceWatcherTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "severino-tests", Guid.NewGuid().ToString("N"));
    private readonly Runner _runner = new();
    private readonly Events _events = new();
    private ConfigService _config = null!;
    private ServiceRouteService _services = null!;
    private ServiceWatcher _watcher = null!;
    private ServiceRefresher _refresher = null!;

    public Task InitializeAsync()
    {
        _config = new ConfigService(new ConfigStore(_dir));
        _config.Load();
        _services = new ServiceRouteService(_config);
        _refresher = new ServiceRefresher(new ServiceDiscovery(_runner), _services);
        _watcher = new ServiceWatcher(_config, _refresher, _events, NullLogger<ServiceWatcher>.Instance,
            kubernetesInterval: TimeSpan.FromHours(1), debounce: TimeSpan.FromMilliseconds(50), distroPoll: TimeSpan.FromMilliseconds(50));
        _config.Update(c => c with
        {
            Services =
            [
                new ServiceRoute
                {
                    Names = ["worker"],
                    Address = "127.77.0.2",
                    Ports = [new ServicePort { Port = 4000, TargetHost = "127.0.0.1", TargetPort = 24600 }],
                    Origin = new ServiceOrigin { Kind = ServiceKind.Docker, Source = "wsl:Ubuntu", Context = "E1", Namespace = "meuapp", Name = "worker" },
                },
            ],
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _watcher.DisposeAsync();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task A_docker_event_refreshes_the_routes_and_tells()
    {
        string? told = null;
        _watcher.Updated += (_, message) => told = message;
        _watcher.Start();
        await WaitUntil(() => _events.Watching);

        _runner.PublishedPort = 24700;
        _events.Fire();
        _events.Fire(); // a burst becomes one refresh

        await WaitUntil(() => told is not null);
        Assert.Equal("worker com portas novas, atualizado sozinho.", told);
        Assert.Equal(24700, _services.Services[0].Ports[0].TargetPort);
    }

    [Fact]
    public async Task What_changed_before_the_events_were_on_is_found_at_the_start()
    {
        _runner.PublishedPort = 24700;
        _watcher.Start();

        await WaitUntil(() => _services.Services[0].Ports[0].TargetPort == 24700);
    }

    [Fact]
    public async Task What_changed_while_the_events_were_off_is_found_when_they_are_back()
    {
        _watcher.Start();
        await WaitUntil(() => _refresher.LastOf(_services.Services[0].Origin!) is not null);

        _runner.PublishedPort = 24700;
        _events.End();

        await WaitUntil(() => _services.Services[0].Ports[0].TargetPort == 24700);
    }

    [Fact]
    public async Task A_stopped_distro_is_waited_for_and_said()
    {
        _runner.Running = false;
        _watcher.Start();
        var origin = _services.Services[0].Origin!;

        await WaitUntil(() => _refresher.LastOf(origin)?.Error?.StartsWith("Ubuntu está parada", StringComparison.Ordinal) == true);
        Assert.False(_events.Watching);
        Assert.Equal(0, _runner.Asked);

        _runner.Running = true;
        await WaitUntil(() => _events.Watching && _refresher.LastOf(origin) is { Error: null });
    }

    [Fact]
    public async Task Errors_and_services_that_are_gone_can_be_seen()
    {
        var reports = 0;
        _refresher.Reported += (_, _) => Interlocked.Increment(ref reports);
        _runner.Containers = "";
        _watcher.Start();
        var service = _services.Services[0];

        await WaitUntil(() => _refresher.LastOf(service.Origin!)?.Result?.Missing.Any(m => m.Id == service.Id) == true);
        _runner.DockerError = "Cannot connect to the Docker daemon";
        _events.Fire();

        await WaitUntil(() => _refresher.LastOf(service.Origin!)?.Error is not null);
        await WaitUntil(() => reports == 2);
        Assert.NotEmpty(_services.Services[0].Ports);
    }

    [Fact]
    public async Task Switched_off_it_follows_nothing()
    {
        _config.Update(c => c with { Settings = c.Settings with { WatchServices = false } });
        _watcher.Start();
        await Task.Delay(200);

        Assert.False(_events.Watching);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }

    private sealed class Events : IServiceEvents
    {
        private Action? _onChange;
        public bool Watching => _onChange is not null;
        private TaskCompletionSource<string?> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Fire() => _onChange?.Invoke();
        public void End() => _end.TrySetResult("docker stopped");

        public async Task<string?> WatchDockerAsync(CommandSource source, string marker, Action onChange, CancellationToken cancellationToken)
        {
            _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _onChange = onChange;
            return await _end.Task.WaitAsync(cancellationToken);
        }

        public Task CleanupAsync(CommandSource source, string marker) => Task.CompletedTask;
    }

    private sealed class Runner : ICommandRunner
    {
        public int PublishedPort { get; set; } = 24600;
        public bool Running { get; set; } = true;
        public string? Containers { get; set; }
        public string? DockerError { get; set; }
        public int Asked;

        public Task<CommandResult> RunAsync(CommandSource source, string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = string.Join(' ', arguments);
            if (source.IsWsl)
                Interlocked.Increment(ref Asked);
            if (program == "docker" && DockerError is { } error)
                return Task.FromResult(new CommandResult(1, "", error, false));
            return Task.FromResult((program, args) switch
            {
                ("wsl.exe", "--list --running --quiet") => new CommandResult(0, Running ? "Ubuntu\n" : "", "", false),
                ("docker", "info --format {{.ID}}") => new CommandResult(0, "E1", "", false),
                ("docker", "ps --format json") => new CommandResult(0, Containers ??
                    $$"""{"ID":"a","Names":"meuapp-worker-1","Ports":"0.0.0.0:{{PublishedPort}}->4000/tcp","Labels":"com.docker.compose.project=meuapp,com.docker.compose.service=worker","State":"running"}""", "", false),
                _ => new CommandResult(-1, "", "", false),
            });
        }
    }
}
