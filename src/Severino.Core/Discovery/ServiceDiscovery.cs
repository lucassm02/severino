using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using Severino.Core.Configuration;
using Severino.Core.Resources;

namespace Severino.Core.Discovery;

/// <param name="Context">The kubectl context the services came from.</param>
/// <param name="Nodes">Node internal IPs; any of them answers any NodePort.</param>
/// <param name="Node">The node used for NodePorts: the API server's host when it is a node, else the first.</param>
/// <param name="Ingresses">The Ingress hosts, which can become web routes to the controller.</param>
/// <param name="Contexts">Every context kubectl has there, to choose from; empty when not asked.</param>
public sealed record KubernetesResult(string Context, IReadOnlyList<string> Nodes, string? Node, IReadOnlyList<DiscoveredService> Services, string? Error = null,
    IReadOnlyList<IngressHost>? Ingresses = null, IReadOnlyList<string>? Contexts = null)
{
    public static KubernetesResult Failed(string error) => new("", [], null, [], error);

    public IReadOnlyList<IngressHost> IngressHosts => Ingresses ?? [];

    public IReadOnlyList<string> AllContexts => Contexts ?? [];
}

/// <param name="Engine">Docker's engine ID, which tells one engine from another wherever it is asked from.</param>
/// <param name="Context">The docker context that was asked; empty when docker has none to choose from.</param>
/// <param name="Contexts">Every docker context there; empty when not asked.</param>
public sealed record DockerResult(string Engine, IReadOnlyList<DiscoveredService> Containers, string? Error = null,
    string Context = "", IReadOnlyList<DockerContext>? Contexts = null)
{
    public static DockerResult Failed(string error) => new("", [], error);

    public IReadOnlyList<DockerContext> AllContexts => Contexts ?? [];
}

/// <summary>
/// Finds services with the tools already on the machine: kubectl and docker, on Windows or
/// inside a running WSL distro. Read-only: every command only lists.
/// </summary>
/// <param name="probe">
/// Whether a TCP port answers from Windows, asked before offering it; null takes every one as
/// answering. See <see cref="OpensAsync"/>.
/// </param>
public sealed class ServiceDiscovery(ICommandRunner runner, Func<string, int, CancellationToken, Task<bool>>? probe = null)
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Windows, then every running distro. Stopped distros are left alone: listing must not start them.</summary>
    public async Task<IReadOnlyList<CommandSource>> SourcesAsync(CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(CommandSource.Windows, "wsl.exe", ["--list", "--running", "--quiet"], cancellationToken);
        var distros = result.Succeeded ? ParseDistros(result.Output) : [];
        return [CommandSource.Windows, .. distros.Select(CommandSource.Wsl)];
    }

    /// <summary>
    /// Whether asking <paramref name="source"/> is free of side effects: Windows, or a distro that
    /// is running. Any command sent to a stopped distro starts it.
    /// </summary>
    public async Task<bool> IsRunningAsync(CommandSource source, CancellationToken cancellationToken) =>
        !source.IsWsl || (await SourcesAsync(cancellationToken)).Any(s => string.Equals(s.Distro, source.Distro, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every installed distro, running or not, except Docker Desktop's.</summary>
    public async Task<IReadOnlyList<string>> InstalledDistrosAsync(CancellationToken cancellationToken)
    {
        var all = await runner.RunAsync(CommandSource.Windows, "wsl.exe", ["--list", "--quiet"], cancellationToken);
        return all.Succeeded ? ParseDistros(all.Output) : [];
    }

    /// <summary>Installed distros that are not running: offered apart, since asking them starts them.</summary>
    public async Task<IReadOnlyList<CommandSource>> StoppedSourcesAsync(CancellationToken cancellationToken)
    {
        var all = await runner.RunAsync(CommandSource.Windows, "wsl.exe", ["--list", "--quiet"], cancellationToken);
        var running = await runner.RunAsync(CommandSource.Windows, "wsl.exe", ["--list", "--running", "--quiet"], cancellationToken);
        if (!all.Succeeded)
            return [];
        var up = running.Succeeded ? ParseDistros(running.Output) : [];
        return [.. ParseDistros(all.Output).Except(up, StringComparer.OrdinalIgnoreCase).Select(CommandSource.Wsl)];
    }

    public static IReadOnlyList<string> ParseDistros(string output) =>
        // Old wsl.exe versions pad with NULs even in UTF-8 mode.
        [.. output.Replace("\0", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(d => d.Length > 0 && !d.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase))];

    /// <summary>
    /// Everything the import window shows of a cluster: its services, tested from here, and its
    /// Ingress hosts. Every command names the context, so switching it in a terminal changes nothing.
    /// </summary>
    /// <param name="node">The node to use for NodePorts when it is one of the cluster's; else the API server's.</param>
    /// <param name="context">The kubectl context; null for the current one.</param>
    public async Task<KubernetesResult> KubernetesAsync(CommandSource source, CancellationToken cancellationToken, string? node = null, string? context = null)
    {
        var listing = RunAsync(source, "kubectl", ["config", "get-contexts", "-o", "name"], cancellationToken);
        var current = RunAsync(source, "kubectl", ["config", "current-context"], cancellationToken);
        await Task.WhenAll(listing, current);
        var contexts = (await listing).Error is null ? Lines((await listing).Output) : [];
        // Without a current context, the first one is a better start than an error.
        var chosen = context ?? ((await current).Error is null ? (await current).Output.Trim() : contexts.FirstOrDefault());
        if (string.IsNullOrEmpty(chosen))
            return KubernetesResult.Failed((await listing).Error ?? string.Format(Strings.Discovery_NoContext, source));

        var slices = GetAsync(source, chosen, "endpointslices", cancellationToken);
        var ingresses = GetAsync(source, chosen, "ingress", cancellationToken);
        var result = await ClusterAsync(source, chosen, node, slices, cancellationToken) with { Contexts = contexts };
        if (result.Error is not null)
            return result;
        try
        {
            // Without permission to list Ingresses (or none at all), the services still come.
            var hosts = (await ingresses).Error is null ? KubernetesDiscovery.Ingresses((await ingresses).Output) : [];
            var opens = Probe(cancellationToken);
            var tested = Task.WhenAll(result.Services.Select(s => TestAsync(s, opens)));
            var routed = Task.WhenAll(hosts.Select(async host =>
            {
                var targets = KubernetesDiscovery.IngressTargets(host, hosts, result.Services);
                var answers = await Task.WhenAll(targets.Select(t => opens(t.TargetHost, t.TargetPort)));
                var target = targets.Zip(answers).Where(t => t.Second).Select(t => t.First).FirstOrDefault() ?? targets.FirstOrDefault();
                return host with { Target = target is null ? null : KubernetesDiscovery.IngressUrl(target), Answers = answers.Any(a => a) };
            }));
            return result with { Services = await tested, Ingresses = await routed };
        }
        catch (JsonException ex)
        {
            return KubernetesResult.Failed(string.Format(Strings.Discovery_NotJson, "kubectl", ex.Message)) with { Context = chosen, Contexts = contexts };
        }
    }

    /// <summary>Only the services and their destinations, for "Atualizar": fewer commands, and no tests.</summary>
    public Task<KubernetesResult> KubernetesServicesAsync(CommandSource source, string context, string? node, CancellationToken cancellationToken) =>
        ClusterAsync(source, context, node, slices: null, cancellationToken);

    private async Task<KubernetesResult> ClusterAsync(CommandSource source, string context, string? node, Task<(string Output, string? Error)>? slices, CancellationToken cancellationToken)
    {
        // In parallel: each one waits on the cluster.
        var server = RunAsync(source, "kubectl", ["--context", context, "config", "view", "--minify", "-o", "jsonpath={.clusters[0].cluster.server}"], cancellationToken);
        var nodes = GetAsync(source, context, "nodes", cancellationToken);
        var services = GetAsync(source, context, "services", cancellationToken);
        await Task.WhenAll(server, nodes, services);
        if ((await services).Error is { } error)
            return KubernetesResult.Failed(error) with { Context = context };
        try
        {
            var nodeList = (await nodes).Error is null ? KubernetesDiscovery.NodeAddresses((await nodes).Output) : [];
            var apiHost = KubernetesDiscovery.ServerHost((await server).Output);
            var chosen = node is not null && nodeList.Contains(node) ? node
                : nodeList.Contains(apiHost) ? apiHost
                : nodeList.FirstOrDefault();
            var ready = slices is not null && (await slices).Error is null ? KubernetesDiscovery.ReadyServices((await slices).Output) : null;
            return new(context, nodeList, chosen, KubernetesDiscovery.Services((await services).Output, chosen, ready));
        }
        catch (JsonException ex)
        {
            return KubernetesResult.Failed(string.Format(Strings.Discovery_NotJson, "kubectl", ex.Message)) with { Context = context };
        }
    }

    private Task<(string Output, string? Error)> GetAsync(CommandSource source, string context, string resource, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> scope = resource == "nodes" ? [] : ["-A"];
        return RunAsync(source, "kubectl", ["--context", context, "get", resource, .. scope, "-o", "json", "--request-timeout=8s"], cancellationToken);
    }

    /// <summary>
    /// A cluster service with pods ready and no port answering from here goes by a port-forward
    /// instead: the nodes of kind, minikube and most clouds cannot be reached from outside. A
    /// container only gets a note, since nothing else would reach it.
    /// </summary>
    private static async Task<DiscoveredService> TestAsync(DiscoveredService service, Func<string, int, Task<bool>> opens)
    {
        if (!service.CanImport || service.Stopped || service.Ready == false)
            return service;
        var answers = await Task.WhenAll(service.Ports.Select(p => opens(p.TargetHost, p.TargetPort)));
        if (answers.Any(a => a))
            return service;
        var first = service.Ports[0];
        var target = $"{first.TargetHost}:{first.TargetPort}";
        return service.Source == ServiceKind.Kubernetes && service.ClusterPorts is { Count: > 0 }
            ? service with { Ports = [], Note = string.Format(Strings.Discovery_ForwardInstead, target) }
            : service with { Note = string.Format(Strings.Discovery_NoAnswer, target) };
    }

    /// <summary>The probe, asking each address only once.</summary>
    private Func<string, int, Task<bool>> Probe(CancellationToken cancellationToken)
    {
        var asked = new ConcurrentDictionary<(string, int), Lazy<Task<bool>>>();
        return (host, port) => probe is null ? Task.FromResult(true)
            : asked.GetOrAdd((host, port), _ => new(() => probe(host, port, cancellationToken))).Value;
    }

    /// <summary>A TCP connection opens within two seconds; it is closed without sending anything.</summary>
    public static async Task<bool> OpensAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ProbeTimeout);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, limit.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>Everything the import window shows of an engine, its published ports tested from here.</summary>
    /// <param name="context">The docker context; null or empty for the current one.</param>
    public async Task<DockerResult> DockerAsync(CommandSource source, CancellationToken cancellationToken, string? context = null)
    {
        var result = await DockerContainersAsync(source, context, cancellationToken);
        if (result.Error is not null)
            return result;
        var opens = Probe(cancellationToken);
        return result with { Containers = await Task.WhenAll(result.Containers.Select(c => TestAsync(c, opens))) };
    }

    /// <summary>Only the containers, for "Atualizar": no tests.</summary>
    public async Task<DockerResult> DockerContainersAsync(CommandSource source, string? context, CancellationToken cancellationToken)
    {
        // An old docker without contexts, or with another output, still lists its containers.
        var listing = await RunAsync(source, "docker", ["context", "ls", "--format", "json"], cancellationToken);
        IReadOnlyList<DockerContext> contexts = [];
        try
        {
            contexts = listing.Error is null ? DockerDiscovery.Contexts(listing.Output) : [];
        }
        catch (JsonException)
        {
        }
        var chosen = string.IsNullOrEmpty(context) ? contexts.FirstOrDefault(c => c.Current)?.Name ?? "" : context;
        DockerResult Failed(string error) => DockerResult.Failed(error) with { Context = chosen, Contexts = contexts };
        Task<(string Output, string? Error)> Docker(params IReadOnlyList<string> arguments) =>
            RunAsync(source, "docker", chosen.Length > 0 ? ["--context", chosen, .. arguments] : arguments, cancellationToken);

        var engine = await Docker("info", "--format", "{{.ID}}");
        if (engine.Error is { } error)
            return Failed(error);
        var ids = await Docker("ps", "--all", "--quiet");
        if (ids.Error is { } psError)
            return Failed(psError);
        var found = new DockerResult(engine.Output.Trim(), [], Context: chosen, Contexts: contexts);
        if (Lines(ids.Output) is not { Count: > 0 } containers)
            return found;
        var inspected = await Docker(["inspect", "--type", "container", .. containers]);
        try
        {
            // One removed in the meantime makes docker fail, with the others in the output all the same.
            var host = contexts.FirstOrDefault(c => c.Name == chosen)?.Host ?? "127.0.0.1";
            return found with { Containers = DockerDiscovery.Inspected(inspected.Output, host) };
        }
        catch (JsonException ex)
        {
            return Failed(inspected.Error ?? string.Format(Strings.Discovery_NotJson, "docker", ex.Message));
        }
    }

    private static IReadOnlyList<string> Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Pasted output: <c>kubectl get services -A -o json</c> (which needs <paramref name="node"/> for
    /// NodePorts), <c>docker inspect</c> or <c>docker ps --format json</c>. Null when it is none of them.
    /// </summary>
    public static IReadOnlyList<DiscoveredService>? FromPaste(string text, string? node)
    {
        var trimmed = text.Trim();
        try
        {
            // Without a kubectl to run, there is no port-forward to offer.
            if (trimmed.StartsWith('{') && trimmed.Contains("\"kind\"", StringComparison.Ordinal) && trimmed.Contains("\"Service\"", StringComparison.Ordinal))
                return [.. KubernetesDiscovery.Services(trimmed, string.IsNullOrWhiteSpace(node) ? null : node.Trim(), ready: null).Select(s => s with { ClusterPorts = null })];
            if (trimmed.StartsWith('[') && trimmed.Contains("\"NetworkSettings\"", StringComparison.Ordinal))
                return DockerDiscovery.Inspected(trimmed);
            if (trimmed.StartsWith('{') && trimmed.Contains("\"Ports\"", StringComparison.Ordinal) && trimmed.Contains("\"Names\"", StringComparison.Ordinal))
                return DockerDiscovery.Containers(trimmed);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
        }
        return null;
    }

    private async Task<(string Output, string? Error)> RunAsync(CommandSource source, string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(source, program, arguments, cancellationToken);
        if (result.Succeeded)
            return (result.Output, null);
        return (result.Output, Explain(program, source, result));
    }

    /// <summary>What went wrong, in words the user can act on.</summary>
    public static string Explain(string program, CommandSource source, CommandResult result)
    {
        // 124 is Linux's timeout giving up first, inside the distro.
        if (result.TimedOut || (source.IsWsl && result.ExitCode == 124))
            return program == "kubectl"
                ? string.Format(Strings.Discovery_ClusterTimeout, CommandRunner.DefaultTimeout.TotalSeconds.ToString("0"))
                : string.Format(Strings.Discovery_Timeout, program, CommandRunner.DefaultTimeout.TotalSeconds.ToString("0"));
        var message = result.Error.Trim();
        var lastLine = message.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
        bool Says(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
        // bash says "command not found" with 127; a missing exe on Windows never starts (-1).
        if (result.ExitCode is 127 or -1)
            return string.Format(Strings.Discovery_NotInstalled, program, source);
        if (program == "docker" && Says("permission denied"))
            return string.Format(Strings.Discovery_DockerPermission, source);
        if (program == "docker" && (Says("Cannot connect to the Docker daemon") || Says("failed to connect to the docker API")))
            return string.Format(Strings.Discovery_DockerNotRunning, source);
        if (program == "kubectl" && Says("context was not found") || program == "docker" && Says("context not found"))
            return string.Format(Strings.Discovery_ContextGone, program, source);
        if (program == "kubectl" && (Says("Unauthorized") || Says("must be logged in") || Says("provide credentials") || Says("getting credentials")))
            return Strings.Discovery_Unauthorized;
        if (program == "kubectl" && Says("Forbidden"))
            return Strings.Discovery_Forbidden;
        if (program == "kubectl" && (Says("was refused") || Says("Unable to connect to the server") || Says("no route to host")))
            return string.Format(Strings.Discovery_ClusterUnreachable, lastLine);
        return string.IsNullOrEmpty(lastLine) ? string.Format(Strings.Discovery_ExitCode, program, result.ExitCode) : lastLine;
    }
}
