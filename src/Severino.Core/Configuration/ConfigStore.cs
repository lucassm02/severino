using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Severino.Core.Resources;

namespace Severino.Core.Configuration;

public enum ConfigLoadStatus
{
    /// <summary>No config file yet; defaults were returned.</summary>
    Defaults,
    Loaded,
    /// <summary>The file was unreadable; it was moved aside and defaults were returned.</summary>
    Recovered,
}

public sealed record ConfigLoadResult(SeverinoConfig Config, ConfigLoadStatus Status, string? QuarantinedPath = null);

/// <summary>A copy of <c>config.json</c> as it was before a change made at <paramref name="Time"/>.</summary>
public sealed record ConfigBackup(DateTimeOffset Time, SeverinoConfig Config);

/// <summary>Thrown when the file was written by a newer Severino; it is left untouched.</summary>
public sealed class UnsupportedConfigVersionException(int version)
    : Exception(string.Format(Strings.Config_TooNew, version, SeverinoConfig.CurrentVersion))
{
    public int Version { get; } = version;
}

/// <summary>
/// Reads and writes <c>config.json</c>. Writes are atomic (temp file + move) and the
/// previous file is kept in <c>backups/</c>: the last <see cref="MaxBackups"/>, and before them
/// the last one of each day, for <see cref="BackupDays"/> days.
/// </summary>
public sealed class ConfigStore(string directory, TimeProvider? time = null)
{
    public const string FileName = "config.json";
    public const int MaxBackups = 20;
    public const int BackupDays = 14;

    private const string TimestampFormat = "yyyyMMdd-HHmmss-fff";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Severino");

    public string Directory { get; } = directory;
    public string FilePath => Path.Combine(Directory, FileName);
    public string BackupDirectory => Path.Combine(Directory, "backups");

    public ConfigLoadResult Load()
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath))
                return new(new SeverinoConfig(), ConfigLoadStatus.Defaults);

            SeverinoConfig? config;
            try
            {
                config = JsonSerializer.Deserialize(File.ReadAllBytes(FilePath), ConfigJsonContext.Default.SeverinoConfig);
            }
            catch (JsonException)
            {
                config = null;
            }

            if (config is { Version: > SeverinoConfig.CurrentVersion })
                throw new UnsupportedConfigVersionException(config.Version);

            if (config is null || config.Version < 1)
                return new(new SeverinoConfig(), ConfigLoadStatus.Recovered, Quarantine());

            return new(Migrate(config), ConfigLoadStatus.Loaded);
        }
    }

    /// <param name="backUp">False when nothing the person would want back changes, such as the date of the last update check.</param>
    public void Save(SeverinoConfig config, bool backUp = true)
    {
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(Directory);

            if (backUp && File.Exists(FilePath))
                BackUpCurrentFile();

            var tempPath = FilePath + ".tmp";
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(config, ConfigJsonContext.Default.SeverinoConfig));
            File.Move(tempPath, FilePath, overwrite: true);
        }
    }

    /// <summary>The copies, newest first. One that cannot be read, or from a newer version, is left out.</summary>
    public IReadOnlyList<ConfigBackup> Backups()
    {
        lock (_gate)
        {
            var result = new List<ConfigBackup>();
            foreach (var path in BackupFiles().Reverse())
            {
                if (TimeOf(path) is not { } time)
                    continue;
                try
                {
                    if (JsonSerializer.Deserialize(File.ReadAllBytes(path), ConfigJsonContext.Default.SeverinoConfig) is { Version: >= 1 and <= SeverinoConfig.CurrentVersion } config)
                        result.Add(new(time, Migrate(config)));
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                }
            }
            return result;
        }
    }

    /// <summary>Oldest first: the timestamp in the name sorts by time.</summary>
    private IReadOnlyList<string> BackupFiles() =>
        System.IO.Directory.Exists(BackupDirectory) ? [.. System.IO.Directory.GetFiles(BackupDirectory, "config-*.json").Order(StringComparer.Ordinal)] : [];

    private DateTimeOffset? TimeOf(string path)
    {
        var text = Path.GetFileNameWithoutExtension(path)["config-".Length..];
        if (!DateTime.TryParseExact(text, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return null;
        return new DateTimeOffset(local, _time.LocalTimeZone.GetUtcOffset(local));
    }

    /// <summary>Upgrades older file versions to <see cref="SeverinoConfig.CurrentVersion"/>.</summary>
    private static SeverinoConfig Migrate(SeverinoConfig config) => config.Version switch
    {
        SeverinoConfig.CurrentVersion => config,
        _ => throw new UnreachableException($"No migration from version {config.Version}."),
    };

    private void BackUpCurrentFile()
    {
        System.IO.Directory.CreateDirectory(BackupDirectory);
        File.Copy(FilePath, Path.Combine(BackupDirectory, $"config-{Timestamp()}.json"), overwrite: true);

        var older = BackupFiles().SkipLast(MaxBackups).Select(path => (Path: path, TimeOf(path)?.Date)).Where(b => b.Date is not null).ToList();
        var oldest = _time.GetLocalNow().Date.AddDays(-BackupDays);
        foreach (var (path, date) in older)
        {
            if (date < oldest || older.Last(b => b.Date == date).Path != path)
                File.Delete(path);
        }
    }

    private string Quarantine()
    {
        var path = Path.Combine(Directory, $"config.invalid-{Timestamp()}.json");
        File.Move(FilePath, path, overwrite: true);
        return path;
    }

    private string Timestamp() => _time.GetLocalNow().ToString(TimestampFormat, CultureInfo.InvariantCulture);
}
