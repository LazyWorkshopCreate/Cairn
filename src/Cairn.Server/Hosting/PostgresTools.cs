using System.Diagnostics;

namespace Cairn.Server.Hosting;

internal static class PostgresTools
{
    private static readonly string[] Required = ["initdb", "pg_ctl", "postgres", "pg_dump", "pg_restore", "pg_isready", "psql"];

    internal static string Find(IConfiguration config, string? resolved = null)
    {
        if (resolved is not null) return resolved;
        var explicitPath = config["CAIRN_PG_BIN_DIR"];
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var path = Path.GetFullPath(explicitPath);
            if (Complete(path)) return path;
            throw new InvalidOperationException("CAIRN_PG_BIN_DIR must point to a complete PostgreSQL 18 bin directory.");
        }

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "postgres", "bin"),
            OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "PostgreSQL", "18", "bin") : "/usr/lib/postgresql/18/bin",
            "/opt/homebrew/opt/postgresql@18/bin", "/usr/local/opt/postgresql@18/bin", "/Library/PostgreSQL/18/bin"
        };
        return candidates.FirstOrDefault(Complete)
            ?? throw new InvalidOperationException("PostgreSQL 18 tools are required. Install them or set CAIRN_PG_BIN_DIR.");
    }

    internal static ProcessStartInfo BackupTool(IConfiguration config, string? resolved, string tool)
    {
        if (resolved is not null || !string.IsNullOrWhiteSpace(config["CAIRN_PG_BIN_DIR"]))
            return StartInfo(Find(config, resolved), tool);
        if (config["CAIRN_PG_BIN"] is { Length: > 0 } legacy)
            return StartInfo(legacy, tool);
        try { return StartInfo(Find(config), tool); }
        catch (InvalidOperationException) { return StartInfo("", tool); }
    }

    private static bool Complete(string path) => Required.All(tool => File.Exists(Path.Combine(path, Executable(tool))));

    private static string Executable(string tool) => OperatingSystem.IsWindows() ? tool + ".exe" : tool;

    internal static ProcessStartInfo StartInfo(string path, string tool)
    {
        var start = new ProcessStartInfo(Path.Combine(path, Executable(tool)))
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        var bundledBin = Path.Combine(AppContext.BaseDirectory, "postgres", "bin");
        if (OperatingSystem.IsLinux() && path.Length != 0 && Path.GetFullPath(path) == bundledBin)
        {
            var libraries = Path.Combine(AppContext.BaseDirectory, "postgres", "lib");
            if (Directory.Exists(libraries))
            {
                start.Environment.TryGetValue("LD_LIBRARY_PATH", out var inherited);
                start.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(inherited)
                    ? libraries : libraries + Path.PathSeparator + inherited;
            }
        }
        return start;
    }

    internal static async Task<string> RunAsync(string path, string tool, string[] arguments, CancellationToken ct,
        string? input = null)
    {
        var start = StartInfo(path, tool);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.RedirectStandardInput = input is not null;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {tool}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteLineAsync(input.AsMemory(), ct);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(ct);
            var output = await stdout;
            var error = await stderr;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(input is null
                    ? $"{tool} failed with exit code {process.ExitCode}. {error.Trim()}"
                    : $"{tool} failed to initialize embedded database authentication.");
            return output;
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            throw;
        }
    }
}
