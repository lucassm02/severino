using System.Globalization;
using Severino.App.ViewModels;
using Severino.Core.Configuration;
using Severino.Core.Routes;

namespace Severino.Tests.Routes;

public sealed class RestorePlanTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "severino-tests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 15, 0, 0, TimeSpan.Zero);
    private static readonly RouteEntry App = new() { Domain = "meuapp.sev", Target = "http://localhost:3000" };
    private static readonly RouteEntry Api = new() { Domain = "api.sev", Target = "http://localhost:8080" };
    private static readonly DnsEntry Db = new() { Names = ["banco.interno"], Address = "10.0.0.8" };

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static ConfigBackup Backup(int minutesAgo, SeverinoConfig config) => new(Now.AddMinutes(-minutesAgo), config);

    [Fact]
    public void Says_what_returns_leaves_and_changes()
    {
        var now = new SeverinoConfig { Routes = [App with { Target = "http://localhost:4000" }, Api] };

        var plan = Assert.Single(RestorePlan.For(now, [Backup(1, new SeverinoConfig { Routes = [App], DnsEntries = [Db] })]));

        Assert.Equal(
            [(ProjectChange.Added, "banco.interno"), (ProjectChange.Changed, "meuapp.sev"), (ProjectChange.Removed, "api.sev")],
            plan.Items.Select(i => (i.Change, i.Name)).Order());
    }

    [Fact]
    public void Copies_that_bring_nothing_are_left_out()
    {
        var both = new SeverinoConfig { Routes = [App, Api] };
        var one = new SeverinoConfig { Routes = [App] };

        // From the newest: only the theme changed, the api was added, only a port changed, and before it all.
        var plans = RestorePlan.For(both, [
            Backup(1, both with { Settings = new AppSettings { Theme = AppTheme.Dark } }),
            Backup(2, one),
            Backup(3, one with { Settings = new AppSettings { HttpPort = 8080 } }),
            Backup(4, both),
            Backup(5, new SeverinoConfig()),
        ]);

        Assert.Equal([Now.AddMinutes(-2), Now.AddMinutes(-5)], plans.Select(p => p.Time));
    }

    [Fact]
    public void Going_back_keeps_the_settings_and_can_be_undone()
    {
        var config = new ConfigService(new ConfigStore(_dir));
        config.Load();
        config.Update(c => c with { Routes = [App], DnsEntries = [Db] });
        config.Update(c => c with { Routes = [App, Api], Settings = c.Settings with { Theme = AppTheme.Dark } });
        config.Update(c => c with { Routes = [], DnsEntries = [] });
        var window = new RestoreViewModel(config);
        bool? closed = null;
        window.CloseRequested += (_, restored) => closed = restored;

        Assert.Equal(2, window.Rows[0].Plan.Copy.Routes.Count);
        window.Selected = window.Rows[1];
        window.RestoreCommand.Execute(null);

        Assert.True(closed);
        Assert.Equal(["meuapp.sev"], config.Current.Routes.Select(r => r.Domain));
        Assert.Single(config.Current.DnsEntries);
        Assert.Equal(AppTheme.Dark, config.Current.Settings.Theme);

        // What was there a moment ago is the first in the list now.
        var undo = new RestoreViewModel(config);
        undo.RestoreCommand.Execute(null);
        Assert.Empty(config.Current.Routes);
    }

    [Fact]
    public void Without_copies_there_is_nothing_to_restore()
    {
        var config = new ConfigService(new ConfigStore(_dir));
        config.Load();
        var window = new RestoreViewModel(config);

        Assert.False(window.HasRows);
        Assert.False(window.RestoreCommand.CanExecute(null));
    }

    [Fact]
    public void The_list_reads_as_dates_and_counts()
    {
        var plan = Assert.Single(RestorePlan.For(new SeverinoConfig { Routes = [Api] }, [Backup(0, new SeverinoConfig { Routes = [App], DnsEntries = [Db] })]));
        var time = plan.Time.ToLocalTime();

        Assert.Equal($"Hoje, {time.ToString("t", CultureInfo.CurrentCulture)}", new RestoreRow(plan, Now).When);
        Assert.StartsWith("Ontem", new RestoreRow(plan, Now.AddDays(1)).When);
        var row = new RestoreRow(plan, Now);
        Assert.Equal("2 voltam · 1 sai", row.Summary);
        Assert.Equal(["Volta", "Sai"], row.Sections.Select(s => s.Title));
    }
}
