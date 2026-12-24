using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Severino.App.Resources;
using Severino.Core.Configuration;
using Severino.Core.Routes;

namespace Severino.App.ViewModels;

/// <summary>A copy to go back to, and what going back does.</summary>
public sealed class RestoreRow(RestorePlan plan, DateTimeOffset now)
{
    public RestorePlan Plan { get; } = plan;

    /// <summary>"Hoje, 14:32": when the change that left this copy was made.</summary>
    public string When { get; } = Describe(plan.Time.ToLocalTime(), now.ToLocalTime());

    /// <summary>"1 volta · 2 saem".</summary>
    public string Summary { get; } = string.Join(" · ", new[]
    {
        Count(plan, ProjectChange.Added, Strings.Restore_AddedOne, Strings.Restore_AddedMany),
        Count(plan, ProjectChange.Removed, Strings.Restore_RemovedOne, Strings.Restore_RemovedMany),
        Count(plan, ProjectChange.Changed, Strings.Restore_ChangedOne, Strings.Restore_ChangedMany),
    }.OfType<string>());

    public IReadOnlyList<RestoreSection> Sections { get; } =
    [
        .. new[] { (ProjectChange.Added, Strings.Restore_Added), (ProjectChange.Removed, Strings.Restore_Removed), (ProjectChange.Changed, Strings.Restore_Changed) }
            .Select(s => new RestoreSection(s.Item2, [.. plan.Items.Where(i => i.Change == s.Item1).Select(Line)]))
            .Where(s => s.Lines.Count > 0),
    ];

    public override string ToString() => $"{When}, {Summary}";

    private static string? Count(RestorePlan plan, ProjectChange change, string one, string many) =>
        plan.Items.Count(i => i.Change == change) switch { 0 => null, 1 => one, var n => string.Format(many, n) };

    private static string Line(ProjectItem item) => string.Format(Strings.Project_ItemLine, item.Kind switch
    {
        ProjectItemKind.Route => Strings.Project_KindRoute,
        ProjectItemKind.Service => Strings.Project_KindService,
        _ => Strings.Project_KindDns,
    }, item.Name, item.Detail);

    private static string Describe(DateTimeOffset time, DateTimeOffset now)
    {
        var hour = time.ToString("t", CultureInfo.CurrentCulture);
        return time.Date == now.Date ? string.Format(Strings.Restore_Today, hour)
            : time.Date == now.Date.AddDays(-1) ? string.Format(Strings.Restore_Yesterday, hour)
            : $"{time.ToString("d", CultureInfo.CurrentCulture)}, {hour}";
    }
}

public sealed record RestoreSection(string Title, IReadOnlyList<string> Lines);

/// <summary>"Versões anteriores": the copies Severino keeps of its config, and going back to one.</summary>
public sealed partial class RestoreViewModel : ObservableObject
{
    private readonly ConfigService _config;

    public RestoreViewModel(ConfigService config, TimeProvider? time = null)
    {
        _config = config;
        var now = (time ?? TimeProvider.System).GetLocalNow();
        Rows = [.. RestorePlan.For(config.Current, config.Backups()).Select(p => new RestoreRow(p, now))];
        Selected = Rows.FirstOrDefault();
    }

    public IReadOnlyList<RestoreRow> Rows { get; }

    public bool HasRows => Rows.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    public partial RestoreRow? Selected { get; set; }

    /// <summary>The copy gone back to, once it was.</summary>
    public RestorePlan? Restored { get; private set; }

    public event EventHandler<bool>? CloseRequested;

    private bool CanRestore() => Selected is not null;

    /// <summary>The config of now becomes the newest copy, so this can be undone here too.</summary>
    [RelayCommand(CanExecute = nameof(CanRestore))]
    private void Restore()
    {
        Restored = Selected!.Plan;
        _config.Update(Restored.Apply);
        CloseRequested?.Invoke(this, true);
    }
}
