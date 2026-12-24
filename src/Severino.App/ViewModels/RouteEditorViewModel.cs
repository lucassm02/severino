using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Severino.App.Resources;
using Severino.App.Services;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Domains;
using Severino.Core.Network;
using Severino.Core.Routes;
using Severino.Proxy;

namespace Severino.App.ViewModels;

public enum NameKind
{
    Service,
    Dns,
}

/// <summary>What the route form had when the person chose to make a service or DNS entry instead.</summary>
public readonly record struct NameKindSwitch(NameKind Kind, string Name, string Host, int Port);

/// <summary>The Strings.Routes_New / Strings.RouteEditor_Edit form.</summary>
public sealed partial class RouteEditorViewModel : ObservableObject
{
    private static readonly TimeSpan DomainCheckDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PortCheckDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan SaveWaitForDomainCheck = TimeSpan.FromSeconds(1.5);

    private readonly RouteService _routes;
    private readonly DomainInspector _inspector;
    private readonly HttpsService _https;
    private readonly Navigation _navigation;
    private readonly RouteEntry _original;
    private CancellationTokenSource? _domainCheck;
    private CancellationTokenSource? _portCheck;
    private Task _pendingDomainCheck = Task.CompletedTask;
    private string? _confirmedExistingDomain;

    public RouteEditorViewModel(RouteService routes, DomainInspector inspector, HttpsService https, Navigation navigation, RouteEntry? existing, bool isCopy,
        IReadOnlyList<Core.Dns.DnsDestination>? destinations = null)
    {
        HostSuggestions = [new Core.Dns.DnsDestination("localhost", Strings.Common_ThisMachine, Outside: false), .. destinations ?? []];
        _routes = routes;
        _inspector = inspector;
        _https = https;
        _navigation = navigation;
        IsNew = existing is null || isCopy;
        HttpsAvailable = https.IsActive;
        // New routes get HTTPS and the redirect while the CA is active.
        _original = existing ?? new RouteEntry
        {
            Domain = "",
            Target = "http://localhost:3000",
            Https = HttpsAvailable,
            RedirectToHttps = HttpsAvailable,
        };

        // The address is written as it is read: meuapp.sev/api.
        Domain = _original.Domain + _original.Path;
        Scheme = Uri.UriSchemeHttp;
        TargetHost = "localhost";
        TargetPort = "3000";
        if (RouteRules.FolderOf(_original.Target) is { } folder)
        {
            IsFolder = true;
            FolderPath = folder;
            SpaFallback = _original.SpaFallback;
        }
        else if (Uri.TryCreate(_original.Target, UriKind.Absolute, out var target))
        {
            Scheme = target.Scheme;
            TargetHost = target.Host;
            TargetPort = target.Port.ToString();
            TargetPath = target.AbsolutePath == "/" ? "" : target.AbsolutePath;
        }
        Https = _original.Https;
        RedirectToHttps = _original.RedirectToHttps;
        HostHeader = _original.HostHeader;
        HostMode = HostHeader.Length > 0 ? TargetHostMode.Custom : _original.PreserveHost ? TargetHostMode.Original : TargetHostMode.Target;
        IgnoreTargetCertErrors = _original.IgnoreTargetCertErrors;
        NotifyHealth = _original.NotifyHealth;
        HealthPath = _original.HealthPath;
        Rules = new RulesEditorViewModel(_original.Rules);
        var access = _original.Access;
        AccessMode = access.Mode;
        AccessUser = access.User;
        AccessHeaderName = access.HeaderName;
        ShowAccess = access.Mode != AccessMode.Open;
        Notes = _original.Notes;
        StripPath = _original.StripPath;
        Group = _original.Group;
        GroupSuggestions = routes.Groups;
        Environment = _original.Environment;
        EnvironmentSuggestions = routes.EnvironmentNames;
        ShowAdvanced = HostMode != TargetHostMode.Target || IgnoreTargetCertErrors || NotifyHealth || Notes.Length > 0 || TargetPath.Length > 0 || HealthPath.Length > 0;
        ShowRules = _original.Rules.HasAny();
        UpdateHttpsRules();
        IsReady = true;
        ScheduleChecks();
        UpdateKindHint();
        _ = RefreshPortsAsync();
    }

    public bool IsNew { get; }

    /// <summary>
    /// Destinations to pick from: localhost and the names in the hosts. A route that points at a
    /// DNS name follows it when its address changes in the DNS tab.
    /// </summary>
    public IReadOnlyList<Core.Dns.DnsDestination> HostSuggestions { get; }

    public string Title => IsNew ? Strings.Routes_New : Strings.RouteEditor_Edit;
    public string SaveLabel => _confirmedExistingDomain is not null && _confirmedExistingDomain == NormalizedDomain
        ? Strings.RouteEditor_CreateAnyway
        : IsNew ? Strings.Common_Create : Strings.Common_Save;

    public IReadOnlyList<string> Schemes { get; } = [Uri.UriSchemeHttp, Uri.UriSchemeHttps];

    /// <summary>The route that was saved, once <see cref="SaveCommand"/> succeeds.</summary>
    public RouteEntry? Saved { get; private set; }

    /// <summary>Raised when the form should close; true when a route was saved.</summary>
    public event EventHandler<bool>? CloseRequested;

    private bool IsReady { get; }

    /// <summary>The local CA is active, so the HTTPS options apply.</summary>
    public bool HttpsAvailable { get; }

    /// <summary>False in the first-run wizard, which offers HTTPS its own way, before any CA exists.</summary>
    public bool ShowHttpsOptions { get; init; } = true;

    /// <summary>The TLD is HSTS-preloaded: browsers only open it over HTTPS.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleHttps), nameof(HttpsRequiredText))]
    public partial bool HstsRequired { get; set; }

    public bool CanToggleHttps => HttpsAvailable && !HstsRequired;

    public bool CanToggleRedirect => HttpsAvailable && Https;

    public string? HttpsRequiredText => HttpsAvailable && HstsRequired
        ? Strings.RouteEditor_HstsRequired
        : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleRedirect))]
    public partial bool Https { get; set; }

    [ObservableProperty]
    public partial bool RedirectToHttps { get; set; }

    /// <summary>The domain is outside the CA's Name Constraints; saving offers to reissue.</summary>
    [ObservableProperty]
    public partial string? CoverageWarning { get; set; }

    [ObservableProperty]
    public partial string Domain { get; set; }

    [ObservableProperty]
    public partial string Scheme { get; set; }

    [ObservableProperty]
    public partial string TargetHost { get; set; }

    [ObservableProperty]
    public partial string TargetPort { get; set; }

    /// <summary>"/api": what every request gets in front of its path at the target; empty for none.</summary>
    [ObservableProperty]
    public partial string TargetPath { get; set; } = "";

    partial void OnTargetPathChanged(string value) => TargetError = null;

    /// <summary>The route serves a local folder instead of forwarding to a server.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServer), nameof(CanStripPath))]
    public partial bool IsFolder { get; set; }

    public bool IsServer
    {
        get => !IsFolder;
        set => IsFolder = !value;
    }

    [ObservableProperty]
    public partial string FolderPath { get; set; } = "";

    /// <summary>Unknown pages get the folder's index.html, for React, Vue and Angular apps.</summary>
    [ObservableProperty]
    public partial bool SpaFallback { get; set; }

    [RelayCommand]
    private void PickFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Strings.RouteForm_PickFolder };
        if (Directory.Exists(FolderPath))
            dialog.InitialDirectory = FolderPath;
        if (dialog.ShowDialog(System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w.IsActive)) == true)
            FolderPath = dialog.FolderName;
    }

    partial void OnIsFolderChanged(bool value) => OnTargetChanged();
    partial void OnFolderPathChanged(string value) => OnTargetChanged();

    /// <summary>The Host the target gets: its own, the one the client called, or one written here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTargetHost), nameof(IsOriginalHost), nameof(IsCustomHost), nameof(HostHint))]
    public partial TargetHostMode HostMode { get; set; }

    public bool IsTargetHost { get => HostMode == TargetHostMode.Target; set { if (value) HostMode = TargetHostMode.Target; } }
    public bool IsOriginalHost { get => HostMode == TargetHostMode.Original; set { if (value) HostMode = TargetHostMode.Original; } }
    public bool IsCustomHost { get => HostMode == TargetHostMode.Custom; set { if (value) HostMode = TargetHostMode.Custom; } }

    public string HostHint => HostMode switch
    {
        TargetHostMode.Original => Strings.RouteForm_HostOriginalHint,
        TargetHostMode.Custom => Strings.RouteForm_HostCustomHint,
        _ => Strings.RouteForm_HostTargetHint,
    };

    [ObservableProperty]
    public partial string HostHeader { get; set; } = "";

    [ObservableProperty]
    public partial string? HostError { get; set; }

    partial void OnHostHeaderChanged(string value) => HostError = null;
    partial void OnHostModeChanged(TargetHostMode value) => HostError = null;

    [ObservableProperty]
    public partial bool IgnoreTargetCertErrors { get; set; }

    [ObservableProperty]
    public partial bool NotifyHealth { get; set; }

    /// <summary>"/health": asked now and then, so the state is the app's and not only its port's.</summary>
    [ObservableProperty]
    public partial string HealthPath { get; set; } = "";

    [ObservableProperty]
    public partial string? HealthError { get; set; }

    partial void OnHealthPathChanged(string value) => HealthError = null;

    /// <summary>CORS, headers, delay and simulated failure.</summary>
    public RulesEditorViewModel Rules { get; }

    /// <summary>Who may go through: anyone, a password on Severino's page or Basic Auth, or a header.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenAccess), nameof(IsLoginAccess), nameof(IsBasicAccess), nameof(IsHeaderAccess),
        nameof(AsksPassword), nameof(AccessHint), nameof(PasswordPlaceholder), nameof(KeyPlaceholder))]
    public partial AccessMode AccessMode { get; set; }

    public bool IsOpenAccess { get => AccessMode == AccessMode.Open; set { if (value) AccessMode = AccessMode.Open; } }
    public bool IsLoginAccess { get => AccessMode == AccessMode.Login; set { if (value) AccessMode = AccessMode.Login; } }
    public bool IsBasicAccess { get => AccessMode == AccessMode.Basic; set { if (value) AccessMode = AccessMode.Basic; } }
    public bool IsHeaderAccess { get => AccessMode == AccessMode.Header; set { if (value) AccessMode = AccessMode.Header; } }

    public bool AsksPassword => AccessMode is AccessMode.Login or AccessMode.Basic;

    public string AccessHint => AccessMode switch
    {
        AccessMode.Login => Strings.Access_LoginHint,
        AccessMode.Basic => Strings.Access_BasicHint,
        AccessMode.Header => Strings.Access_HeaderHint,
        _ => Strings.Access_OpenHint,
    };

    [ObservableProperty]
    public partial string AccessUser { get; set; } = "";

    /// <summary>Typed now; empty keeps the one saved, which is only a hash.</summary>
    [ObservableProperty]
    public partial string AccessPassword { get; set; } = "";

    [ObservableProperty]
    public partial string AccessHeaderName { get; set; } = "";

    [ObservableProperty]
    public partial string AccessHeaderValue { get; set; } = "";

    public string PasswordPlaceholder => KeepsPassword ? Strings.Access_KeepPassword : Strings.Access_PasswordName;

    public string KeyPlaceholder => KeepsKey ? Strings.Access_KeepKey : Strings.Access_KeyName;

    private bool KeepsPassword => AccessSecrets.IsPasswordHash(_original.Access.PasswordHash);

    private bool KeepsKey => AccessSecrets.IsKeyHash(_original.Access.HeaderHash);

    [ObservableProperty]
    public partial string? AccessError { get; set; }

    /// <summary>The section opens by itself when the route asks for something.</summary>
    [ObservableProperty]
    public partial bool ShowAccess { get; set; }

    /// <summary>The access as it will be saved: what was typed hashed now, the rest as it was.</summary>
    private RouteAccess BuildAccess() => AccessMode switch
    {
        AccessMode.Login or AccessMode.Basic => new RouteAccess
        {
            Mode = AccessMode,
            User = (AccessUser ?? "").Trim(),
            PasswordHash = string.IsNullOrEmpty(AccessPassword) ? _original.Access.PasswordHash : AccessSecrets.HashPassword(AccessPassword),
        },
        AccessMode.Header => new RouteAccess
        {
            Mode = AccessMode.Header,
            HeaderName = (AccessHeaderName ?? "").Trim(),
            HeaderHash = string.IsNullOrEmpty(AccessHeaderValue) ? _original.Access.HeaderHash : AccessSecrets.HashKey(AccessHeaderValue),
        },
        _ => new RouteAccess(),
    };

    [ObservableProperty]
    public partial string Notes { get; set; }

    [ObservableProperty]
    public partial bool ShowAdvanced { get; set; }

    /// <summary>The rules section opens by itself when the route has some.</summary>
    [ObservableProperty]
    public partial bool ShowRules { get; set; }

    [ObservableProperty]
    public partial string? DomainError { get; set; }

    /// <summary>"/api" from "meuapp.sev/api": this route takes only that part of the domain. Empty for all of it.</summary>
    public string Path => SplitAddress().Path;

    /// <summary>The address has a path, so "tirar o caminho" applies.</summary>
    public bool HasPath => Path.Length > 0;

    /// <summary>A folder always gets the path without the route's part: nothing to choose.</summary>
    public bool CanStripPath => HasPath && !IsFolder;

    [ObservableProperty]
    public partial bool StripPath { get; set; }

    /// <summary>
    /// The address field holds the domain and, optionally, a path: "meuapp.sev/api". A pasted
    /// URL loses its scheme.
    /// </summary>
    private (string Domain, string Path) SplitAddress()
    {
        var text = (Domain ?? "").Trim();
        foreach (var scheme in new[] { "https://", "http://" })
        {
            if (text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                text = text[scheme.Length..];
        }
        var slash = text.IndexOf('/');
        if (slash < 0)
            return (text, "");
        var path = text[slash..].TrimEnd('/');
        return (text[..slash], path);
    }

    /// <summary>Routes in the same group are switched on and off together.</summary>
    [ObservableProperty]
    public partial string Group { get; set; } = "";

    public IReadOnlyList<string> GroupSuggestions { get; }
    /// <summary>Empty: counts in every environment.</summary>
    [ObservableProperty]
    public partial string Environment { get; set; } = "";

    public IReadOnlyList<string> EnvironmentSuggestions { get; }

    [ObservableProperty]
    public partial string? TargetError { get; set; }

    [ObservableProperty]
    public partial string? PortWarning { get; set; }

    public ObservableCollection<DomainWarning> DomainWarnings { get; } = [];

    /// <summary>Ports something listens on right now, for the port field's list.</summary>
    public ObservableCollection<ListeningPort> Ports { get; } = [];

    public async Task RefreshPortsAsync()
    {
        // GetExtendedTcpTable plus a command line per process: cheap, but not for the UI thread.
        var ports = await Task.Run(() => ListeningPorts.List(excludeProcessId: System.Environment.ProcessId));
        Ports.Clear();
        foreach (var port in ports)
            Ports.Add(port);
    }

    private string? NormalizedDomain => RouteRules.Normalize(SplitAddress().Domain);

    partial void OnHttpsChanged(bool value) => UpdateCoverageWarning();

    partial void OnDomainChanged(string value)
    {
        DomainError = null;
        UpdateHttpsRules();
        OnPropertyChanged(nameof(SaveLabel));
        OnPropertyChanged(nameof(Path));
        OnPropertyChanged(nameof(HasPath));
        OnPropertyChanged(nameof(CanStripPath));
        if (IsReady)
        {
            ScheduleDomainCheck();
            UpdateKindHint();
        }
    }

    /// <summary>True in the first-run wizard, which makes one plain route: no group, no other kinds.</summary>
    public bool IsWizard { get; init; }

    /// <summary>
    /// Why this looks like a service or a DNS entry rather than a route, while making a new one;
    /// null when a route is the right thing.
    /// </summary>
    [ObservableProperty]
    public partial string? KindHint { get; set; }

    [ObservableProperty]
    public partial string? KindSwitchLabel { get; set; }

    private NameKindSwitch _kindSwitch;

    /// <summary>Set when the form closed to make a service or DNS entry from what was typed.</summary>
    public NameKindSwitch? SwitchRequested { get; private set; }

    [RelayCommand]
    private void SwitchKind()
    {
        SwitchRequested = _kindSwitch;
        CloseRequested?.Invoke(this, false);
    }

    private void UpdateKindHint()
    {
        _kindSwitch = default;
        KindHint = null;
        KindSwitchLabel = null;
        if (!IsNew || IsWizard || IsFolder || !int.TryParse(TargetPort?.Trim(), out var port))
            return;
        var name = NormalizedDomain ?? SplitAddress().Domain;
        var host = TargetHost?.Trim() ?? "";
        if (KnownPorts.NonHttpProgram(port) is { } program)
        {
            _kindSwitch = new NameKindSwitch(NameKind.Service, name, host, port);
            KindHint = string.Format(Strings.RouteEditor_ServiceHint, port, program);
            KindSwitchLabel = Strings.RouteEditor_CreateAsService;
        }
        else if (Scheme == Uri.UriSchemeHttp && port == 80 && !HasPath
            && DnsAddress.TryClassify(host, out var address, out var scope) && scope != AddressScope.Loopback)
        {
            _kindSwitch = new NameKindSwitch(NameKind.Dns, name, address, port);
            KindHint = string.Format(Strings.RouteEditor_DnsHint, address);
            KindSwitchLabel = Strings.RouteEditor_CreateDns;
        }
    }

    partial void OnTargetHostChanged(string value) => OnTargetChanged();
    partial void OnTargetPortChanged(string value) => OnTargetChanged();
    partial void OnSchemeChanged(string value) => OnTargetChanged();

    [RelayCommand]
    private async Task SaveAsync()
    {
        // Secrets are hashed only here: Build runs on every keystroke of the target.
        var route = Build() with { Access = BuildAccess() };
        var errors = _routes.Validate(route);
        DomainError = errors.Domain ?? errors.Path;
        TargetError = IsFolder && !System.IO.Path.IsPathFullyQualified(FolderPath?.Trim() ?? "") ? Strings.RouteForm_FolderNotFull : errors.Target;
        Rules.Error = errors.Rules;
        if (errors.Rules is not null)
            ShowRules = true;
        AccessError = errors.Access;
        if (errors.Access is not null)
            ShowAccess = true;
        HostError = errors.Host ?? (IsCustomHost && string.IsNullOrWhiteSpace(HostHeader) ? Strings.RouteForm_HostRequired : null);
        HealthError = errors.Health;
        if (HostError is not null || HealthError is not null)
            ShowAdvanced = true;
        if (!errors.IsValid || TargetError is not null || HostError is not null)
            return;

        // The lookup may still be running if the user typed and saved quickly; a name that turns
        // out to exist gets one more look before it is saved. Slow DNS does not hold the button.
        await _pendingDomainCheck.WaitAsync(SaveWaitForDomainCheck)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        var domain = NormalizedDomain!;
        var existsOnline = DomainWarnings.Any(w => w.Kind == DomainWarningKind.ExistsOnInternet);
        if (existsOnline && IsNew && _confirmedExistingDomain != domain)
        {
            _confirmedExistingDomain = domain;
            OnPropertyChanged(nameof(SaveLabel));
            return;
        }

        Saved = _routes.Save(route);
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);

    /// <summary>Closes the form and shows Settings, where HTTPS is turned on.</summary>
    [RelayCommand]
    private void OpenHttpsSettings()
    {
        CloseRequested?.Invoke(this, false);
        _navigation.ShowSettings();
    }

    private void UpdateHttpsRules()
    {
        HstsRequired = NormalizedDomain is { } domain && DomainInspector.IsHstsPreloaded(domain);
        if (HstsRequired && HttpsAvailable)
            Https = true;
        UpdateCoverageWarning();
    }

    private void UpdateCoverageWarning() =>
        CoverageWarning = HttpsAvailable && Https && NormalizedDomain is { } domain && !_https.Covers(domain)
            ? string.Format(Strings.RouteEditor_Uncovered, domain)
            : null;

    private RouteEntry Build() => _original with
    {
        Domain = SplitAddress().Domain,
        Target = IsFolder ? RouteRules.FolderTarget(FolderPath ?? "") : $"{Scheme}://{FormatHost(TargetHost?.Trim() ?? "")}:{TargetPort?.Trim()}{TargetPathOf(TargetPath)}",
        SpaFallback = IsFolder && SpaFallback,
        Https = Https,
        RedirectToHttps = Https && RedirectToHttps,
        PreserveHost = IsOriginalHost,
        HostHeader = IsCustomHost ? (HostHeader ?? "").Trim() : "",
        IgnoreTargetCertErrors = IgnoreTargetCertErrors,
        Notes = Notes ?? "",
        Path = Path,
        StripPath = CanStripPath && StripPath,
        Group = (Group ?? "").Trim(),
        Environment = (Environment ?? "").Trim(),
        NotifyHealth = NotifyHealth,
        HealthPath = IsFolder ? "" : (HealthPath ?? "").Trim(),
        Rules = Rules.Build(),
    };

    private static string TargetPathOf(string? path) =>
        (path ?? "").Trim() is { Length: > 0 } value && value != "/" ? "/" + value.TrimStart('/') : "";

    private static string FormatHost(string host) =>
        host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    private void OnTargetChanged()
    {
        TargetError = null;
        if (IsReady)
        {
            SchedulePortCheck();
            UpdateKindHint();
        }
    }

    private void ScheduleChecks()
    {
        ScheduleDomainCheck();
        SchedulePortCheck();
    }

    private void ScheduleDomainCheck()
    {
        _domainCheck?.Cancel();
        DomainWarnings.Clear();
        var domain = NormalizedDomain;
        if (domain is null)
        {
            _pendingDomainCheck = Task.CompletedTask;
            return;
        }
        // A wildcard is checked by its base: that is the name that exists or not on the internet.
        if (domain.StartsWith("*.", StringComparison.Ordinal))
            domain = domain[2..];

        // With the CA active, the HSTS warning gives way to the locked HTTPS box.
        foreach (var warning in _inspector.CheckLocal(domain).Where(w => !(HttpsAvailable && w.Kind == DomainWarningKind.HstsPreload)))
            DomainWarnings.Add(warning);

        var cts = _domainCheck = new CancellationTokenSource();
        _pendingDomainCheck = CheckInternetAsync(domain, cts.Token);
    }

    private async Task CheckInternetAsync(string domain, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(DomainCheckDelay, cancellationToken);
            var warning = await _inspector.CheckInternetAsync(domain, cancellationToken);
            if (warning is not null && !cancellationToken.IsCancellationRequested)
                DomainWarnings.Add(warning);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async void SchedulePortCheck()
    {
        _portCheck?.Cancel();
        PortWarning = null;
        if (IsFolder)
        {
            var folder = FolderPath?.Trim() ?? "";
            PortWarning = folder.Length > 0 && System.IO.Path.IsPathFullyQualified(folder) && !Directory.Exists(folder)
                ? string.Format(Strings.RouteForm_FolderMissing, folder)
                : null;
            return;
        }
        if (!RouteRules.TryParseTarget(Build().Target, out var target, out _))
            return;

        var cts = _portCheck = new CancellationTokenSource();
        try
        {
            await Task.Delay(PortCheckDelay, cts.Token);
            var up = await HealthMonitor.CanConnectAsync(target.IdnHost, target.Port, cts.Token);
            if (!cts.IsCancellationRequested)
                PortWarning = up ? null : string.Format(Strings.RouteEditor_NothingListening, target.Authority);
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>Which Host a route sends to its target.</summary>
public enum TargetHostMode
{
    Target,
    Original,
    Custom,
}
