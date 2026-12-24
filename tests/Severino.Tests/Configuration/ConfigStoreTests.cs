using System.Text;
using Severino.Core.Configuration;

namespace Severino.Tests.Configuration;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "severino-tests", Guid.NewGuid().ToString("N"));
    private readonly SteppingTimeProvider _time = new();
    private readonly ConfigStore _store;

    public ConfigStoreTests() => _store = new ConfigStore(_dir, _time);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Load_without_file_returns_defaults_and_writes_nothing()
    {
        var result = _store.Load();

        Assert.Equal(ConfigLoadStatus.Defaults, result.Status);
        Assert.Equal(80, result.Config.Settings.HttpPort);
        Assert.Equal(443, result.Config.Settings.HttpsPort);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void Save_then_load_round_trips()
    {
        var config = new SeverinoConfig
        {
            Settings = new AppSettings { HttpPort = 8080, Theme = AppTheme.Dark, StartMinimized = true },
            State = new AppState { CloseToTrayHintShown = true },
            Routes = [new RouteEntry { Domain = "meuapp.sev", Target = "http://127.0.0.1:3000", Https = true }],
        };

        _store.Save(config);
        var loaded = _store.Load();

        Assert.Equal(ConfigLoadStatus.Loaded, loaded.Status);
        Assert.Equal(8080, loaded.Config.Settings.HttpPort);
        Assert.Equal(AppTheme.Dark, loaded.Config.Settings.Theme);
        Assert.True(loaded.Config.Settings.StartMinimized);
        Assert.Equal(config.State.CloseToTrayHintShown, loaded.Config.State.CloseToTrayHintShown);
        Assert.Equal(config.Routes.Single(), loaded.Config.Routes.Single());
    }

    [Fact]
    public void Save_writes_camel_case_utf8_without_bom()
    {
        _store.Save(new SeverinoConfig());

        var bytes = File.ReadAllBytes(_store.FilePath);
        Assert.NotEqual(0xEF, bytes[0]);
        var json = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"httpPort\": 80", json);
        Assert.Contains("\"theme\": \"auto\"", json);
    }

    [Fact]
    public void Save_keeps_only_the_last_backups_of_a_day()
    {
        for (var i = 0; i < ConfigStore.MaxBackups + 8; i++)
            _store.Save(new SeverinoConfig { Settings = new AppSettings { HttpPort = 8000 + i } });

        var backups = Directory.GetFiles(_store.BackupDirectory);
        // One more: the last of the day among the older ones.
        Assert.Equal(ConfigStore.MaxBackups + 1, backups.Length);
        // The newest backup is the file as it was before the last save.
        var newest = backups.Order(StringComparer.Ordinal).Last();
        Assert.Contains($"\"httpPort\": {8000 + ConfigStore.MaxBackups + 6}", File.ReadAllText(newest));
        Assert.Contains($"\"httpPort\": {8000 + ConfigStore.MaxBackups + 7}", File.ReadAllText(_store.FilePath));
    }

    [Fact]
    public void Older_days_keep_their_last_backup_for_two_weeks()
    {
        for (var day = 0; day < 30; day++)
        {
            _store.Save(new SeverinoConfig { Settings = new AppSettings { HttpPort = 8000 + day } });
            _store.Save(new SeverinoConfig { Settings = new AppSettings { HttpPort = 9000 + day } });
            _time.Skip(TimeSpan.FromDays(1));
        }

        var backups = _store.Backups();

        Assert.Equal(backups.OrderByDescending(b => b.Time), backups);
        Assert.InRange(backups.Count, ConfigStore.MaxBackups, ConfigStore.MaxBackups + ConfigStore.BackupDays);
        // Beyond the most recent ones, no day appears twice and none is older than the limit.
        var older = backups.Skip(ConfigStore.MaxBackups).ToList();
        Assert.NotEmpty(older);
        Assert.Equal(older.Count, older.Select(b => b.Time.Date).Distinct().Count());
        Assert.All(older, b => Assert.True(b.Time > backups[0].Time.AddDays(-ConfigStore.BackupDays - 1)));
    }

    [Fact]
    public void Backups_leave_out_what_cannot_be_read()
    {
        _store.Save(new SeverinoConfig { Settings = new AppSettings { HttpPort = 8001 } });
        _store.Save(new SeverinoConfig { Settings = new AppSettings { HttpPort = 8002 } });
        File.WriteAllText(Path.Combine(_store.BackupDirectory, "config-20260101-000000-000.json"), "{ruim");
        File.WriteAllText(Path.Combine(_store.BackupDirectory, "config-copia-minha.json"), "{\"version\": 1}");

        var backup = Assert.Single(_store.Backups());

        Assert.Equal(8001, backup.Config.Settings.HttpPort);
        Assert.Equal(new DateTime(2026, 10, 9), backup.Time.Date);
    }

    [Fact]
    public void Save_leaves_no_temp_file_behind()
    {
        _store.Save(new SeverinoConfig());
        _store.Save(new SeverinoConfig());

        Assert.Equal([ConfigStore.FileName], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"version\": 1, \"settings\": null}")]
    [InlineData("{\"version\": 0}")]
    [InlineData("")]
    public void Load_quarantines_unreadable_file_and_returns_defaults(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_store.FilePath, content);

        var result = _store.Load();

        Assert.Equal(ConfigLoadStatus.Recovered, result.Status);
        Assert.Equal(new AppSettings().HttpPort, result.Config.Settings.HttpPort);
        Assert.False(File.Exists(_store.FilePath));
        Assert.Equal(content, File.ReadAllText(result.QuarantinedPath!));
    }

    [Fact]
    public void Load_rejects_newer_version_without_touching_the_file()
    {
        Directory.CreateDirectory(_dir);
        const string content = "{\"version\": 99}";
        File.WriteAllText(_store.FilePath, content);

        var ex = Assert.Throws<UnsupportedConfigVersionException>(() => _store.Load());

        Assert.Equal(99, ex.Version);
        Assert.Equal(content, File.ReadAllText(_store.FilePath));
    }

    [Fact]
    public void Load_fills_missing_properties_with_defaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_store.FilePath, "{\"version\": 1, \"settings\": {\"httpPort\": 8080}}");

        var result = _store.Load();

        Assert.Equal(ConfigLoadStatus.Loaded, result.Status);
        Assert.Equal(8080, result.Config.Settings.HttpPort);
        Assert.Equal(443, result.Config.Settings.HttpsPort);
        Assert.Empty(result.Config.Routes);
    }

    /// <summary>Advances one second per read so backup names never collide.</summary>
    private sealed class SteppingTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

        public void Skip(TimeSpan time) => _now += time;
        public override DateTimeOffset GetUtcNow() => _now = _now.AddSeconds(1);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
