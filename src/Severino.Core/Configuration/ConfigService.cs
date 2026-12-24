namespace Severino.Core.Configuration;

/// <summary>Holds the config in use and persists every change.</summary>
public sealed class ConfigService(ConfigStore store)
{
    private readonly Lock _gate = new();
    private SeverinoConfig _current = new();

    public event EventHandler<SeverinoConfig>? Changed;

    public SeverinoConfig Current
    {
        get { lock (_gate) return _current; }
    }

    public string Directory => store.Directory;

    public ConfigLoadResult Load()
    {
        var result = store.Load();
        lock (_gate) _current = result.Config;
        return result;
    }

    /// <summary>The config as it was before each of the last changes, newest first.</summary>
    public IReadOnlyList<ConfigBackup> Backups() => store.Backups();

    public SeverinoConfig Update(Func<SeverinoConfig, SeverinoConfig> change)
    {
        SeverinoConfig updated;
        lock (_gate)
        {
            updated = Environments.Settle(_current, change(_current));
            if (updated == _current)
                return updated;
            // What the app notes about itself is not worth a copy: it would push out the ones that are.
            store.Save(updated, backUp: updated with { State = _current.State } != _current);
            _current = updated;
        }
        Changed?.Invoke(this, updated);
        return updated;
    }
}
