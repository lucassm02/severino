using Severino.App.ViewModels;
using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Routes;

namespace Severino.Tests.App;

public sealed class ImportServicesTests : IDisposable
{
    private const string ServicesJson = """
        {"kind":"List","items":[
          {"kind":"Service","metadata":{"name":"pedidos","namespace":"loja"},"spec":{"type":"NodePort","ports":[{"port":80,"protocol":"TCP","nodePort":30001}]}},
          {"kind":"Service","metadata":{"name":"api","namespace":"loja"},"spec":{"type":"NodePort","ports":[{"port":80,"protocol":"TCP","nodePort":30002}]}},
          {"kind":"Service","metadata":{"name":"interno","namespace":"loja"},"spec":{"type":"ClusterIP","ports":[{"port":80,"protocol":"TCP"}]}},
          {"kind":"Service","metadata":{"name":"redis","namespace":"cache"},"spec":{"type":"NodePort","ports":[{"port":6379,"protocol":"TCP","nodePort":30003}]}}
        ]}
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "severino-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigService _config;
    private readonly ServiceRouteService _services;

    public ImportServicesTests()
    {
        _config = new ConfigService(new ConfigStore(_dir));
        _config.Load();
        _services = new ServiceRouteService(_config);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private async Task<ImportServicesViewModel> OpenAsync()
    {
        var viewModel = new ImportServicesViewModel(new ServiceDiscovery(new Runner()), _services, _config);
        await viewModel.InitializeAsync();
        return viewModel;
    }

    [Fact]
    public async Task Opens_on_the_distro_that_has_services()
    {
        var viewModel = await OpenAsync();

        Assert.Equal(["Windows", "WSL · Ubuntu", "WSL · Debian (parada; procurar inicia a distro)", "Colar saída de comando"], viewModel.Sources.Select(s => s.Label));
        Assert.Equal("WSL · Ubuntu", viewModel.SelectedSource!.Label);
        Assert.Equal("trabalho · 4 services: 3 com acesso direto, 1 por port-forward", viewModel.KubernetesStatus);
        Assert.True(viewModel.DockerFailed);
        Assert.Equal(4, viewModel.Visible.Count);
    }

    [Fact]
    public async Task A_whole_namespace_is_marked_and_imported()
    {
        var viewModel = await OpenAsync();
        viewModel.SelectedNamespace = "loja";
        Assert.Equal(3, viewModel.Visible.Count);

        var loja = Assert.IsType<NamespaceItemViewModel>(viewModel.Rows[0]);

        loja.MarkCommand.Execute(null);

        Assert.Equal(2, viewModel.SelectedCount); // interno would need a port-forward
        Assert.Equal((true, "2 de 3"), (loja.IsMarked, loja.Count));
        viewModel.ImportCommand.Execute(null);
        Assert.Equal(["api", "pedidos"], _services.Services.Select(s => s.Names[0]).Order());
        Assert.Equal("wsl:Ubuntu", _services.Services[0].Origin!.Source);
        Assert.Equal("2 serviços importados", ImportServicesViewModel.Describe(viewModel.Result!));
        Assert.Equal("2 serviços importados.", ServicesViewModel.Describe(viewModel.Result!, 0));
    }

    [Fact]
    public async Task Namespaces_fold_and_show_what_is_marked_in_them()
    {
        var viewModel = await OpenAsync();
        Assert.Equal(["cache", "loja"], viewModel.Rows.OfType<NamespaceItemViewModel>().Select(r => r.Name));
        Assert.Equal(6, viewModel.Rows.Count);
        var loja = viewModel.Rows.OfType<NamespaceItemViewModel>().Last();

        loja.Items[0].IsSelected = true;
        Assert.Null(loja.IsMarked);
        loja.FoldCommand.Execute(null);
        Assert.Equal(3, viewModel.Rows.Count);

        viewModel.Search = "pedidos"; // a search shows what it found, folded or not
        Assert.Equal(2, viewModel.Rows.Count);
        viewModel.Search = "";
        Assert.Equal(3, viewModel.Rows.Count);
        viewModel.Rows.OfType<NamespaceItemViewModel>().Last().FoldCommand.Execute(null);
        Assert.Equal(6, viewModel.Rows.Count);
    }

    [Fact]
    public async Task Another_context_is_asked_without_touching_the_current_one()
    {
        var viewModel = await OpenAsync();
        Assert.True(viewModel.HasKubernetesContexts);
        Assert.Equal("trabalho", viewModel.SelectedKubernetesContext);

        viewModel.SelectedKubernetesContext = "staging";
        await Task.Delay(50);

        var fila = Assert.Single(viewModel.Visible);
        Assert.Equal("staging", fila.Candidate.Origin.Context);
        Assert.Equal(["trabalho", "staging"], viewModel.KubernetesContexts);
        // Its only way in is a port-forward, so the header marks it too.
        ((NamespaceItemViewModel)viewModel.Rows[0]).MarkCommand.Execute(null);
        viewModel.ImportCommand.Execute(null);
        Assert.True(Assert.Single(_services.Services).PortForward);
    }

    [Fact]
    public async Task The_choices_are_kept_for_the_source_and_shown_the_next_time()
    {
        var viewModel = await OpenAsync();
        viewModel.Environment = "dev";
        viewModel.ShortNames = false;
        viewModel.FullNames = false;
        viewModel.MarkHttp = true;
        viewModel.SelectedNewServices = viewModel.NewServicesChoices.Single(c => c.Value == NewServices.Add);
        var api = viewModel.Visible.Single(i => i.Name == "api");
        Assert.Equal("api.loja", api.NamesText);
        api.IsSelected = true;

        viewModel.ImportCommand.Execute(null);

        var saved = Assert.Single(_services.Services);
        Assert.Equal(["api.loja"], saved.Names);
        Assert.True(saved.Ports[0].Http);
        var source = Assert.Single(_config.Current.Sources);
        Assert.Equal(("trabalho", "dev", NewServices.Add), (source.Context, source.Environment, source.NewServices));
        Assert.Equal(4, source.Known!.Count);

        var again = await OpenAsync();
        Assert.Equal((false, true, false, "dev"), (again.ShortNames, again.QualifiedNames, again.FullNames, again.Environment));
        Assert.Equal(NewServices.Add, again.SelectedNewServices!.Value);
        again.SelectedFilter = again.Filters.Single(f => f.Value == ImportFilter.Imported);
        Assert.Equal("api", Assert.Single(again.Visible).Name);
    }

    [Fact]
    public async Task Opened_on_a_source_it_marks_what_is_new_there()
    {
        var first = await OpenAsync();
        first.Visible.Single(i => i.Name == "api").IsSelected = true;
        first.ImportCommand.Execute(null);
        var origin = _services.Services[0].Origin!;
        _services.UpdateSource(origin, s => s with { Known = ["loja/api", "loja/interno", "cache/redis"] });

        var viewModel = new ImportServicesViewModel(new ServiceDiscovery(new Runner()), _services, _config, start: origin);
        await viewModel.InitializeAsync();

        Assert.Equal(["pedidos"], viewModel.Visible.Where(i => i.IsSelected).Select(i => i.Name));
        Assert.Equal(1, viewModel.SelectedCount);
        Assert.DoesNotContain(viewModel.Visible, i => i.Name == "api");
    }

    [Fact]
    public async Task Search_and_name_clashes_show_on_the_rows()
    {
        _config.Update(c => c with { Routes = [new RouteEntry { Domain = "redis.cache", Target = "http://localhost:6379" }] });
        var viewModel = await OpenAsync();

        viewModel.Search = "redis";

        var redis = Assert.Single(viewModel.Visible);
        Assert.Equal("redis.cache já está em outra rota e fica de fora.", redis.Warning);
    }

    [Fact]
    public async Task The_environment_chosen_goes_to_services_and_ingress_routes_and_frees_the_names_of_others()
    {
        _config.Update(c => c with { Routes = [
            new RouteEntry { Domain = "redis.cache", Target = "http://localhost:6379", Environment = "producao" },
            new RouteEntry { Domain = "loja.exemplo.com.br", Target = "http://localhost:3000", Environment = "producao" }] });
        var viewModel = new ImportServicesViewModel(new ServiceDiscovery(new Runner()), _services, _config, routes: new RouteService(_config));
        await viewModel.InitializeAsync();
        Assert.Equal(["producao"], viewModel.EnvironmentSuggestions);
        Assert.False(viewModel.Ingresses[0].CanImport);
        Assert.NotNull(viewModel.Visible.Single(i => i.Name == "redis").Warning);

        viewModel.Environment = "staging ";

        Assert.True(viewModel.Ingresses[0].CanImport);
        Assert.Null(viewModel.Visible.Single(i => i.Name == "redis").Warning);
        viewModel.Ingresses[0].IsSelected = true;
        viewModel.Visible.Single(i => i.Name == "redis").IsSelected = true;
        viewModel.ImportCommand.Execute(null);
        Assert.Equal("staging", Assert.Single(_services.Services).Environment);
        Assert.Equal("staging", _config.Current.Routes[^1].Environment);
    }

    [Fact]
    public async Task An_ingress_host_becomes_a_web_route_to_the_controller_keeping_the_host()
    {
        var routes = new RouteService(_config);
        var viewModel = new ImportServicesViewModel(new ServiceDiscovery(new Runner()), _services, _config, routes: routes);
        await viewModel.InitializeAsync();

        var ingress = Assert.Single(viewModel.Ingresses);
        Assert.Same(ingress, viewModel.Rows[^1]);
        Assert.Equal("loja.exemplo.com.br", ingress.Host);
        ingress.IsSelected = true;
        Assert.Equal(1, viewModel.SelectedCount);
        Assert.Equal("0 de 4 serviços marcados · 1 rota de Ingress", viewModel.ListSummary);

        viewModel.ImportCommand.Execute(null);

        var route = Assert.Single(_config.Current.Routes);
        Assert.Equal(("loja.exemplo.com.br", "http://10.0.0.50:80", true), (route.Domain, route.Target, route.PreserveHost));
        Assert.Equal(["loja.exemplo.com.br"], viewModel.IngressRoutes);
        Assert.Equal("1 rota web criada na aba Rotas.", ServicesViewModel.Describe(viewModel.Result!, viewModel.IngressRoutes.Count));
    }

    [Fact]
    public async Task A_node_with_a_dns_name_is_used_by_name()
    {
        var viewModel = new ImportServicesViewModel(new ServiceDiscovery(new Runner()), _services, _config,
            [new Severino.Core.Dns.DnsDestination("gateway.k8s", "10.0.0.1", Outside: false)]);
        await viewModel.InitializeAsync();

        Assert.Equal("gateway.k8s", viewModel.SelectedNode);
        Assert.Equal(["10.0.0.1", "gateway.k8s"], viewModel.Nodes);
        var pedidos = viewModel.Visible.Single(i => i.Name == "pedidos");
        Assert.Equal("gateway.k8s", pedidos.Candidate.Service.Ports[0].TargetHost);

        viewModel.SelectedNode = "10.0.0.1";

        Assert.Equal("10.0.0.1", viewModel.Visible.Single(i => i.Name == "pedidos").Candidate.Service.Ports[0].TargetHost);
    }

    [Fact]
    public async Task Unchecked_tools_are_not_asked_and_hide_their_rows()
    {
        _config.Update(c => c with { State = c.State with { ImportKubernetes = false } });
        var runner = new Runner();
        var viewModel = new ImportServicesViewModel(new ServiceDiscovery(runner), _services, _config);
        await viewModel.InitializeAsync();

        Assert.DoesNotContain(runner.Asked, a => a.StartsWith("kubectl"));
        Assert.Null(viewModel.KubernetesStatus);
        Assert.False(viewModel.HasCandidates);

        viewModel.SelectedSource = viewModel.Sources.Single(s => s.Label == "WSL · Ubuntu");
        viewModel.UseKubernetes = true;
        await Task.Delay(50);
        Assert.Equal(4, viewModel.Visible.Count);
        Assert.True(_config.Current.State.ImportKubernetes);

        viewModel.UseKubernetes = false;
        Assert.Empty(viewModel.Visible);
        Assert.True(viewModel.DockerFailed);
    }

    private sealed class Runner : ICommandRunner
    {
        public List<string> Asked { get; } = [];

        public Task<CommandResult> RunAsync(CommandSource source, string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = string.Join(' ', arguments);
            lock (Asked)
                Asked.Add($"{program} {args}");
            CommandResult Ok(string output) => new(0, output, "", false);
            return Task.FromResult((source.Distro, program, args) switch
            {
                (null, "wsl.exe", "--list --running --quiet") => Ok("Ubuntu\n"),
                (null, "wsl.exe", "--list --quiet") => Ok("Ubuntu\nDebian\n"),
                ("Ubuntu", "kubectl", "config current-context") => Ok("trabalho\n"),
                ("Ubuntu", "kubectl", "config get-contexts -o name") => Ok("trabalho\nstaging\n"),
                ("Ubuntu", "kubectl", "--context staging get services -A -o json --request-timeout=8s") => Ok("""{"items":[{"metadata":{"name":"fila","namespace":"loja"},"spec":{"type":"ClusterIP","ports":[{"port":5672}]}}]}"""),
                ("Ubuntu", "kubectl", "--context trabalho config view --minify -o jsonpath={.clusters[0].cluster.server}") => Ok("https://10.0.0.1:6443"),
                ("Ubuntu", "kubectl", "--context trabalho get nodes -o json --request-timeout=8s") => Ok("""{"items":[{"status":{"addresses":[{"type":"InternalIP","address":"10.0.0.1"}]}}]}"""),
                ("Ubuntu", "kubectl", "--context trabalho get services -A -o json --request-timeout=8s") => Ok(ServicesJson),
                ("Ubuntu", "kubectl", "--context trabalho get endpointslices -A -o json --request-timeout=8s") => Ok("""{"items":[]}"""),
                ("Ubuntu", "kubectl", "--context trabalho get ingress -A -o json --request-timeout=8s") => Ok("""{"items":[{"metadata":{"name":"site","namespace":"loja"},"spec":{"rules":[{"host":"loja.exemplo.com.br"}]},"status":{"loadBalancer":{"ingress":[{"ip":"10.0.0.50"}]}}}]}"""),
                ("Ubuntu", "docker", _) => new CommandResult(1, "", "Cannot connect to the Docker daemon at unix:///var/run/docker.sock.", false),
                _ => new CommandResult(-1, "", "not installed", false),
            });
        }
    }
}
