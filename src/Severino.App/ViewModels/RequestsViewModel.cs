using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Severino.App.Resources;
using Severino.App.Services;
using Severino.Contracts;
using Severino.Core.Configuration;
using Severino.Core.Routes;
using Severino.Proxy;

namespace Severino.App.ViewModels;

public enum StatusClass
{
    Informational,
    Success,
    Redirect,
    ClientError,
    ServerError,
}

/// <summary>One row of the request log.</summary>
public sealed partial class RequestItemViewModel(RequestEntry entry) : ObservableObject
{
    /// <summary>What the row shows is from this moment of the entry; <see cref="Refresh"/> looks again.</summary>
    private object _seen = entry.Version;

    public RequestEntry Entry { get; } = entry;

    /// <summary>Passed the filters the last time they ran; kept by the list.</summary>
    internal bool Shown { get; set; }

    public string Time => Entry.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    public string Method => Entry.IsWebSocket ? "WS" : Entry.Method;
    public string Host => Entry.Host;

    /// <summary>For a failed TLS handshake, which has no path, the reason.</summary>
    public string Path => IsFailedTls ? Entry.Details?.Problem ?? "" : Entry.PathAndQuery;
    public int Status => Entry.Status;

    /// <summary>A service route's TCP connection has no HTTP status: it either reached the target or not.</summary>
    public bool IsTcp => Entry.Scheme == "tcp";

    public bool IsFailedTls => Entry.Scheme == RequestEntry.FailedTls;

    /// <summary>The target has not answered yet.</summary>
    public bool IsWaiting => IsOpen && Entry.Status == 0;

    public string StatusText => IsWaiting ? Strings.Requests_Waiting
        : IsFailedTls ? Strings.Requests_TcpFailed
        : IsTcp ? (Entry.Status == 200 ? "ok" : Strings.Requests_TcpFailed)
        : Entry.Status.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool FromProxy => Entry.FromProxy;

    /// <summary>"WSL (Ubuntu)" for a call from a distro.</summary>
    public string? Caller => Entry.Caller;

    /// <summary>The address to copy: a URL for HTTP, "name:port" for a TCP connection.</summary>
    public string Url => IsTcp ? Entry.Authority : IsFailedTls ? $"https://{Entry.Authority}/" : $"{Entry.Scheme}://{Entry.Authority}{Entry.PathAndQuery}";

    public StatusClass StatusClass => Entry.Status switch
    {
        _ when IsFailedTls => StatusClass.ServerError,
        < 200 => StatusClass.Informational,
        < 300 => StatusClass.Success,
        < 400 => StatusClass.Redirect,
        < 500 => StatusClass.ClientError,
        _ => StatusClass.ServerError,
    };

    public bool IsOpen => Entry.Duration is null;

    public string DurationText => Entry.Duration switch
    {
        _ when IsFailedTls => "",
        // Counting, so a request that hangs is told from one that just started.
        null when IsWaiting => (DateTimeOffset.Now - Entry.Time) is { TotalSeconds: >= 1 } waited ? Text(waited) : "",
        null => Strings.Requests_Open,
        { } duration => Text(duration),
    };

    private static string Text(TimeSpan duration) => duration switch
    {
        { TotalMilliseconds: < 1 } => "<1 ms",
        { TotalSeconds: < 1 } d => $"{d.TotalMilliseconds:0} ms",
        { TotalMinutes: < 1 } d => $"{d.TotalSeconds:0.0} s",
        var d => $"{(int)d.TotalMinutes} min {d.Seconds} s",
    };

    /// <summary>Picks up what happened to the request since; true when there was news other than time passing.</summary>
    public bool Refresh()
    {
        var version = Entry.Version;
        if (ReferenceEquals(version, _seen))
        {
            if (IsWaiting)
                OnPropertyChanged(nameof(DurationText));
            return false;
        }
        _seen = version;
        OnPropertyChanged("");
        return true;
    }
}

/// <summary>What to show by status.</summary>
public enum StatusChoice
{
    All,
    /// <summary>4xx, 5xx and connections that failed.</summary>
    Failed,
    Open,
    Success,
    Redirect,
    ClientError,
    ServerError,
}

public sealed record StatusFilter(StatusChoice Choice, string Label)
{
    public static readonly IReadOnlyList<StatusFilter> Every =
    [
        new(StatusChoice.All, Strings.Requests_StatusAll),
        new(StatusChoice.Failed, Strings.Requests_StatusFailed),
        new(StatusChoice.Open, Strings.Requests_StatusOpen),
        new(StatusChoice.Success, "2xx"),
        new(StatusChoice.Redirect, "3xx"),
        new(StatusChoice.ClientError, "4xx"),
        new(StatusChoice.ServerError, "5xx"),
    ];

    public bool Matches(RequestItemViewModel item) => Choice switch
    {
        StatusChoice.All => true,
        StatusChoice.Failed => item.StatusClass is StatusClass.ClientError or StatusClass.ServerError,
        StatusChoice.Open => item.IsOpen,
        StatusChoice.Success => !item.IsTcp && item.StatusClass == StatusClass.Success,
        StatusChoice.Redirect => item.StatusClass == StatusClass.Redirect,
        StatusChoice.ClientError => item.StatusClass == StatusClass.ClientError,
        _ => item.Status >= 500,
    };

    public override string ToString() => Label;
}

/// <summary>A route's domain, maybe a wildcard, or a service by any of its names; null <paramref name="Domain"/> for all.</summary>
public sealed record DomainFilter(string? Domain, string Label, IReadOnlyList<string>? Names = null)
{
    public static readonly DomainFilter All = new(null, Strings.Requests_AllDomains);

    public override string ToString() => Label;
}

/// <summary>The live request log: polls <see cref="RequestLog"/> and shows the newest first.</summary>
public sealed partial class RequestsViewModel : ObservableObject
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private readonly RequestLog _log;
    private readonly ConfigService _config;
    private readonly ProxyServer _proxy;
    private readonly List<RequestItemViewModel> _open = [];
    private readonly List<RequestEntry> _held = [];
    private long _last = -1;

    public RequestsViewModel(RequestLog log, ConfigService config, ProxyServer proxy)
    {
        _log = log;
        _config = config;
        _proxy = proxy;

        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = item => ((RequestItemViewModel)item).Shown = Matches((RequestItemViewModel)item);

        RefreshDomains(config.Current);
        config.Changed += (_, c) => Dispatch(() => RefreshDomains(c));
        proxy.StatusChanged += (_, _) => Dispatch(() => OnPropertyChanged(nameof(EmptyText)));

        if (Application.Current is not null)
            new DispatcherTimer(PollInterval, DispatcherPriority.Background, (_, _) => Poll(), Application.Current.Dispatcher).Start();
    }

    /// <summary>Newest first, at most <see cref="RequestLog.Capacity"/>.</summary>
    public ObservableCollection<RequestItemViewModel> Items { get; } = [];

    public ICollectionView View { get; }

    public ObservableCollection<DomainFilter> Domains { get; } = [DomainFilter.All];

    [ObservableProperty]
    public partial DomainFilter SelectedDomain { get; set; } = DomainFilter.All;

    partial void OnSelectedDomainChanged(DomainFilter value) => ApplyFilters();

    public IReadOnlyList<StatusFilter> Statuses => StatusFilter.Every;

    [ObservableProperty]
    public partial StatusFilter SelectedStatus { get; set; } = StatusFilter.Every[0];

    partial void OnSelectedStatusChanged(StatusFilter value) => ApplyFilters();

    /// <summary>Words that all have to be in the line: "pedidos 500".</summary>
    [ObservableProperty]
    public partial string Search { get; set; } = "";

    private string[] _words = [];

    partial void OnSearchChanged(string value)
    {
        _words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ApplyFilters();
    }

    public bool HasFilters => SelectedDomain.Domain is not null || SelectedStatus.Choice != StatusChoice.All || _words.Length > 0;

    [RelayCommand]
    private void ClearFilters()
    {
        SelectedDomain = DomainFilter.All;
        SelectedStatus = StatusFilter.Every[0];
        Search = "";
    }

    /// <summary>
    /// "Ver requisições" of a route ("meuapp.sev/api") or a service: only its lines, whatever was
    /// filtered before. A route with a path has it searched, since its domain may have others.
    /// </summary>
    public void ShowOnly(string name)
    {
        var slash = name.IndexOf('/');
        var (domain, path) = slash < 0 ? (name, "") : (name[..slash], name[slash..]);
        SelectedStatus = StatusFilter.Every[0];
        var filter = Domains.FirstOrDefault(d => d.Domain is not null && (d.Domain == domain || d.Names?.Contains(domain) == true));
        SelectedDomain = filter ?? DomainFilter.All;
        Search = filter is null ? name : path;
    }

    private bool Matches(RequestItemViewModel item) =>
        SelectedStatus.Matches(item) && IsOf(SelectedDomain, item.Host)
        && _words.All(w => item.Path.Contains(w, StringComparison.OrdinalIgnoreCase) || item.Host.Contains(w, StringComparison.OrdinalIgnoreCase)
            || item.StatusText.Contains(w, StringComparison.OrdinalIgnoreCase) || item.Method.Contains(w, StringComparison.OrdinalIgnoreCase)
            || item.Caller?.Contains(w, StringComparison.OrdinalIgnoreCase) == true);

    private bool IsOf(DomainFilter filter, string host)
    {
        if (filter.Domain is not { } domain)
            return true;
        if (filter.Names is { } names)
            return names.Contains(host, StringComparer.OrdinalIgnoreCase);
        if (!DomainName.IsWildcard(domain))
            return string.Equals(domain, host, StringComparison.OrdinalIgnoreCase);
        // api.meuapp.sev with a route of its own is not *.meuapp.sev's.
        return DomainName.MatchesWildcard(domain, host.ToLowerInvariant())
            && !Domains.Any(d => string.Equals(d.Domain, host, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyFilters()
    {
        View.Refresh();
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseLabel), nameof(HeldText))]
    public partial bool IsPaused { get; set; }

    /// <summary>"12 novas" while paused.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeldText))]
    public partial int HeldCount { get; set; }

    public string PauseLabel => IsPaused ? Strings.Requests_Resume : Strings.Requests_Pause;

    public string? HeldText => IsPaused && HeldCount > 0 ? (HeldCount == 1 ? Strings.Requests_HeldOne : string.Format(Strings.Requests_HeldMany, HeldCount)) : null;

    public bool IsEmpty => View.IsEmpty;

    public string EmptyText => _proxy.Status.State == ProxyState.Running
        ? _words.Length > 0 || SelectedStatus.Choice != StatusChoice.All ? Strings.Requests_NoneMatch
            : SelectedDomain.Domain is { } domain ? string.Format(Strings.Requests_NoneFor, domain)
            : Strings.Requests_EmptyHint
        : Strings.Requests_ProxyDown;

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        if (!IsPaused)
            Show(_held);
    }

    [RelayCommand]
    private void Clear()
    {
        Selected = null;
        _log.Clear();
        _held.Clear();
        _open.Clear();
        Items.Clear();
        HeldCount = 0;
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>The row whose details are open in the side panel.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    public partial RequestItemViewModel? Selected { get; set; }

    [ObservableProperty]
    public partial RequestDetailsViewModel? Details { get; private set; }

    public bool HasDetails => Selected is not null;

    /// <summary>The panel's tab, kept while walking the list.</summary>
    [ObservableProperty]
    public partial int DetailsTab { get; set; }

    /// <summary>The tab chosen on an HTTP row; a TCP connection only has General, and the choice waits for the next HTTP one.</summary>
    private int _chosenTab;

    partial void OnDetailsTabChanged(int value)
    {
        if (Details?.IsHttp == true)
            _chosenTab = value;
    }

    partial void OnSelectedChanged(RequestItemViewModel? value) => ShowDetails(value);

    private void ShowDetails(RequestItemViewModel? value)
    {
        var before = Details;
        Details = value is null ? null : new RequestDetailsViewModel(value, RouteName(value.Entry.Details?.RouteId), CaptureBodies);
        if (Details is not null && ReferenceEquals(before?.Item, value))
            (Details.ShowHidden, Details.Message) = (before!.ShowHidden, before.Message);
        DetailsTab = Details?.IsHttp == false ? 0 : _chosenTab;
    }

    /// <summary>The log's switch, here so the tab shows it.</summary>
    public bool CaptureBodies
    {
        get => _log.CaptureBodies;
        set
        {
            if (_log.CaptureBodies == value)
                return;
            _log.CaptureBodies = value;
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void ToggleCapture() => CaptureBodies = !CaptureBodies;

    [RelayCommand]
    private void CloseDetails() => Selected = null;

    [RelayCommand]
    private void CopyCurl(CurlShell shell)
    {
        if (Details is { } details)
            Clipboard.SetText(RequestExport.ToCurl(details.Item.Entry, shell));
    }

    [RelayCommand]
    private async Task RepeatAsync()
    {
        if (Details is not { } details)
            return;
        if (!details.CanReplay)
        {
            details.Message = Strings.Requests_CannotRepeat;
            return;
        }
        try
        {
            var https = _proxy.HttpsStatus.State == ProxyState.Running ? _proxy.HttpsStatus.Port : (int?)null;
            var status = await RequestExport.ReplayAsync(details.Item.Entry, _proxy.Status.Port, https);
            details.Message = string.Format(Strings.Requests_Repeated, status);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            details.Message = string.Format(Strings.Requests_RepeatFailed, ex.Message);
        }
    }

    /// <summary>The rows on the list, as filtered, into a HAR file.</summary>
    [RelayCommand]
    private void ExportHar()
    {
        if (DialogService.PickSavePath($"severino-{DateTime.Now:yyyyMMdd-HHmmss}.har", Strings.Requests_HarFilter) is not { } path)
            return;
        var entries = View.Cast<RequestItemViewModel>().Select(i => i.Entry);
        var version = (typeof(RequestsViewModel).Assembly.GetName().Version ?? new Version(0, 0, 0)).ToString(3);
        try
        {
            File.WriteAllText(path, RequestExport.ToHar(entries, version));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DialogService.ShowMessage(Strings.Requests_ExportHar, string.Format(Strings.Common_CouldNotWriteFile, ex.Message));
        }
    }

    /// <summary>The route the request went by, or the service whose HTTP port it came in on.</summary>
    private string? RouteName(Guid? id) => id is not { } routeId ? null
        : _config.Current.Routes.FirstOrDefault(r => r.Id == routeId) is { } route ? route.Domain + route.Path
        : _config.Current.Services.FirstOrDefault(s => s.Id == routeId) is { Names.Count: > 0 } service ? service.Names[0]
        : null;

    [RelayCommand]
    private static void CopyText(string? text)
    {
        if (!string.IsNullOrEmpty(text))
            Clipboard.SetText(text);
    }

    [RelayCommand]
    private static void CopyUrl(RequestItemViewModel? item)
    {
        if (item is not null)
            Clipboard.SetText(item.Url);
    }

    [RelayCommand]
    private static void Open(RequestItemViewModel? item)
    {
        if (item is not null && !item.Entry.IsWebSocket && !item.IsTcp && !item.IsFailedTls)
            Browser.Open(item.Url);
    }

    /// <summary>Takes what arrived since the last tick. Public for tests, which have no dispatcher.</summary>
    public void Poll()
    {
        var fresh = _log.Since(_last);
        if (fresh.Count > 0)
            _last = fresh[^1].Sequence;

        if (IsPaused)
        {
            _held.AddRange(fresh);
            if (_held.Count > RequestLog.Capacity)
                _held.RemoveRange(0, _held.Count - RequestLog.Capacity);
            HeldCount = _held.Count;
        }
        else
        {
            Show(fresh);
        }

        var moved = false;
        for (var i = _open.Count - 1; i >= 0; i--)
        {
            var item = _open[i];
            if (item.Refresh())
            {
                // The answer may put the line in or out of the filters, or be news for the open panel.
                if (Matches(item) != item.Shown)
                {
                    Refilter(item);
                    moved = true;
                }
                if (ReferenceEquals(item, Selected))
                    ShowDetails(item);
            }
            if (!item.IsOpen)
                _open.RemoveAt(i);
        }
        if (moved)
            OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>Asks the view about one row again; refreshing all of them on every answer would be too much.</summary>
    private void Refilter(RequestItemViewModel item)
    {
        var view = (IEditableCollectionView)View;
        view.EditItem(item);
        view.CommitEdit();
    }

    private void Show(IReadOnlyCollection<RequestEntry> entries)
    {
        foreach (var entry in entries)
        {
            var item = new RequestItemViewModel(entry);
            Items.Insert(0, item);
            if (item.IsOpen)
                _open.Add(item);
        }
        while (Items.Count > RequestLog.Capacity)
        {
            _open.Remove(Items[^1]);
            Items.RemoveAt(Items.Count - 1);
        }

        if (ReferenceEquals(entries, _held))
            _held.Clear();
        HeldCount = 0;
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void RefreshDomains(SeverinoConfig config)
    {
        var domains = config.Routes.Select(r => RouteRules.Normalize(r.Domain)).OfType<string>().Distinct().Order().Select(d => new DomainFilter(d, d))
            .Concat(config.Services.Where(s => s.Names.Count > 0).DistinctBy(s => s.Names[0]).OrderBy(s => s.Names[0], StringComparer.Ordinal)
                .Select(s => new DomainFilter(s.Names[0], s.Names[0], s.Names)))
            .ToList();
        if (domains.Select(d => d.Domain).SequenceEqual(Domains.Skip(1).Select(d => d.Domain))
            && domains.Zip(Domains.Skip(1)).All(p => (p.First.Names ?? []).SequenceEqual(p.Second.Names ?? [])))
            return; // The list is the same: rebuilding it would close an open drop-down.
        var selected = SelectedDomain;
        while (Domains.Count > 1)
            Domains.RemoveAt(1);
        foreach (var domain in domains)
            Domains.Add(domain);
        // A removed route's filter falls back to everything.
        SelectedDomain = Domains.FirstOrDefault(d => d.Domain == selected.Domain) ?? DomainFilter.All;
    }

    private static void Dispatch(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);
}
