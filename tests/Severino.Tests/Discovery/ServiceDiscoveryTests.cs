using Severino.Core.Discovery;

namespace Severino.Tests.Discovery;

public sealed class ServiceDiscoveryTests
{
    [Fact]
    public void Wsl_commands_go_through_a_login_shell_with_every_argument_quoted()
    {
        var arguments = CommandRunner.WslArguments("Ubuntu-22.04", "kubectl", ["config", "view", "-o", "jsonpath={.clusters[0].cluster.server}", "it's"], TimeSpan.FromSeconds(10));

        Assert.Equal(["-d", "Ubuntu-22.04", "--exec", "bash", "-lc",
            "timeout 10 'kubectl' 'config' 'view' '-o' 'jsonpath={.clusters[0].cluster.server}' 'it'\\''s'"], arguments);
    }

    [Fact]
    public async Task Runner_returns_output_and_reports_missing_programs()
    {
        var runner = new CommandRunner();

        var echo = await runner.RunAsync(CommandSource.Windows, "cmd.exe", ["/c", "echo severino"], CancellationToken.None);
        Assert.True(echo.Succeeded);
        Assert.Equal("severino", echo.Output.Trim());

        var missing = await runner.RunAsync(CommandSource.Windows, "nao-existe-severino.exe", [], CancellationToken.None);
        Assert.Equal(-1, missing.ExitCode);
    }

    [Fact]
    public async Task Runner_kills_what_takes_too_long()
    {
        var runner = new CommandRunner(TimeSpan.FromSeconds(1));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await runner.RunAsync(CommandSource.Windows, "ping.exe", ["-n", "30", "127.0.0.1"], CancellationToken.None);

        Assert.True(result.TimedOut);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Distro_list_ignores_padding_and_docker_desktop()
    {
        Assert.Equal(["Ubuntu-22.04", "Debian"], ServiceDiscovery.ParseDistros("Ubuntu-22.04\r\n\0docker-desktop\r\nDebian\r\n\r\n"));
    }

    [Theory]
    [InlineData("kubectl", true, 0, "", "O cluster não respondeu em 10 s. A VPN está conectada?")]
    [InlineData("kubectl", false, 124, "", "O cluster não respondeu em 10 s. A VPN está conectada?")]
    [InlineData("kubectl", false, 127, "bash: kubectl: command not found", "O kubectl não está instalado em WSL · Ubuntu.")]
    [InlineData("docker", false, 1, "permission denied while trying to connect to the Docker daemon socket", "Sem permissão para falar com o Docker em WSL · Ubuntu. O usuário precisa estar no grupo docker.")]
    [InlineData("docker", false, 1, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?", "O Docker não está rodando em WSL · Ubuntu.")]
    [InlineData("kubectl", false, 1, "E1009 memcache.go:265] ...\nerror: You must be logged in to the server (Unauthorized)", "O cluster não aceitou a credencial: ela pode ter vencido. Entre no cluster de novo.")]
    [InlineData("kubectl", false, 1, "Error in configuration: context was not found for specified context: dev", "O kubectl em WSL · Ubuntu não tem mais este contexto.")]
    [InlineData("docker", false, 1, "unable to resolve docker endpoint: context \"dev\": context not found: open meta.json: no such file", "O docker em WSL · Ubuntu não tem mais este contexto.")]
    [InlineData("kubectl", false, 1, "Unable to connect to the server: dial tcp 10.0.0.1:6443: i/o timeout", "Não foi possível chegar ao cluster. Ele está rodando, e a VPN conectada? (Unable to connect to the server: dial tcp 10.0.0.1:6443: i/o timeout)")]
    [InlineData("kubectl", false, 1, "error: something else", "error: something else")]
    public void Failures_are_explained(string program, bool timedOut, int exitCode, string error, string expected)
    {
        Assert.Equal(expected, ServiceDiscovery.Explain(program, CommandSource.Wsl("Ubuntu"), new CommandResult(exitCode, "", error, timedOut)));
    }

    [Fact]
    public async Task Kubernetes_picks_the_api_server_node_and_reports_a_dead_cluster()
    {
        var runner = new FakeRunner
        {
            ["config current-context"] = new(0, "trabalho\n", "", false),
            ["config get-contexts -o name"] = new(0, "trabalho\noutro\n", "", false),
            ["--context trabalho config view --minify -o jsonpath={.clusters[0].cluster.server}"] = new(0, "https://10.0.0.2:6443", "", false),
            ["--context trabalho get nodes -o json --request-timeout=8s"] = new(0, """{"items":[{"status":{"addresses":[{"type":"InternalIP","address":"10.0.0.1"}]}},{"status":{"addresses":[{"type":"InternalIP","address":"10.0.0.2"}]}}]}""", "", false),
            ["--context trabalho get services -A -o json --request-timeout=8s"] = new(0, """{"kind":"List","items":[{"kind":"Service","metadata":{"name":"a","namespace":"n"},"spec":{"type":"NodePort","ports":[{"port":80,"protocol":"TCP","nodePort":30080}]}}]}""", "", false),
            ["--context trabalho get endpointslices -A -o json --request-timeout=8s"] = new(0, """{"items":[]}""", "", false),
        };

        var result = await new ServiceDiscovery(runner).KubernetesAsync(CommandSource.Wsl("Ubuntu"), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(("trabalho", "10.0.0.2"), (result.Context, result.Node));
        Assert.Equal("10.0.0.2", Assert.Single(result.Services).Ports.Single().TargetHost);
        Assert.False(result.Services[0].Ready);

        runner["--context trabalho get services -A -o json --request-timeout=8s"] = new(-1, "", "", true);
        var dead = await new ServiceDiscovery(runner).KubernetesAsync(CommandSource.Wsl("Ubuntu"), CancellationToken.None);
        Assert.Equal("O cluster não respondeu em 10 s. A VPN está conectada?", dead.Error);
        Assert.Equal("trabalho", dead.Context);
        Assert.Equal(["trabalho", "outro"], dead.AllContexts); // to pick another one
    }

    private const string ServicesJson = """
        {"kind":"List","items":[
          {"kind":"Service","metadata":{"name":"aberto","namespace":"n"},"spec":{"type":"NodePort","ports":[{"port":80,"protocol":"TCP","nodePort":30080}]}},
          {"kind":"Service","metadata":{"name":"fechado","namespace":"n"},"spec":{"type":"NodePort","ports":[{"port":80,"protocol":"TCP","nodePort":30081}]}},
          {"kind":"Service","metadata":{"name":"sempod","namespace":"n"},"spec":{"type":"NodePort","ports":[{"port":80,"protocol":"TCP","nodePort":30082}]}},
          {"kind":"Service","metadata":{"name":"traefik","namespace":"kube-system"},"spec":{"type":"NodePort","ports":[{"port":80,"protocol":"TCP","nodePort":30090},{"port":443,"protocol":"TCP","nodePort":30443}]}}
        ]}
        """;

    private static FakeRunner Cluster(string context) => new()
    {
        ["config get-contexts -o name"] = new(0, "trabalho\noutro\n", "", false),
        ["config current-context"] = new(0, "trabalho\n", "", false),
        [$"--context {context} config view --minify -o jsonpath={{.clusters[0].cluster.server}}"] = new(0, "https://10.0.0.1:6443", "", false),
        [$"--context {context} get nodes -o json --request-timeout=8s"] = new(0, """{"items":[{"status":{"addresses":[{"type":"InternalIP","address":"10.0.0.1"}]}}]}""", "", false),
        [$"--context {context} get services -A -o json --request-timeout=8s"] = new(0, ServicesJson, "", false),
        [$"--context {context} get endpointslices -A -o json --request-timeout=8s"] = new(0, """
            {"items":[
              {"metadata":{"namespace":"n","labels":{"kubernetes.io/service-name":"aberto"}},"endpoints":[{"conditions":{"ready":true}}]},
              {"metadata":{"namespace":"n","labels":{"kubernetes.io/service-name":"fechado"}},"endpoints":[{"conditions":{"ready":true}}]},
              {"metadata":{"namespace":"kube-system","labels":{"kubernetes.io/service-name":"traefik"}},"endpoints":[{"conditions":{"ready":true}}]}
            ]}
            """, "", false),
        [$"--context {context} get ingress -A -o json --request-timeout=8s"] = new(0, """
            {"items":[{"metadata":{"name":"site","namespace":"n"},"spec":{"tls":[{"hosts":["segura.exemplo.com"]}],"rules":[{"host":"loja.exemplo.com"},{"host":"segura.exemplo.com"}]},
              "status":{"loadBalancer":{"ingress":[{"ip":"10.0.0.99"}]}}}]}
            """, "", false),
    };

    [Fact]
    public async Task A_port_that_does_not_answer_from_here_goes_by_a_port_forward()
    {
        var asked = new System.Collections.Concurrent.ConcurrentBag<int>();
        var discovery = new ServiceDiscovery(Cluster("outro"), (_, port, _) =>
        {
            asked.Add(port);
            return Task.FromResult(port is 30080 or 30090 or 30443);
        });

        var result = await discovery.KubernetesAsync(CommandSource.Windows, CancellationToken.None, context: "outro");

        Assert.Equal("outro", result.Context);
        DiscoveredService Find(string name) => result.Services.Single(s => s.Name == name);
        Assert.True(Find("aberto").CanImport);
        Assert.Null(Find("aberto").Note);
        Assert.True(Find("fechado").CanForward);
        Assert.Equal("10.0.0.1:30081 não responde daqui, então vai por port-forward.", Find("fechado").Note);
        Assert.True(Find("sempod").CanImport); // no pod is why it does not answer: nothing to conclude
        Assert.DoesNotContain(30082, asked);
        Assert.Equal(asked.Count, asked.Distinct().Count());

        // The address of the status does not answer, the controller's node ports do.
        Assert.Equal(["http://10.0.0.1:30090", "https://10.0.0.1:30443"], result.IngressHosts.Select(i => i.Target));
        Assert.All(result.IngressHosts, i => Assert.True(i.Answers));
    }

    [Fact]
    public async Task Without_a_current_context_the_first_one_is_shown()
    {
        var runner = Cluster("trabalho");
        runner["config current-context"] = new(1, "", "error: current-context is not set", false);

        var result = await new ServiceDiscovery(runner).KubernetesAsync(CommandSource.Windows, CancellationToken.None);

        Assert.Equal(("trabalho", null), (result.Context, result.Error));
    }

    [Fact]
    public async Task Docker_is_asked_by_its_context_and_a_container_removed_meanwhile_does_not_hide_the_others()
    {
        const string remote = """{"Current":false,"DockerEndpoint":"ssh://eu@servidor.interno","Name":"servidor"}""";
        var runner = new FakeRunner
        {
            ["context ls --format json"] = new(0, """{"Current":true,"DockerEndpoint":"unix:///var/run/docker.sock","Name":"default"}""" + "\n" + remote, "", false),
            ["--context servidor info --format {{.ID}}"] = new(0, "E2\n", "", false),
            ["--context servidor ps --all --quiet"] = new(0, "a1\nb2\n", "", false),
            ["--context servidor inspect --type container a1 b2"] = new(1, """
                [{"Name":"/cache","State":{"Status":"running"},"Config":{"Labels":{}},"HostConfig":{},"NetworkSettings":{"Ports":{"6379/tcp":[{"HostIp":"0.0.0.0","HostPort":"6379"}]}}}]
                """, "error: no such object: b2", false),
        };

        var result = await new ServiceDiscovery(runner).DockerAsync(CommandSource.Windows, CancellationToken.None, "servidor");

        Assert.Equal(("E2", "servidor", null), (result.Engine, result.Context, result.Error));
        Assert.Equal(["default", "servidor"], result.AllContexts.Select(c => c.Name));
        Assert.Equal("servidor.interno", Assert.Single(result.Containers).Ports.Single().TargetHost);
    }

    private sealed class FakeRunner : ICommandRunner
    {
        private readonly Dictionary<string, CommandResult> _answers = [];

        public CommandResult this[string arguments]
        {
            set => _answers[arguments] = value;
        }

        public Task<CommandResult> RunAsync(CommandSource source, string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            Task.FromResult(_answers.TryGetValue(string.Join(' ', arguments), out var answer) ? answer : new CommandResult(127, "", "not found", false));
    }
}
