using System.Text.Json;

namespace Cairn.Server.Hosting;

internal sealed record ServerInstanceSettings(Guid InstanceId, int Port, bool? LanEnabled = null)
{
    public bool? EffectiveLanEnabled { get; init; }

    internal const int DefaultPort = 18760;

    internal static ServerInstanceSettings Read(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "server.json");
        if (!File.Exists(path)) return new(Guid.NewGuid(), DefaultPort);

        var settings = JsonSerializer.Deserialize<ServerInstanceSettings>(File.ReadAllText(path), JsonSerializerOptions.Web);
        if (settings is null || settings.InstanceId == Guid.Empty || settings.Port is < 1 or > 65535)
            throw new InvalidOperationException("server.json must define a valid instanceId and port.");
        return settings;
    }

    internal void Save(string dataDirectory)
    {
        var destination = Path.Combine(dataDirectory, "server.json");
        var temporary = Path.Combine(dataDirectory, $".server-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = DataDirectory.CreateFile(temporary))
                JsonSerializer.Serialize(stream, this, JsonSerializerOptions.Web);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
