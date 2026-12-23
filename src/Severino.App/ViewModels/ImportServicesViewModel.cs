using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Severino.App.Resources;
using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Routes;

namespace Severino.App.ViewModels;

/// <summary>Where to look: Windows, a WSL distro, or text pasted by hand.</summary>
/// <param name="Source">Null for the paste option.</param>
/// <param name="Stopped">A distro that is not running; looking starts it.</param>
public sealed record SourceOption(CommandSource? Source, bool Stopped = false)
{
    public bool IsPaste => Source is null;

    public string Label => Source is null ? Strings.Import_PasteSource
        : Stopped ? string.Format(Strings.Import_StoppedDistro, Source)
        : Source.ToString();

    public override string ToString() => Label;
}

/// <summary>What one source answered, kept so switching back does not ask again.</summary>
public sealed record SourceScan(KubernetesResult? Kubernetes, DockerResult? Docker);

/// <summary>A choice in a list, with its text for the person.</summary>
public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public enum ImportFilter
{
    All,
    NotImported,
    Imported,
}

/// <summary>The "Importar serviços" window.</summary>
public sealed partial class ImportServicesViewModel : ObservableObject
{
    public static string AllNamespaces => Strings.Import_AllNamespaces;

    private readonly ServiceDiscovery _discovery;
    private readonly ServiceRouteService _services;
    private readonly ConfigService _config;
    private readonly Dictionary<SourceOption, SourceScan> _scans = [];
    private List<CandidateItemViewModel> _all = [];
    private CancellationTokenSource? _loading;
    private bool _batch;
    private readonly IReadOnlyList<Core.Dns.DnsDestination> _destinations;
    private readonly RouteService? _routes;

    /// <summary>The Ingress hosts of the cluster: each one marked becomes a web route to the controller.</summary>
    public ObservableCollection<IngressItemViewModel> Ingresses { get; } = [];

    private IReadOnlyList<IngressHost> _ingressHosts = [];

    /// <summary>The web routes made from Ingress hosts by the import.</summary>
    public IReadOnlyList<string> IngressRoutes { get; private set; } = [];

    private void SetIngresses(IReadOnlyList<IngressHost> hosts)
    {
        var marked = Ingresses.Where(i => i.IsSelected).Select(i => i.Host).ToHashSet(StringComparer.Ordinal);
        _ingressHosts = hosts;
        Ingresses.Clear();
        foreach (var host in _routes is null ? [] : hosts)
        {
            var conflict = host.Target is null ? Strings.Import_NoIngressController
                : _routes!.Validate(new RouteEntry { Domain = host.Host, Target = host.Target, Environment = ChosenEnvironment }) is { IsValid: false } errors ? errors.Domain ?? errors.Target
                : null;
            Ingresses.Add(new IngressItemViewModel(host, conflict, () => UpdatePlan()) { IsSelected = conflict is null && marked.Contains(host.Host) });
        }
    }

    /// <summary>DNS name → node IP, for the nodes the hosts has a name for.</summary>
    private Dictionary<string, string> _nodeNames = [];

    /// <summary>The node the person picked last, by IP or by name; kept across reloads.</summary>
    private string? _nodeChoice;

    public ImportServicesViewModel(ServiceDiscovery discovery, ServiceRouteService services, ConfigService config,
        IReadOnlyList<Core.Dns.DnsDestination>? destinations = null, RouteService? routes = null, ServiceOrigin? start = null)
    {
        _start = start;
        _discovery = discovery;
        _services = services;
        _config = config;
        _destinations = destinations ?? [];
        _routes = routes;
        UseKubernetes = config.Current.State.ImportKubernetes;
        UseDocker = config.Current.State.ImportDocker;
        EnvironmentSuggestions = services.EnvironmentNames;
        SelectedNewServices = NewServicesChoices[0];
        SelectedFilter = Filters[0];
        _toolsReady = true;
    }

    /// <summary>
    /// The environment the imported services and routes go into; empty for always on. Names only
    /// clash with those of the same environment or of none.
    /// </summary>
    [ObservableProperty]
    public partial string Environment { get; set; } = "";

    public IReadOnlyList<string> EnvironmentSuggestions { get; }

    // An emptied ComboBox may write null.
    private string ChosenEnvironment => (Environment ?? "").Trim();

    partial void OnEnvironmentChanged(string value)
    {
        SetIngresses(_ingressHosts);
        UpdatePlan();
        // What is imported already depends on the environment.
        ApplyFilter();
    }

    /// <summary>The source to open on, with what is new there already marked; null for the first with something to import.</summary>
    private readonly ServiceOrigin? _start;

    /// <summary><c>pedidos</c>.</summary>
    [ObservableProperty]
    public partial bool ShortNames { get; set; } = true;

    /// <summary><c>pedidos.loja</c>.</summary>
    [ObservableProperty]
    public partial bool QualifiedNames { get; set; } = true;

    /// <summary><c>pedidos.loja.svc.cluster.local</c>, or the container's name.</summary>
    [ObservableProperty]
    public partial bool FullNames { get; set; } = true;

    partial void OnShortNamesChanged(bool value) => OnChoiceChanged();

    partial void OnQualifiedNamesChanged(bool value) => OnChoiceChanged();

    partial void OnFullNamesChanged(bool value) => OnChoiceChanged();

    private void OnChoiceChanged()
    {
        if (!_batch)
            UpdatePlan();
    }

    /// <summary>Off by default: a gRPC server on a port that only looks like HTTP would stop working.</summary>
    [ObservableProperty]
    public partial bool MarkHttp { get; set; }

    /// <summary>Some service found has a port that looks like HTTP.</summary>
    [ObservableProperty]
    public partial bool HasHttpPorts { get; set; }

    public IReadOnlyList<Choice<NewServices>> NewServicesChoices { get; } = NewServicesOptions();

    public static IReadOnlyList<Choice<NewServices>> NewServicesOptions() =>
    [
        new(NewServices.Suggest, Strings.Source_NewSuggest),
        new(NewServices.Add, Strings.Source_NewAdd),
        new(NewServices.Ignore, Strings.Source_NewIgnore),
    ];

    [ObservableProperty]
    public partial Choice<NewServices>? SelectedNewServices { get; set; }

    private IReadOnlyList<NameForm> NameForms =>
        [.. new[] { (ShortNames, NameForm.Short), (QualifiedNames, NameForm.Qualified), (FullNames, NameForm.Full) }.Where(f => f.Item1).Select(f => f.Item2)];

    private ImportChoices Choices => new(ChosenEnvironment, NameForms is { Count: > 0 } forms ? forms : null, MarkHttp);

    /// <summary>The choices of last time for the source on screen, once each time another one shows up.</summary>
    private void ShowChoicesOf(IReadOnlyList<ServiceOrigin> origins)
    {
        var key = string.Join('\n', origins.Select(ServiceRefresher.Key));
        if (key == _choicesOf)
            return;
        _choicesOf = key;
        if (origins.Select(_services.SourceOf).FirstOrDefault(s => _config.Current.Sources.Contains(s) || s.Environment.Length > 0) is not { } source)
            return;
        _batch = true;
        ShortNames = source.Names.Contains(NameForm.Short);
        QualifiedNames = source.Names.Contains(NameForm.Qualified);
        FullNames = source.Names.Contains(NameForm.Full);
        SelectedNewServices = NewServicesChoices.First(c => c.Value == source.NewServices);
        _batch = false;
        Environment = source.Environment;
    }

    private string _choicesOf = "";
    /// <summary>False while the constructor reads the saved choice, so reading it does not save half of it.</summary>
    private readonly bool _toolsReady;

    /// <summary>Ask kubectl, and show what it found. Off, a slow or absent cluster costs nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoTool))]
    public partial bool UseKubernetes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoTool))]
    public partial bool UseDocker { get; set; }

    public bool NoTool => !UseKubernetes && !UseDocker;

    partial void OnUseKubernetesChanged(bool value) => OnToolChanged();

    partial void OnUseDockerChanged(bool value) => OnToolChanged();

    /// <summary>Remembers the choice, asks the tool just turned on if it was not asked yet, and filters the list.</summary>
    private void OnToolChanged()
    {
        if (!_toolsReady)
            return;
        _config.Update(c => c with { State = c.State with { ImportKubernetes = UseKubernetes, ImportDocker = UseDocker } });
        if (SelectedSource is not { IsPaste: false } source)
            return;
        _scans.TryGetValue(source, out var scan);
        var kubernetes = UseKubernetes && scan?.Kubernetes is null;
        var docker = UseDocker && scan?.Docker is null;
        if (kubernetes || docker)
            _ = LoadAsync(source, kubernetes, docker, SelectedNode);
        else
            ShowScan(scan);
    }

    /// <summary>The kubectl contexts of the source on screen.</summary>
    public ObservableCollection<string> KubernetesContexts { get; } = [];

    [ObservableProperty]
    public partial string? SelectedKubernetesContext { get; set; }

    public bool HasKubernetesContexts => UseKubernetes && KubernetesContexts.Count > 1;

    /// <summary>The docker contexts of the source on screen.</summary>
    public ObservableCollection<string> DockerContexts { get; } = [];

    [ObservableProperty]
    public partial string? SelectedDockerContext { get; set; }

    public bool HasDockerContexts => UseDocker && DockerContexts.Count > 1;

    partial void OnSelectedKubernetesContextChanged(string? value)
    {
        if (!_batch && value is not null && SelectedSource is { IsPaste: false } source)
            _ = LoadAsync(source, kubernetes: true, docker: false, kubernetesContext: value);
    }

    partial void OnSelectedDockerContextChanged(string? value)
    {
        if (!_batch && value is not null && SelectedSource is { IsPaste: false } source)
            _ = LoadAsync(source, kubernetes: false, docker: true, dockerContext: value);
    }

    public ObservableCollection<SourceOption> Sources { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPaste), nameof(IsDiscovery))]
    public partial SourceOption? SelectedSource { get; set; }

    public bool IsPaste => SelectedSource?.IsPaste == true;
    public bool IsDiscovery => SelectedSource is { IsPaste: false };

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>"Kubernetes · contexto · 119 services, 111 com acesso de fora", or why it failed.</summary>
    [ObservableProperty]
    public partial string? KubernetesStatus { get; set; }

    [ObservableProperty]
    public partial bool KubernetesFailed { get; set; }

    [ObservableProperty]
    public partial string? DockerStatus { get; set; }

    [ObservableProperty]
    public partial bool DockerFailed { get; set; }

    /// <summary>Node IPs: any of them answers any NodePort.</summary>
    public ObservableCollection<string> Nodes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNodes))]
    public partial string? SelectedNode { get; set; }

    public bool HasNodes => Nodes.Count > 1;

    [ObservableProperty]
    public partial string PasteText { get; set; } = "";

    [ObservableProperty]
    public partial string PasteNode { get; set; } = "";

    [ObservableProperty]
    public partial string? PasteError { get; set; }

    public ObservableCollection<CandidateItemViewModel> Visible { get; } = [];

    public ObservableCollection<string> Namespaces { get; } = [AllNamespaces];

    [ObservableProperty]
    public partial string Search { get; set; } = "";

    [ObservableProperty]
    public partial string SelectedNamespace { get; set; } = AllNamespaces;

    public IReadOnlyList<Choice<ImportFilter>> Filters { get; } =
    [
        new(ImportFilter.All, Strings.Import_FilterAll),
        new(ImportFilter.NotImported, Strings.Import_FilterNotImported),
        new(ImportFilter.Imported, Strings.Import_FilterImported),
    ];

    [ObservableProperty]
    public partial Choice<ImportFilter>? SelectedFilter { get; set; }

    partial void OnSelectedFilterChanged(Choice<ImportFilter>? value) => ApplyFilter();

    /// <summary>What the list shows: a header for each namespace or project, and its services unless it is folded.</summary>
    public ObservableCollection<object> Rows { get; } = [];

    /// <summary>The cluster's own services start folded: they are rarely what one came for.</summary>
    private readonly HashSet<string> _folded = new(StringComparer.Ordinal) { FoldKey(ServiceKind.Kubernetes, "kube-system") };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ImportLabel), nameof(HasCandidates))]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    public partial int SelectedCount { get; set; }

    public string ImportLabel => SelectedCount == 0 ? Strings.Common_Import : string.Format(Strings.Import_ImportOne, SelectedCount);

    public bool HasCandidates => _all.Count > 0;

    /// <summary>"3 de 119 marcados · 2 mostrando".</summary>
    [ObservableProperty]
    public partial string ListSummary { get; set; } = "";

    /// <summary>What the import did, once it ran.</summary>
    public IReadOnlyList<PlannedService>? Result { get; private set; }

    public event EventHandler<bool>? CloseRequested;

    /// <summary>Lists the sources and asks every running one, then shows the first with something to import.</summary>
    public async Task InitializeAsync()
    {
        IsLoading = true;
        var running = await _discovery.SourcesAsync(CancellationToken.None);
        var stopped = await _discovery.StoppedSourcesAsync(CancellationToken.None);
        foreach (var source in running)
            Sources.Add(new SourceOption(source));
        foreach (var source in stopped)
            Sources.Add(new SourceOption(source, Stopped: true));
        Sources.Add(new SourceOption(null));

        // Opened on a source: only its place is asked, with its context.
        var startPlace = _start is null ? null : Sources.FirstOrDefault(s => s.Source?.Id == _start.Source);
        if (_start is { Kind: ServiceKind.Kubernetes } && !UseKubernetes)
            UseKubernetes = true;
        if (_start is { Kind: ServiceKind.Docker } && !UseDocker)
            UseDocker = true;
        var scans = await Task.WhenAll(Sources.Where(s => s is { IsPaste: false, Stopped: false } && (startPlace is null || s == startPlace))
            .Select(async s => (Option: s, Scan: await ScanAsync(s.Source!, null, UseKubernetes, UseDocker, previous: null,
                kubernetesContext: s == startPlace && _start!.Kind == ServiceKind.Kubernetes ? _start.Context : null,
                dockerContext: s == startPlace && _start!.Kind == ServiceKind.Docker ? _services.SourceOf(_start).DockerContext : null))));
        foreach (var (option, scan) in scans)
            _scans[option] = scan;
        IsLoading = false;

        var best = startPlace ?? scans.FirstOrDefault(s => Count(s.Scan) > 0).Option ?? Sources[0];
        SelectedSource = best;
        if (_start is not null)
            MarkNew(_start);
    }

    /// <summary>Marks what the source has of new, for the person to confirm.</summary>
    private void MarkNew(ServiceOrigin origin)
    {
        var fresh = _services.NewIn(origin, [.. _all.Where(i => ServiceImport.SameSource(i.Candidate.Origin, origin)).Select(i => i.Candidate.Service)])
            .Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        if (fresh.Count == 0)
            return;
        Mark(_all.Where(i => ServiceImport.SameSource(i.Candidate.Origin, origin) && fresh.Contains(i.Candidate.Service.Id)), true);
        SelectedFilter = Filters.First(f => f.Value == ImportFilter.NotImported);
    }

    private int Count(SourceScan scan) =>
        (UseKubernetes ? scan.Kubernetes?.Services.Count ?? 0 : 0) + (UseDocker ? scan.Docker?.Containers.Count ?? 0 : 0);

    partial void OnSelectedSourceChanged(SourceOption? value)
    {
        if (value is null || value.IsPaste)
        {
            ShowScan(null);
            return;
        }
        _scans.TryGetValue(value, out var scan);
        var kubernetes = UseKubernetes && scan?.Kubernetes is null;
        var docker = UseDocker && scan?.Docker is null;
        if (kubernetes || docker)
            _ = LoadAsync(value, kubernetes, docker);
        else
            ShowScan(scan);
    }

    partial void OnSelectedNodeChanged(string? value)
    {
        if (_batch || value is null)
            return;
        _nodeChoice = value;
        if (SelectedSource is not { IsPaste: false } source || !_scans.TryGetValue(source, out var scan) || scan.Kubernetes is not { } kubernetes)
            return;
        // Picking another node points every NodePort at it: ask again with its IP. The same node
        // by its DNS name only changes how the destinations are written.
        var address = _nodeNames.GetValueOrDefault(value, value);
        if (kubernetes.Node != address)
            _ = LoadAsync(source, kubernetes: true, docker: false, address);
        else
            ShowScan(scan);
    }

    [RelayCommand]
    private Task ReloadAsync() =>
        SelectedSource is { IsPaste: false } source ? LoadAsync(source, UseKubernetes, UseDocker, SelectedNode) : Task.CompletedTask;

    /// <summary>
    /// Asks the given tools of the source again; the other tool's answer, if any, stays. Without a
    /// context, each tool stays on the one it was asked with last.
    /// </summary>
    private async Task LoadAsync(SourceOption option, bool kubernetes, bool docker, string? node = null, string? kubernetesContext = null, string? dockerContext = null)
    {
        if (node is not null)
            node = _nodeNames.GetValueOrDefault(node, node);
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        IsLoading = true;
        try
        {
            _scans.TryGetValue(option, out var previous);
            var scan = await ScanAsync(option.Source!, node, kubernetes, docker, previous, kubernetesContext, dockerContext, loading.Token);
            if (loading.IsCancellationRequested)
                return;
            _scans[option] = scan;
            if (option.Stopped)
            {
                // Started by the scan: from now on it is a running distro.
                var index = Sources.IndexOf(option);
                var running = option with { Stopped = false };
                _scans[running] = scan;
                Sources[index] = running;
                SelectedSource = running;
            }
            if (SelectedSource == option || SelectedSource == option with { Stopped = false })
                ShowScan(scan);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_loading == loading)
                IsLoading = false;
        }
    }

    private async Task<SourceScan> ScanAsync(CommandSource source, string? node, bool kubernetes, bool docker, SourceScan? previous,
        string? kubernetesContext = null, string? dockerContext = null, CancellationToken cancellationToken = default)
    {
        kubernetesContext ??= previous?.Kubernetes is { Context.Length: > 0 } asked ? asked.Context : null;
        dockerContext ??= previous?.Docker?.Context;
        var kubernetesTask = kubernetes ? _discovery.KubernetesAsync(source, cancellationToken, node, kubernetesContext) : Task.FromResult(previous?.Kubernetes!);
        var dockerTask = docker ? _discovery.DockerAsync(source, cancellationToken, dockerContext) : Task.FromResult(previous?.Docker!);
        return new SourceScan(await kubernetesTask, await dockerTask);
    }

    private void ShowScan(SourceScan? scan)
    {
        var candidates = new List<ServiceCandidate>();
        var origins = new List<ServiceOrigin>();
        var source = SelectedSource?.Source;

        KubernetesStatus = null;
        DockerStatus = null;
        KubernetesFailed = false;
        DockerFailed = false;

        // Nodes the hosts has a name for can be picked by that name, and it is the default: the
        // destinations then follow the name when the node's IP changes in the DNS tab.
        var shownKubernetes = UseKubernetes ? scan?.Kubernetes : null;
        _nodeNames = _destinations
            .Where(d => shownKubernetes?.Nodes.Contains(d.Address) == true)
            .GroupBy(d => d.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Address, StringComparer.Ordinal);
        var node = shownKubernetes?.Node;
        var nodeByName = _nodeChoice is not null && _nodeNames.GetValueOrDefault(_nodeChoice) == node ? _nodeChoice
            : _nodeChoice is not null && _nodeChoice == node ? null
            : _nodeNames.FirstOrDefault(n => n.Value == node).Key;

        if (shownKubernetes is { } kubernetes && source is not null)
        {
            KubernetesFailed = kubernetes.Error is not null;
            KubernetesStatus = kubernetes.Error is { } error
                ? error
                : string.Format(Strings.Import_KubernetesStatus, kubernetes.Context, Plural(kubernetes.Services.Count, Strings.Import_ServiceOne, Strings.Import_ServiceMany),
                    kubernetes.Services.Count(s => s.CanImport), kubernetes.Services.Count(s => s.CanForward));
            if (kubernetes.Error is null)
                origins.Add(new() { Kind = ServiceKind.Kubernetes, Source = source.Id, Context = kubernetes.Context });
            var services = nodeByName is not null && node is not null
                ? DiscoveredService.UseName(kubernetes.Services, node, nodeByName)
                : kubernetes.Services;
            candidates.AddRange(services.Select(s => new ServiceCandidate(s, new ServiceOrigin
            {
                Kind = ServiceKind.Kubernetes,
                Source = source.Id,
                Context = kubernetes.Context,
                Namespace = s.Namespace,
                Name = s.Name,
            })));
        }
        if (scan?.Docker is { } docker && source is not null && UseDocker)
        {
            DockerFailed = docker.Error is not null;
            DockerStatus = docker.Error is { } error
                ? error
                : string.Format(Strings.Import_DockerStatus, Plural(docker.Containers.Count, Strings.Import_ContainersOne, Strings.Import_ContainersMany), docker.Containers.Count(s => s.CanImport));
            if (docker.Error is null)
                origins.Add(new() { Kind = ServiceKind.Docker, Source = source.Id, Context = docker.Engine });
            candidates.AddRange(docker.Containers.Select(s => new ServiceCandidate(s, new ServiceOrigin
            {
                Kind = ServiceKind.Docker,
                Source = source.Id,
                Context = docker.Engine,
                Namespace = s.Namespace,
                Name = s.Name,
            })));
        }

        _batch = true;
        Nodes.Clear();
        foreach (var address in shownKubernetes?.Nodes ?? [])
            Nodes.Add(address);
        foreach (var name in _nodeNames.Keys)
            Nodes.Add(name);
        SelectedNode = nodeByName ?? shownKubernetes?.Node;
        OnPropertyChanged(nameof(HasNodes));
        Show(KubernetesContexts, scan?.Kubernetes?.AllContexts ?? []);
        SelectedKubernetesContext = scan?.Kubernetes?.Context;
        Show(DockerContexts, [.. (scan?.Docker?.AllContexts ?? []).Select(c => c.Name)]);
        SelectedDockerContext = scan?.Docker?.Context;
        OnPropertyChanged(nameof(HasKubernetesContexts));
        OnPropertyChanged(nameof(HasDockerContexts));
        _batch = false;

        ShowChoicesOf(origins);
        SetIngresses(shownKubernetes?.IngressHosts ?? []);
        SetCandidates(candidates);
    }

    /// <summary>Changes the list only when it differs, so the ComboBox keeps its choice.</summary>
    private static void Show(ObservableCollection<string> list, IReadOnlyList<string> items)
    {
        if (list.SequenceEqual(items))
            return;
        list.Clear();
        foreach (var item in items)
            list.Add(item);
    }

    [RelayCommand]
    private void ReadPaste()
    {
        var found = ServiceDiscovery.FromPaste(PasteText, PasteNode);
        if (found is null)
        {
            PasteError = Strings.Import_PasteUnknown;
            SetCandidates([]);
            return;
        }
        PasteError = found.Count == 0 ? Strings.Import_PasteEmpty : null;
        SetCandidates([.. found.Select(s => new ServiceCandidate(s, new ServiceOrigin
        {
            Kind = s.Source,
            Source = PastedSource,
            Namespace = s.Namespace,
            Name = s.Name,
        }))]);
    }

    /// <summary>The origin source of pasted services, which "Atualizar" cannot ask again.</summary>
    public const string PastedSource = "paste";

    private void SetCandidates(IReadOnlyList<ServiceCandidate> candidates)
    {
        // Keep what was marked when the same service shows up again (another node, a reload).
        var marked = _all.Where(i => i.IsSelected).Select(i => i.Candidate.Origin).ToList();
        _batch = true;
        _all = [.. candidates.Select(c => new CandidateItemViewModel(c, OnItemSelectionChanged)
        {
            IsSelected = (c.Service.CanImport || c.Service.CanForward) && marked.Any(m => ServiceImport.SameService(m, c.Origin)),
        })];
        _batch = false;

        var namespaces = _all.Select(i => i.Namespace).Distinct().Order(StringComparer.Ordinal).ToList();
        var current = SelectedNamespace;
        Namespaces.Clear();
        Namespaces.Add(AllNamespaces);
        foreach (var ns in namespaces)
            Namespaces.Add(ns);
        SelectedNamespace = namespaces.Contains(current) ? current : AllNamespaces;

        OnPropertyChanged(nameof(HasCandidates));
        HasHttpPorts = _all.Any(i => i.Candidate.Service.HttpPorts is { Count: > 0 });
        UpdatePlan();
        ApplyFilter();
    }

    partial void OnSearchChanged(string value) => ApplyFilter();

    partial void OnSelectedNamespaceChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var search = Search.Trim();
        Visible.Clear();
        Rows.Clear();
        foreach (var group in _all.Where(Shows).GroupBy(i => (i.Candidate.Service.Source, i.Namespace)))
        {
            // A search opens every group: what it found must be seen.
            var header = new NamespaceItemViewModel(group.Key.Source, group.Key.Namespace, [.. group], header => Mark(header.Together, !header.Together.All(i => i.IsSelected)), Fold)
            {
                IsOpen = search.Length > 0 || !_folded.Contains(FoldKey(group.Key.Source, group.Key.Namespace)),
            };
            Rows.Add(header);
            foreach (var item in group)
            {
                Visible.Add(item);
                if (header.IsOpen)
                    Rows.Add(item);
            }
        }
        // The Ingress hosts close the list, under a header of their own.
        var hosts = SelectedNamespace == AllNamespaces && SelectedFilter?.Value != ImportFilter.Imported
            ? Ingresses.Where(i => search.Length == 0 || i.Host.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList() : [];
        if (hosts.Count > 0)
            Rows.Add(new IngressHeaderViewModel());
        foreach (var host in hosts)
            Rows.Add(host);
        UpdateHeaders();
        UpdateSummary();

        bool Shows(CandidateItemViewModel item) =>
            (SelectedNamespace == AllNamespaces || item.Namespace == SelectedNamespace)
            && (search.Length == 0 || item.Matches(search))
            && SelectedFilter?.Value switch
            {
                ImportFilter.NotImported => !item.IsUpdate,
                ImportFilter.Imported => item.IsUpdate,
                _ => true,
            };
    }

    private static string FoldKey(ServiceKind kind, string @namespace) => $"{kind}/{@namespace}";

    private void Fold(NamespaceItemViewModel header)
    {
        var key = FoldKey(header.Kind, header.Name);
        var at = Rows.IndexOf(header) + 1;
        header.IsOpen = !header.IsOpen;
        if (header.IsOpen)
        {
            _folded.Remove(key);
            for (var i = 0; i < header.Items.Count; i++)
                Rows.Insert(at + i, header.Items[i]);
        }
        else
        {
            _folded.Add(key);
            foreach (var _ in header.Items)
                Rows.RemoveAt(at);
        }
    }

    private void Mark(IEnumerable<CandidateItemViewModel> items, bool mark)
    {
        _batch = true;
        foreach (var item in items.Where(i => i.CanImport))
            item.IsSelected = mark;
        _batch = false;
        UpdatePlan();
    }

    private void UpdateHeaders()
    {
        foreach (var header in Rows.OfType<NamespaceItemViewModel>())
            header.Update();
    }

    private void OnItemSelectionChanged()
    {
        if (!_batch)
            UpdatePlan();
    }

    /// <summary>Warnings for every row: marked ones as a batch, in list order; the rest on their own.</summary>
    private void UpdatePlan()
    {
        var selected = _all.Where(i => i.IsSelected).ToList();
        var plan = _services.Plan([.. selected.Select(i => i.Candidate)], Choices);
        for (var i = 0; i < selected.Count; i++)
            selected[i].Apply(plan[i]);
        foreach (var item in _all.Where(i => !i.IsSelected && i.CanImport))
            item.Apply(_services.Plan([item.Candidate], Choices)[0]);

        SelectedCount = plan.Count(p => p.Route is not null) + Ingresses.Count(i => i.IsSelected);
        UpdateHeaders();
        UpdateSummary();
    }

    private void UpdateSummary() =>
        ListSummary = _all.Count == 0 ? ""
            : string.Format(_all.Count == 1 ? Strings.Import_SummaryOne : Strings.Import_SummaryMany, _all.Count(i => i.IsSelected), _all.Count)
              + (Ingresses.Count(i => i.IsSelected) is var routes and > 0 ? " · " + Plural(routes, Strings.Import_IngressRouteOne, Strings.Import_IngressRouteMany) : "")
              + (Visible.Count < _all.Count ? " · " + string.Format(Strings.Import_InList, Visible.Count) : "");

    [RelayCommand(CanExecute = nameof(CanImport))]
    private void Import()
    {
        var selected = _all.Where(i => i.IsSelected).Select(i => i.Candidate).ToList();
        KeepSources(selected);
        Result = _services.Import(selected, Choices);
        // Ingress hosts: web routes to the controller. Host kept, since the Ingress routes by it.
        var made = new List<string>();
        foreach (var item in Ingresses.Where(i => i.IsSelected))
        {
            try
            {
                made.Add(_routes!.Save(new RouteEntry { Domain = item.Host, Target = item.Source.Target!, PreserveHost = true, Environment = ChosenEnvironment, Notes = "Ingress: " + string.Join(", ", item.Source.Ingresses) }).Domain);
            }
            catch (ArgumentException)
            {
                // Taken meanwhile; the row said so.
            }
        }
        IngressRoutes = made;
        CloseRequested?.Invoke(this, true);
    }

    /// <summary>
    /// Keeps the choices for each source something comes from. Everything on screen was seen, so
    /// only what shows up there from now on is new. Before the import, which starts the watching.
    /// </summary>
    private void KeepSources(IReadOnlyList<ServiceCandidate> selected)
    {
        var dockerContext = SelectedDockerContext ?? "";
        foreach (var origin in selected.Select(c => c.Origin with { Namespace = "", Name = "" }).Where(o => o.Source != PastedSource).Distinct())
        {
            var seen = _all.Where(i => ServiceImport.SameSource(i.Candidate.Origin, origin)).Select(i => i.Candidate.Service);
            _services.UpdateSource(origin, s => ServiceSources.Learn(s, seen) with
            {
                DockerContext = origin.Kind == ServiceKind.Docker ? dockerContext : "",
                Environment = ChosenEnvironment,
                Names = NameForms is { Count: > 0 } forms ? forms : s.Names,
                NewServices = SelectedNewServices?.Value ?? s.NewServices,
            });
        }
    }

    private bool CanImport() => SelectedCount > 0;

    [RelayCommand]
    private void Cancel()
    {
        _loading?.Cancel();
        CloseRequested?.Invoke(this, false);
    }

    /// <summary>"12 serviços importados · 1 atualizado · 2 ficaram de fora".</summary>
    public static string Describe(IReadOnlyList<PlannedService> result)
    {
        var added = result.Count(p => p.Route is not null && p.Replaces is null);
        var updated = result.Count(p => p.Replaces is not null);
        var failed = result.Count(p => p.Route is null);
        var parts = new List<string>();
        if (added > 0)
            parts.Add(added == 1 ? Strings.Import_AddedOne : string.Format(Strings.Import_AddedMany, added));
        if (updated > 0)
            parts.Add(updated == 1 ? Strings.Import_UpdatedOne : string.Format(Strings.Import_UpdatedMany, updated));
        if (failed > 0)
            parts.Add(failed == 1 ? Strings.Import_FailedOne : string.Format(Strings.Import_FailedMany, failed));
        return parts.Count == 0 ? Strings.Import_Nothing : string.Join(" · ", parts);
    }

    private static string Plural(int count, string one, string many) => count == 1 ? one : string.Format(many, count);
}

/// <summary>A namespace, or Compose project, in the import list: folds its services and marks them together.</summary>
public sealed partial class NamespaceItemViewModel(ServiceKind kind, string name, IReadOnlyList<CandidateItemViewModel> items,
    Action<NamespaceItemViewModel> mark, Action<NamespaceItemViewModel> fold) : ObservableObject
{
    public ServiceKind Kind { get; } = kind;
    public string Name { get; } = name;
    public string KindText => Kind == ServiceKind.Docker ? "Docker" : "Kubernetes";

    /// <summary>The services of it that pass the filters.</summary>
    public IReadOnlyList<CandidateItemViewModel> Items { get; } = items;

    /// <summary>
    /// What its checkbox marks: the services reachable as they are. Each port-forward is a kubectl
    /// kept running, so those only go together where there is no other way in.
    /// </summary>
    public IReadOnlyList<CandidateItemViewModel> Together =>
        Items.Any(i => i.Direct) ? [.. Items.Where(i => i.Direct)] : [.. Items.Where(i => i.CanImport)];

    public bool CanMark => Together.Count > 0;

    [ObservableProperty]
    public partial bool IsOpen { get; set; } = true;

    /// <summary>All of them, none, or null for some.</summary>
    [ObservableProperty]
    public partial bool? IsMarked { get; set; } = false;

    /// <summary>"3 de 12".</summary>
    [ObservableProperty]
    public partial string Count { get; set; } = "";

    [RelayCommand]
    private void Mark()
    {
        mark(this);
        // The click already changed the checkbox; show what is really marked.
        Update();
        OnPropertyChanged(nameof(IsMarked));
    }

    [RelayCommand]
    private void Fold() => fold(this);

    public void Update()
    {
        var marked = Items.Count(i => i.IsSelected);
        IsMarked = marked == 0 ? false : Together.All(i => i.IsSelected) ? true : null;
        Count = string.Format(Strings.Import_Summary, marked, Items.Count);
    }
}

/// <summary>One row of the import list.</summary>
public sealed partial class CandidateItemViewModel(ServiceCandidate candidate, Action selectionChanged) : ObservableObject
{
    public ServiceCandidate Candidate { get; } = candidate;
    private DiscoveredService Service => Candidate.Service;

    public string Name => Service.Name;

    /// <summary>Namespace, Compose project, or Strings.Import_NoProject for a plain container.</summary>
    public string Namespace => Service.Namespace.Length > 0 ? Service.Namespace : Strings.Import_NoProject;

    public string KindText => Service.Source == ServiceKind.Docker ? "Docker" : Service.Kind;
    public bool CanImport => Service.CanImport || Service.CanForward;

    /// <summary>Reachable without a port-forward.</summary>
    public bool Direct => Service.CanImport;
    public string Detail => Service.CanImport ? string.Join("   ", Service.Ports.Select(p => p.ToString() + (LooksHttp(p.Port) ? " · http" : "")))
        : Service.CanForward ? string.Format(Strings.Import_PortForward, string.Join(", ", Service.ClusterPorts!))
        : Service.Unreachable ?? "";

    private bool LooksHttp(int port) => Service.HttpPorts?.Contains(port) == true;

    /// <summary>The names it gets, or already has when imported before.</summary>
    [ObservableProperty]
    public partial string NamesText { get; set; } = string.Join(", ", candidate.Service.Names);

    /// <summary>Stopped, several replicas, a port that does not answer from here…</summary>
    public string? Note => Service.Note;

    public bool NoReadyPods => CanImport && Service.Ready == false;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => selectionChanged();

    /// <summary>A name clash, or why it cannot be imported.</summary>
    [ObservableProperty]
    public partial string? Warning { get; set; }

    /// <summary>Imported before from the same place: importing again updates its ports.</summary>
    [ObservableProperty]
    public partial bool IsUpdate { get; set; }

    public bool Matches(string search) =>
        Service.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
        || Service.Namespace.Contains(search, StringComparison.OrdinalIgnoreCase)
        || Service.Names.Any(n => n.Contains(search, StringComparison.OrdinalIgnoreCase));

    public void Apply(PlannedService planned)
    {
        Warning = CanImport ? planned.Warning : null;
        IsUpdate = planned.Replaces is not null;
        if (planned.Route is { } route)
            NamesText = string.Join(", ", route.Names);
    }
}

/// <summary>Above the Ingress hosts, in the import list.</summary>
public sealed record IngressHeaderViewModel;

/// <summary>One Ingress host in the import window.</summary>
public sealed partial class IngressItemViewModel(IngressHost source, string? conflict, Action selectionChanged) : ObservableObject
{
    public IngressHost Source { get; } = source;
    public string Host => Source.Host;
    public bool CanImport => conflict is null;
    public string? Warning => conflict ?? (Source.Answers ? null : Strings.Import_IngressNoAnswer);
    public string Detail => (Source.Ingresses.Count == 1 ? $"Ingress {Source.Ingresses[0]}" : string.Format(Strings.Import_IngressMany, Source.Ingresses.Count, Source.Ingresses[0]))
        + (Source.Target is null ? "" : $"  →  {Source.Target}");

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => selectionChanged();
}
