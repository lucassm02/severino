using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Severino.App.Resources;
using Severino.Core.Configuration;
using Severino.Core.Discovery;
using Severino.Core.Routes;
using Severino.Proxy;

namespace Severino.App.ViewModels;

/// <summary>What to do with new services of a source, as an item of the group's menu.</summary>
public sealed record NewServicesOption(ServiceGroupViewModel Group, NewServices Value, string Label, bool IsChosen);

/// <summary>Service routes that came from the same place, with "Atualizar" for the lot.</summary>
public sealed partial class ServiceGroupViewModel(ServiceOrigin? origin) : ObservableObject
{
    /// <summary>The source part of the routes' origin; null for routes made by hand.</summary>
    public ServiceOrigin? Origin { get; } = origin;

    public string Title => Origin is null ? Strings.Services_ByHand : Describe(Origin);

    /// <summary>Pasted services cannot be asked again.</summary>
    public bool CanRefresh => Origin is not null && Origin.Source != ImportServicesViewModel.PastedSource;

    public ObservableCollection<ServiceItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }

    /// <summary>Why the source could not be asked the last time; null when it answered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial string? Problem { get; set; }

    /// <summary>When the source last answered, or failed to.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial DateTimeOffset? AskedAt { get; set; }

    /// <summary>"Conferido às 14:32"; null before the first time, and while there is a problem to show instead.</summary>
    public string? StatusText => Problem is null && AskedAt is { } at ? string.Format(Strings.Source_CheckedAt, at.LocalDateTime.ToString("t")) : null;

    /// <summary>"3 serviços novos: fila, api, web"; null when there is nothing new.</summary>
    [ObservableProperty]
    public partial string? NewText { get; set; }

    [ObservableProperty]
    public partial bool HasMissing { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<NewServicesOption> NewServicesOptions { get; set; } = [];

    public void ShowNew(IReadOnlyList<DiscoveredService> services)
    {
        const int shown = 5;
        var names = string.Join(", ", services.Take(shown).Select(s => s.Name)) + (services.Count > shown ? "…" : "");
        NewText = services.Count switch
        {
            0 => null,
            1 => string.Format(Strings.Source_NewOne, names),
            var n => string.Format(Strings.Source_NewMany, n, names),
        };
    }

    public void ShowOptions(NewServices chosen)
    {
        if (NewServicesOptions.FirstOrDefault(o => o.IsChosen)?.Value != chosen)
            NewServicesOptions = [.. ImportServicesViewModel.NewServicesOptions().Select(c => new NewServicesOption(this, c.Value, c.Label, c.Value == chosen))];
    }

    public bool Holds(ServiceRoute route) =>
        Origin is null ? route.Origin is null : route.Origin is { } o && ServiceImport.SameSource(o, Origin);

    /// <summary>"Kubernetes · dev-cluster · WSL · Ubuntu-22.04", "Docker · Windows".</summary>
    public static string Describe(ServiceOrigin origin)
    {
        var where = origin.Source == ImportServicesViewModel.PastedSource ? Strings.Services_Pasted : CommandSource.FromId(origin.Source).ToString();
        return origin.Kind == ServiceKind.Kubernetes && origin.Context.Length > 0
            ? $"Kubernetes · {origin.Context} · {where}"
            : $"{(origin.Kind == ServiceKind.Kubernetes ? "Kubernetes" : "Docker")} · {where}";
    }
}

/// <summary>One service route in the list.</summary>
public sealed partial class ServiceItemViewModel : ObservableObject
{
    private readonly Action<ServiceItemViewModel, bool> _setEnabled;
    private readonly Func<bool> _httpsActive;

    /// <param name="httpsActive">The local CA is active, so the service's HTTPS holds.</param>
    public ServiceItemViewModel(ServiceRoute route, Action<ServiceItemViewModel, bool> setEnabled, Func<bool>? httpsActive = null)
    {
        Route = route;
        _setEnabled = setEnabled;
        _httpsActive = httpsActive ?? (() => false);
        Health = route.Enabled ? RouteHealthState.Unknown : RouteHealthState.Disabled;
    }

    public ServiceRoute Route { get; private set; }

    public Guid Id => Route.Id;
    /// <summary>The item's environment is not the active one: it does not count until it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthText), nameof(EnvironmentTip))]
    public partial bool OtherEnvironment { get; set; }

    public string Environment => Route.Environment;

    public bool HasEnvironment => Route.Environment.Length > 0;

    public string EnvironmentTip => string.Format(OtherEnvironment ? Strings.Env_OtherTip : Strings.Env_ThisTip, Route.Environment);

    /// <summary>The shortest name, the one apps usually call.</summary>
    public string Name => Route.Names.Count > 0 ? Route.Names[0] : Strings.Services_NoName;

    public string? MoreNames => Route.Names.Count switch
    {
        <= 1 => null,
        2 => Strings.Services_OneMoreName,
        var n => string.Format(Strings.Services_MoreNames, n - 1),
    };

    public string AllNames => string.Join(System.Environment.NewLine, Route.Names);

    /// <summary>Namespace or Compose project it came from.</summary>
    public string? Namespace => Route.Origin is { Namespace.Length: > 0 } o ? o.Namespace : null;

    /// <summary>
    /// "80 → gateway.k8s:30080", what the app calls and where it lands. The loopback address the
    /// names point to is Severino's business, so it stays in the tooltip.
    /// </summary>
    public string Detail => string.Join("   ", Route.Ports.Select(p => (Route.PortForward ? $"{p.Port} → port-forward" : p.ToString()) + (p.Http ? " · http" : "")));

    /// <summary>What the name opens in the browser; empty when nothing there is a web page.</summary>
    public IReadOnlyList<string> Links => ServiceLinks.For(Route, _httpsActive());

    public bool HasLinks => Links.Count > 0;

    public bool HasHttpsBadge => Route.Https && ServiceHttp.HasHttp(Route);

    public IReadOnlyList<RuleBadge> RuleBadges => ServiceHttp.HasHttp(Route) ? RuleBadge.For(Route.Rules) : [];

    public string DetailTooltip => string.Format(Strings.Services_DetailTip, Route.Address,
        Route.Ports.Count == 1 ? Strings.Services_ThePort : Strings.Services_ThePorts) + "\n" + string.Join("\n", Route.Ports);

    /// <summary>The DNS name a port goes to, when it goes by one: shown with its IP, linking to the DNS tab.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DestinationText))]
    public partial Severino.Core.Dns.DnsDestination? Destination { get; set; }

    /// <summary>"gateway.k8s é 192.168.203.100".</summary>
    public string? DestinationText => Destination is { } d ? string.Format(Strings.Routes_DestinationIs, d.Name, d.Address) : null;

    /// <summary>"Port-forward rodando", or why it is starting over; null for a route without one.</summary>
    [ObservableProperty]
    public partial string? ForwardText { get; set; }

    [ObservableProperty]
    public partial bool ForwardProblem { get; set; }

    public void ApplyForward(Severino.Core.Discovery.PortForwardStatus? status)
    {
        ForwardProblem = status?.State == Severino.Core.Discovery.PortForwardState.Restarting;
        ForwardText = !Route.PortForward ? null : status?.State switch
        {
            Severino.Core.Discovery.PortForwardState.Running => Strings.Services_PfRunning,
            Severino.Core.Discovery.PortForwardState.Restarting => string.Format(Strings.Services_PfRestarting, status.Detail),
            Severino.Core.Discovery.PortForwardState.Starting => Strings.Services_PfStarting,
            Severino.Core.Discovery.PortForwardState.Waiting => string.Format(Strings.Services_PfWaiting, status.Detail),
            _ => Route.Enabled ? Strings.Services_PfStopped : null,
        };
    }

    /// <summary>The source answered without this service: it was removed, stopped or lost its port.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AbsenceText))]
    public partial bool IsMissing { get; set; }

    /// <summary>The source has its container, but it is not running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AbsenceText))]
    public partial bool IsStopped { get; set; }

    public string? AbsenceText => IsMissing ? Strings.Services_Missing : IsStopped ? Strings.Services_ContainerStopped : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthText), nameof(HealthTip))]
    public partial RouteHealthState Health { get; set; }

    /// <summary>What is wrong with a target whose port opens.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthText), nameof(HealthTip))]
    public partial TargetTrouble? Trouble { get; set; }

    public string? HealthTip => OtherEnvironment ? null : HealthWords.Tip(Health, Trouble, null);

    /// <summary>The ports that do not answer while others do.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthText))]
    public partial IReadOnlyList<int> DownPorts { get; set; } = [];

    public string HealthText => OtherEnvironment ? Strings.Env_Elsewhere : Health switch
    {
        RouteHealthState.Up => Strings.Health_Up,
        RouteHealthState.Down when DownPorts.Count > 0 =>
            string.Format(DownPorts.Count == 1 ? Strings.Health_PortDown : Strings.Health_PortsDown, string.Join(", ", DownPorts)),
        RouteHealthState.Down => Strings.Health_Down,
        RouteHealthState.Failing => HealthWords.Text(Trouble),
        RouteHealthState.Disabled => Strings.Services_HealthOff,
        _ => Strings.Health_Checking,
    };

    public bool Enabled
    {
        get => Route.Enabled;
        set
        {
            if (value != Route.Enabled)
                _setEnabled(this, value);
        }
    }

    public void Update(ServiceRoute route)
    {
        var wasEnabled = Route.Enabled;
        Route = route;
        OnPropertyChanged(string.Empty);
        if (!route.Enabled)
            Health = RouteHealthState.Disabled;
        else if (!wasEnabled)
            Health = RouteHealthState.Unknown;
    }
}
