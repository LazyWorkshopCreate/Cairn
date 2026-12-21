namespace Cairn.Server.Hosting;

internal static class DataDirectory
{
    internal const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal const UnixFileMode DirectoryMode = FileMode | UnixFileMode.UserExecute;

    internal static string Resolve(string? configured) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
        ? DefaultPath()
        : configured));

    private static string DefaultPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "Cairn");
        if (OperatingSystem.IsLinux())
            return LinuxDefaultPath(home, Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cairn");
    }

    internal static string LinuxDefaultPath(string home, string? xdg)
    {
        var parent = xdg is not null && Path.IsPathFullyQualified(xdg) ? xdg : Path.Combine(home, ".local", "share");
        var legacy = Path.Combine(parent, "Cairn");
        var preview = Path.Combine(parent, "cairn");
        return IsPopulated(legacy) || !IsPopulated(preview) ? legacy : preview;

        static bool IsPopulated(string root) => File.Exists(Path.Combine(root, "server.json"))
            || new[] { "keys", "blobs", "pgdata" }.Any(name =>
                Directory.Exists(Path.Combine(root, name)) && Directory.EnumerateFileSystemEntries(Path.Combine(root, name)).Any());
    }

    internal static void CreatePrivate(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else
        {
            Directory.CreateDirectory(path, DirectoryMode);
            File.SetUnixFileMode(path, DirectoryMode);
        }
    }

    internal static FileStream Acquire(string directory)
    {
        CreatePrivate(directory);
        try
        {
            return new FileStream(Path.Combine(directory, ".cairn.lock"), Options(System.IO.FileMode.OpenOrCreate, FileShare.None));
        }
        catch (IOException error)
        {
            throw new InvalidOperationException("Could not lock the data directory. Stop the Cairn daemon before offline maintenance.", error);
        }
    }

    internal static FileStream CreateFile(string path) =>
        new(path, Options(System.IO.FileMode.CreateNew, FileShare.None));

    private static FileStreamOptions Options(System.IO.FileMode mode, FileShare share)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = share };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileMode;
        return options;
    }
}

internal sealed record ServerStorage(string DataPath, string BlobPath, string Connection, bool Embedded, string? PgBin = null)
{
    internal string KeyPath => Path.Combine(DataPath, "keys");

    internal static ServerStorage Open(IConfiguration config, string? dataPath = null)
    {
        var root = DataDirectory.Resolve(dataPath ?? config["CAIRN_DATA_DIR"]);
        var blobs = config["Blob:RootPath"];
        var connection = config.GetConnectionString("Main");
        var embedded = (config["CAIRN_DB_MODE"]?.Trim().ToUpperInvariant()) switch
        {
            null or "" => string.IsNullOrWhiteSpace(connection),
            "EMBEDDED" => true,
            "EXTERNAL" when !string.IsNullOrWhiteSpace(connection) => false,
            "EXTERNAL" => throw new InvalidOperationException("CAIRN_DB_MODE=External requires ConnectionStrings__Main."),
            _ => throw new InvalidOperationException("CAIRN_DB_MODE must be Embedded or External.")
        };
        return new ServerStorage(root,
            Path.GetFullPath(string.IsNullOrWhiteSpace(blobs) ? Path.Combine(root, "blobs") : blobs),
            embedded ? "" : connection!, embedded);
    }
}
