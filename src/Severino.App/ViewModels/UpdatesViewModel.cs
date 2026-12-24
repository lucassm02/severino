using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Severino.App.Resources;
using Severino.App.Services;
using Severino.App.Tray;
using Severino.Core.Configuration;
using Severino.Core.Updates;

namespace Severino.App.ViewModels;

/// <summary>
/// New versions: asks GitHub 30 s after start and then once a day, shows the notice at the top
/// of the window and in Settings › Sobre, and installs one by running its verified setup.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    private readonly ConfigService _config;
    private readonly TrayService _tray;
    private readonly Lazy<ShellService> _shell;
    private readonly ILogger<UpdatesViewModel> _logger;
    private readonly UpdateChecker _checker;
    private readonly UpdateDownloader _downloader = new(Http);

    public UpdatesViewModel(ConfigService config, TrayService tray, Lazy<ShellService> shell, ILogger<UpdatesViewModel> logger)
    {
        _config = config;
        _tray = tray;
        _shell = shell;
        _logger = logger;
        var assembly = typeof(UpdatesViewModel).Assembly;
        var version = assembly.GetName().Version ?? new Version(0, 0, 0);
        var full = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? version.ToString(3);
        _checker = new UpdateChecker(Http, version, UpdateChecker.IsCandidate(full));
        CurrentVersion = UpdateChecker.DisplayVersion(full);
        AutoCheck = config.Current.Settings.CheckForUpdates;
        UpdateLastCheckText();
    }

    /// <summary>"0.9.0", or "0.9.0-rc.1" in a release candidate.</summary>
    public string CurrentVersion { get; }

    /// <summary>A newer release the person has not skipped; null when there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate), nameof(BannerTitle), nameof(InstallText))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(SkipCommand), nameof(OpenReleasePageCommand))]
    public partial ReleaseInfo? Available { get; set; }

    public bool HasUpdate => Available is not null;

    /// <summary>The notice at the top of the window.</summary>
    [ObservableProperty]
    public partial bool IsBannerOpen { get; set; }

    public string BannerTitle => Available is { } r ? string.Format(Strings.Updates_BannerTitle, r.Version.ToString(3)) : "";

    /// <summary>Strings.Updates_UpdateNow, or, without a setup GitHub can vouch for, the release page.</summary>
    public string InstallText => Available?.Installer?.Sha256 is null ? Strings.Updates_DownloadOnGitHub : Strings.Updates_UpdateNow;

    /// <summary>Under the title: the installed version, the download, or what went wrong.</summary>
    [ObservableProperty]
    public partial string BannerMessage { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(CheckNowCommand), nameof(SkipCommand))]
    public partial bool IsDownloading { get; set; }

    /// <summary>From 0 to 100.</summary>
    [ObservableProperty]
    public partial double DownloadProgress { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    public partial bool IsChecking { get; set; }

    /// <summary>Settings › Sobre: the result of the last check.</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial string LastCheckText { get; set; } = "";

    [ObservableProperty]
    public partial bool AutoCheck { get; set; }

    partial void OnAutoCheckChanged(bool value) =>
        _config.Update(c => c with { Settings = c.Settings with { CheckForUpdates = value } });

    /// <summary>The first check 30 s after start, then a look every hour for a day-old answer.</summary>
    public void Start() => _ = RunAsync();

    private async Task RunAsync()
    {
#if DEBUG
        // A dev build is always "old" next to the releases; Procurar agora still works.
        await Task.CompletedTask;
#else
        await Task.Delay(TimeSpan.FromSeconds(30));
        // Always once per start: what GitHub said before is not kept, only when it said it.
        if (AutoCheck)
            await CheckAsync(manual: false);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync())
        {
            if (AutoCheck && UpdatePolicy.IsDue(_config.Current.State.LastUpdateCheck, DateTimeOffset.Now))
                await CheckAsync(manual: false);
        }
#endif
    }

    private bool CanCheck() => !IsChecking && !IsDownloading;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckNowAsync() => CheckAsync(manual: true);

    private async Task CheckAsync(bool manual)
    {
        if (IsChecking || IsDownloading)
            return;
        IsChecking = true;
        StatusText = Strings.Updates_Checking;
        try
        {
            var latest = await _checker.GetLatestAsync();
            _config.Update(c => c with { State = c.State with { LastUpdateCheck = DateTimeOffset.Now } });
            UpdateLastCheckText();
            Show(latest, manual);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UpdateCheckException or System.Text.Json.JsonException)
        {
            _logger.LogInformation("Update check failed: {Error}", ex.Message);
            // Offline is normal: only someone who pressed the button hears about it.
            StatusText = manual ? string.Format(Strings.Updates_CheckFailed, ex.Message) : Describe(Available);
        }
        finally
        {
            IsChecking = false;
        }
    }

    private void Show(ReleaseInfo latest, bool manual)
    {
        var newer = _checker.IsNewer(latest);
        // Someone who asks sees a skipped version again; the automatic check respects the skip.
        Available = newer && (manual || UpdatePolicy.ShouldOffer(latest, _checker, _config.Current.State.SkippedVersion))
            ? latest
            : null;
        StatusText = Describe(Available);
        if (Available is not { } release)
            return;

        BannerMessage = string.Format(Strings.Updates_BannerMessage, CurrentVersion);
        IsBannerOpen = true;

        var version = release.Version.ToString(3);
        if (_config.Current.State.NotifiedVersion == version)
            return;
        // The window shows the notice already; the tray speaks only when it is hidden.
        if (Application.Current?.MainWindow is not { IsVisible: true })
            _tray.ShowInfo(string.Format(Strings.Updates_BannerTitle, version), Strings.Updates_TrayMessage, () => _shell.Value.ShowMainWindow());
        _config.Update(c => c with { State = c.State with { NotifiedVersion = version } });
    }

    private string Describe(ReleaseInfo? available) => available is { } r
        ? string.Format(Strings.Updates_Available, r.Version.ToString(3), CurrentVersion)
        : _config.Current.State.LastUpdateCheck is null ? "" : Strings.Updates_UpToDate;

    private void UpdateLastCheckText()
    {
        if (_config.Current.State.LastUpdateCheck is not { } last)
        {
            LastCheckText = "";
            return;
        }
        var local = last.ToLocalTime();
        var day = local.Date == DateTime.Today ? Strings.Updates_Today
            : local.Date == DateTime.Today.AddDays(-1) ? Strings.Updates_Yesterday
            : local.ToString("d", CultureInfo.CurrentCulture);
        LastCheckText = string.Format(Strings.Updates_LastCheck, day, local.ToString("t", CultureInfo.CurrentCulture));
    }

    private bool HasUpdateIdle() => Available is not null && !IsDownloading;

    [RelayCommand(CanExecute = nameof(HasUpdateIdle))]
    private async Task InstallAsync()
    {
        if (Available is not { } release)
            return;
        if (release.Installer is not { Sha256: not null } installer)
        {
            OpenReleasePage();
            return;
        }

        var version = release.Version.ToString(3);
        var size = installer.Size > 0 ? string.Format(Strings.Updates_Size, installer.Size / (1024 * 1024)) : "";
        if (!await DialogService.ConfirmAsync(Strings.Updates_ConfirmTitle,
                string.Format(Strings.Updates_Confirm, version, size),
                Strings.Updates_ConfirmButton))
            return;

        IsBannerOpen = true;
        IsDownloading = true;
        DownloadProgress = 0;
        BannerMessage = string.Format(Strings.Updates_Downloading, version);
        string setup;
        try
        {
            setup = await _downloader.DownloadAsync(installer, UpdateDownloader.DefaultDirectory,
                new Progress<double>(p => DownloadProgress = p * 100));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UpdateDownloadException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Update download failed");
            BannerMessage = ex is UpdateDownloadException ? ex.Message : string.Format(Strings.Updates_DownloadFailed, ex.Message);
            return;
        }
        finally
        {
            IsDownloading = false;
        }

        try
        {
            // The setup asks for the UAC, closes nothing (the app is gone by then) and, with
            // RELAUNCH, opens the new version as this user when it is done.
            Process.Start(new ProcessStartInfo(setup, "/SILENT /SP- /NORESTART /RELAUNCH=1") { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            _logger.LogWarning(ex, "Could not start the setup");
            BannerMessage = string.Format(Strings.Updates_SetupFailed, ex.Message);
            return;
        }
        _logger.LogInformation("Installing {Version}; exiting", version);
        await _shell.Value.ExitAsync();
    }

    [RelayCommand(CanExecute = nameof(HasUpdate))]
    private void OpenReleasePage()
    {
        if (Available is { } release)
            Process.Start(new ProcessStartInfo(release.Page.AbsoluteUri) { UseShellExecute = true });
    }

    /// <summary>Hides the notice until the app starts again; Settings › Sobre still offers the update.</summary>
    [RelayCommand]
    private void Dismiss() => IsBannerOpen = false;

    /// <summary>No notice for this version again; a newer one brings it back.</summary>
    [RelayCommand(CanExecute = nameof(HasUpdateIdle))]
    private void Skip()
    {
        if (Available is not { } release)
            return;
        _config.Update(c => c with { State = c.State with { SkippedVersion = release.Version.ToString(3) } });
        Available = null;
        IsBannerOpen = false;
        StatusText = string.Format(Strings.Updates_Skipped, release.Version.ToString(3));
    }
}
