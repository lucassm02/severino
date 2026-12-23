using Severino.Core.Configuration;
using Severino.Core.Discovery;

namespace Severino.Tests.Discovery;

/// <summary>kubectl and docker output, in the shapes they really print, with made-up names.</summary>
public sealed class DiscoveryParsingTests
{
    private const string Services = """
        {
          "apiVersion": "v1", "kind": "List",
          "items": [
            { "kind": "Service", "metadata": { "name": "pedidos", "namespace": "loja" },
              "spec": { "type": "NodePort", "ports": [ { "port": 80, "protocol": "TCP", "nodePort": 32001 }, { "port": 9000, "protocol": "UDP", "nodePort": 32002 } ] } },
            { "kind": "Service", "metadata": { "name": "postgres", "namespace": "dados" },
              "spec": { "type": "NodePort", "ports": [ { "port": 5432, "protocol": "TCP", "nodePort": 30711 } ] } },
            { "kind": "Service", "metadata": { "name": "api", "namespace": "loja" },
              "spec": { "type": "LoadBalancer", "ports": [ { "port": 443, "protocol": "TCP", "nodePort": 31443 } ] },
              "status": { "loadBalancer": { "ingress": [ { "ip": "10.0.0.50" } ] } } },
            { "kind": "Service", "metadata": { "name": "ingress", "namespace": "ingress-nginx" },
              "spec": { "type": "ClusterIP", "externalIPs": ["10.0.0.10"], "ports": [ { "port": 80, "protocol": "TCP" } ] } },
            { "kind": "Service", "metadata": { "name": "interno", "namespace": "loja" },
              "spec": { "type": "ClusterIP", "ports": [ { "port": 8080, "protocol": "TCP" } ] } },
            { "kind": "Service", "metadata": { "name": "fora", "namespace": "loja" },
              "spec": { "type": "ExternalName", "externalName": "exemplo.com" } }
          ]
        }
        """;

    private const string Nodes = """
        { "kind": "List", "items": [
          { "metadata": { "name": "master" }, "status": { "addresses": [ { "type": "Hostname", "address": "master" }, { "type": "InternalIP", "address": "10.0.0.1" } ] } },
          { "metadata": { "name": "node1" }, "status": { "addresses": [ { "type": "InternalIP", "address": "10.0.0.2" } ] } }
        ] }
        """;

    private const string Slices = """
        { "kind": "List", "items": [
          { "metadata": { "namespace": "loja", "labels": { "kubernetes.io/service-name": "pedidos" } },
            "endpoints": [ { "conditions": { "ready": false } }, { "conditions": { "ready": true } } ] },
          { "metadata": { "namespace": "dados", "labels": { "kubernetes.io/service-name": "postgres" } },
            "endpoints": [ { "conditions": { "ready": false } } ] },
          { "metadata": { "namespace": "loja", "labels": { "kubernetes.io/service-name": "api" } }, "endpoints": null }
        ] }
        """;

    private static DiscoveredService Find(IEnumerable<DiscoveredService> services, string name) => services.Single(s => s.Name == name);

    [Fact]
    public void Each_kubernetes_type_gets_its_destination()
    {
        var services = KubernetesDiscovery.Services(Services, "10.0.0.1", ready: null);

        Assert.Equal([new ServicePort { Port = 80, TargetHost = "10.0.0.1", TargetPort = 32001 }], Find(services, "pedidos").Ports); // UDP left out
        Assert.Equal("NodePort", Find(services, "pedidos").Kind);
        Assert.Equal([new ServicePort { Port = 443, TargetHost = "10.0.0.50", TargetPort = 443 }], Find(services, "api").Ports);
        Assert.Equal([new ServicePort { Port = 80, TargetHost = "10.0.0.10", TargetPort = 80 }], Find(services, "ingress").Ports);
        Assert.Equal("externalIPs", Find(services, "ingress").Kind);
        Assert.False(Find(services, "interno").CanImport);
        Assert.StartsWith("Só ClusterIP", Find(services, "interno").Unreachable);
        Assert.StartsWith("ExternalName", Find(services, "fora").Unreachable);
    }

    private const string IngressesJson = """
        { "kind": "List", "items": [
          { "metadata": { "name": "loja", "namespace": "loja" },
            "spec": { "rules": [ { "host": "Loja.Exemplo.com.br", "http": {} }, { "http": {} } ] },
            "status": { "loadBalancer": {} } },
          { "metadata": { "name": "api", "namespace": "loja" },
            "spec": { "rules": [ { "host": "loja.exemplo.com.br" }, { "host": "*.lojas.exemplo.com.br" } ] } }
        ] }
        """;

    [Fact]
    public void Ingress_hosts_are_read_once_each_with_their_ingresses()
    {
        var hosts = KubernetesDiscovery.Ingresses(IngressesJson);

        Assert.Equal(["*.lojas.exemplo.com.br", "loja.exemplo.com.br"], hosts.Select(h => h.Host));
        Assert.Equal(["loja/loja", "loja/api"], hosts[1].Ingresses);
    }

    [Fact]
    public void The_ingress_controller_is_found_by_its_status_or_its_service()
    {
        static IReadOnlyList<string> Targets(IReadOnlyList<IngressHost> hosts, IReadOnlyList<DiscoveredService> services) =>
            [.. KubernetesDiscovery.IngressTargets(hosts[0], hosts, services).Select(KubernetesDiscovery.IngressUrl)];

        var services = KubernetesDiscovery.Services(Services, "10.0.0.1", null);
        var withController = services.Append(Find(services, "ingress") with { Name = "ingress-nginx-controller" }).ToList();

        Assert.Equal(["http://10.0.0.10:80"], Targets(KubernetesDiscovery.Ingresses(IngressesJson), withController));
        Assert.Equal(["http://10.0.0.99:80"], Targets([new IngressHost("a.exemplo.com", ["x/y"], "10.0.0.99")], []));
        Assert.Equal(["https://10.0.0.99:443"], Targets([new IngressHost("a.exemplo.com", ["x/y"], "10.0.0.99", Tls: true)], []));
        Assert.Empty(Targets(KubernetesDiscovery.Ingresses(IngressesJson), []));
    }

    [Fact]
    public void Kubernetes_names_come_in_four_variants()
    {
        Assert.Equal(["postgres", "postgres.dados", "postgres.dados.svc", "postgres.dados.svc.cluster.local"],
            Find(KubernetesDiscovery.Services(Services, "10.0.0.1", null), "postgres").Names);
    }

    [Fact]
    public void Without_a_node_nodeports_cannot_be_reached()
    {
        var pedidos = Find(KubernetesDiscovery.Services(Services, nodeAddress: null, ready: null), "pedidos");

        Assert.False(pedidos.CanImport);
        Assert.True(pedidos.CanForward);
        Assert.Equal("Escolha um nó para usar a NodePort.", pedidos.Unreachable);
    }

    [Fact]
    public void Nodes_and_ready_pods_are_read()
    {
        Assert.Equal(["10.0.0.1", "10.0.0.2"], KubernetesDiscovery.NodeAddresses(Nodes));

        var ready = KubernetesDiscovery.ReadyServices(Slices);
        Assert.Equal(["loja/pedidos"], ready);
        var services = KubernetesDiscovery.Services(Services, "10.0.0.1", ready);
        Assert.True(Find(services, "pedidos").Ready);
        Assert.False(Find(services, "postgres").Ready);
    }

    [Theory]
    [InlineData("https://192.168.203.100:6443", "192.168.203.100")]
    [InlineData("https://k8s.empresa.local:6443\n", "k8s.empresa.local")]
    [InlineData("", null)]
    public void Api_server_host(string url, string? host)
    {
        Assert.Equal(host, KubernetesDiscovery.ServerHost(url));
    }

    private const string DockerPs = """
        {"ID":"aaa","Names":"loja-api-1","Ports":"0.0.0.0:24600->4000/tcp, [::]:24600->4000/tcp","Labels":"com.docker.compose.project=loja,com.docker.compose.service=api,com.docker.compose.project.config_files=/a/compose.yml,/a/compose.override.yml","State":"running"}
        {"ID":"bbb","Names":"cache","Ports":"6379/tcp","Labels":"","State":"running"}
        {"ID":"ccc","Names":"faixa","Ports":"127.0.0.1:8000-8001->80-81/tcp, 0.0.0.0:5353->53/udp","Labels":"","State":"running"}
        {"ID":"ddd","Names":"meu_container","Ports":"0.0.0.0:9000->9000/tcp","Labels":"","State":"running"}
        """;

    [Fact]
    public void Compose_containers_are_named_after_their_service()
    {
        var api = Find(DockerDiscovery.Containers(DockerPs), "api");

        Assert.Equal("loja", api.Namespace);
        Assert.Equal(["api", "api.loja", "loja-api-1"], api.Names);
        Assert.Equal(["api.loja"], api.NamesIn([NameForm.Qualified]));
        Assert.Equal(["api", "loja-api-1"], api.NamesIn([NameForm.Short, NameForm.Full]));
        Assert.Equal(["cache"], Find(DockerDiscovery.Containers(DockerPs), "cache").NamesIn([NameForm.Qualified])); // never without a name
        Assert.Equal([new ServicePort { Port = 4000, TargetHost = "127.0.0.1", TargetPort = 24600 }], api.Ports); // IPv4 and IPv6 once
    }

    [Fact]
    public void Unpublished_ranges_udp_and_bad_names()
    {
        var containers = DockerDiscovery.Containers(DockerPs);

        Assert.Equal("Nenhuma porta publicada no host.", Find(containers, "cache").Unreachable);
        Assert.Equal(
        [
            new ServicePort { Port = 80, TargetHost = "127.0.0.1", TargetPort = 8000 },
            new ServicePort { Port = 81, TargetHost = "127.0.0.1", TargetPort = 8001 },
        ], Find(containers, "faixa").Ports);
        Assert.Equal("O nome do container não serve como nome de host.", Find(containers, "meu_container").Unreachable);
    }

    private static string Inspect(string name, string status, string ports, string bindings = "{}", string labels = "{}", string network = "bridge", string extra = "") =>
        $$"""{ "Name":"/{{name}}", "State":{"Status":"{{status}}"{{extra}} }, "Config":{ "Labels":{{labels}} ,"ExposedPorts":{"9000/tcp":{ } } },"HostConfig":{"NetworkMode":"{{network}}","PortBindings":{{bindings}} },"NetworkSettings":{"Ports":{{ports}} } }""";

    private static string Compose(string project, string service, int number = 1, string oneOff = "False") =>
        $$"""{"com.docker.compose.project":"{{project}}","com.docker.compose.service":"{{service}}","com.docker.compose.container-number":"{{number}}","com.docker.compose.oneoff":"{{oneOff}}"}""";

    [Fact]
    public void Replicas_are_one_service_and_one_off_runs_are_none()
    {
        var web = Assert.Single(DockerDiscovery.Inspected($"""
            [
              {Inspect("loja-web-3", "running", """{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"5003"}]}""", labels: Compose("loja", "web", 3))},
              {Inspect("loja-web-2", "running", """{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"5002"}]}""", labels: Compose("loja", "web", 2))},
              {Inspect("loja-web-1", "exited", "{}", labels: Compose("loja", "web", 1))},
              {Inspect("loja-web-run-1", "running", "{}", labels: Compose("loja", "web", 1, "True"))}
            ]
            """));

        Assert.Equal(["web", "web.loja", "loja-web-2"], web.Names);
        Assert.Equal(5002, web.Ports.Single().TargetPort);
        Assert.Equal("2 réplicas: as chamadas vão para loja-web-2.", web.Note);
        Assert.Equal([80], web.HttpPorts);
    }

    [Fact]
    public void Stopped_containers_come_with_the_ports_they_will_have()
    {
        var found = DockerDiscovery.Inspected($"""
            [
              {Inspect("fixa", "exited", "{}", """{"5432/tcp":[{"HostIp":"","HostPort":"15432"}]}""")},
              {Inspect("sorteada", "exited", "{}", """{"5432/tcp":[{"HostIp":"","HostPort":""}]}""")},
              {Inspect("lixo", "exited", "{}")}
            ]
            """);

        Assert.Equal(["fixa", "sorteada"], found.Select(f => f.Name)); // one that never published a port is left out
        Assert.All(found, f => Assert.True(f.Stopped));
        Assert.Equal(new ServicePort { Port = 5432, TargetHost = "127.0.0.1", TargetPort = 15432 }, found[0].Ports.Single());
        Assert.StartsWith("Parado: o Docker só escolhe", found[1].Unreachable);
    }

    [Fact]
    public void Each_published_address_is_kept_and_a_remote_engine_answers_on_its_machine()
    {
        const string ports = """{"80/tcp":[{"HostIp":"::","HostPort":"8080"},{"HostIp":"0.0.0.0","HostPort":"8080"}],"81/tcp":[{"HostIp":"192.168.0.9","HostPort":"81"}],"82/tcp":[{"HostIp":"127.0.0.1","HostPort":"82"}],"53/udp":[{"HostIp":"0.0.0.0","HostPort":"53"}]}""";
        IEnumerable<string> Hosts(string host) => DockerDiscovery.Inspected("[" + Inspect("a", "running", ports) + "]", host).Single().Ports.Select(p => p.TargetHost);

        Assert.Equal(["127.0.0.1", "192.168.0.9", "127.0.0.1"], Hosts("127.0.0.1"));
        Assert.Equal(["servidor", "192.168.0.9"], Hosts("servidor"));

        var hostNetwork = DockerDiscovery.Inspected("[" + Inspect("b", "running", "{}", network: "host") + "]").Single();
        Assert.Equal(new ServicePort { Port = 9000, TargetHost = "127.0.0.1", TargetPort = 9000 }, hostNetwork.Ports.Single());
        var sick = DockerDiscovery.Inspected("[" + Inspect("c", "running", ports, extra: ""","Health":{"Status":"unhealthy"}""") + "]").Single();
        Assert.Contains("healthcheck", sick.Note);
    }

    [Theory]
    [InlineData("unix:///var/run/docker.sock", "127.0.0.1")]
    [InlineData("npipe:////./pipe/docker_engine", "127.0.0.1")]
    [InlineData("tcp://localhost:2375", "127.0.0.1")]
    [InlineData("tcp://10.0.0.5:2376", "10.0.0.5")]
    [InlineData("ssh://eu@servidor", "servidor")]
    [InlineData("", "127.0.0.1")]
    public void Docker_endpoints_say_which_machine_answers(string endpoint, string host) => Assert.Equal(host, DockerDiscovery.HostOf(endpoint));

    [Theory]
    [InlineData("""{"port":9999,"appProtocol":"http"}""", true)]
    [InlineData("""{"port":80,"appProtocol":"kubernetes.io/h2c"}""", false)]
    [InlineData("""{"port":9999,"name":"http-web"}""", true)]
    [InlineData("""{"port":8080,"name":"grpc"}""", false)]
    [InlineData("""{"port":80,"name":"http2"}""", false)]
    [InlineData("""{"port":8080}""", true)]
    [InlineData("""{"port":80,"name":"web"}""", true)]
    [InlineData("""{"port":5432}""", false)]
    public void Http_is_only_a_hint_and_never_grpc(string port, bool http)
    {
        var service = Assert.Single(KubernetesDiscovery.Services($$"""{"items":[{"metadata":{"name":"a","namespace":"n"},"spec":{"ports":[{{port}}] } }]}""", "10.0.0.1", null));

        Assert.Equal(http, service.HttpPorts is { Count: 1 });
        Assert.All(service.Ports, p => Assert.False(p.Http));
    }

    [Fact]
    public void Pasted_output_is_recognized()
    {
        Assert.All(ServiceDiscovery.FromPaste(Services, "10.0.0.1")!, s => Assert.False(s.CanForward)); // no kubectl to run
        Assert.Single(ServiceDiscovery.FromPaste("[" + Inspect("a", "running", """{"80/tcp":[{"HostIp":"","HostPort":"8080"}]}""") + "]", null)!);
        Assert.Equal(6, ServiceDiscovery.FromPaste(Services, "10.0.0.1")!.Count);
        Assert.False(Find(ServiceDiscovery.FromPaste(Services, " ")!, "pedidos").CanImport);
        Assert.Equal(4, ServiceDiscovery.FromPaste("\n" + DockerPs, null)!.Count);
        Assert.Null(ServiceDiscovery.FromPaste("NAME   TYPE   CLUSTER-IP", null)); // the table, not -o json
        Assert.Null(ServiceDiscovery.FromPaste("{ \"kind\": \"Service\", quebrado", null));
    }
}
