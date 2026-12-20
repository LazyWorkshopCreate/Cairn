namespace Cairn.Server.Hosting;

internal sealed class LanAccessState(ServerStorage storage, ServerInstanceSettings startup,
    bool hostManaged, bool effectiveLanListening, bool effectiveLanHttpEnabled)
{
    private readonly object gate = new();

    public bool HostManaged { get; } = hostManaged;
    public bool EffectiveLanHttpEnabled { get; } = effectiveLanHttpEnabled;
    public bool ConfiguredLanEnabled { get; } = startup.LanEnabled ?? false;

    public LanSettings Read()
    {
        lock (gate)
            return Describe(ServerInstanceSettings.Read(storage.DataPath));
    }

    public LanSettings Update(bool enabled)
    {
        lock (gate)
        {
            if (HostManaged) throw new InvalidOperationException("LAN access is host-managed.");
            // The process holds the data directory lock, excluding startup and offline restore.
            var updated = ServerInstanceSettings.Read(storage.DataPath) with { LanEnabled = enabled };
            updated.Save(storage.DataPath);
            return Describe(updated);
        }
    }

    private LanSettings Describe(ServerInstanceSettings settings)
    {
        var enabled = settings.LanEnabled ?? false;
        return new(enabled, effectiveLanListening, EffectiveLanHttpEnabled,
            !HostManaged && enabled != ConfiguredLanEnabled, HostManaged);
    }

    internal sealed record LanSettings(bool Enabled, bool EffectiveLanListening, bool EffectiveLanHttpEnabled,
        bool RestartRequired, bool HostManaged);
}
