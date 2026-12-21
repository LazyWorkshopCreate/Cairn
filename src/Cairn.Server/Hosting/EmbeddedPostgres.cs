using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Cairn.Server.Hosting;

internal sealed class EmbeddedPostgres : IAsyncDisposable
{
    private readonly string bin;
    private readonly string cluster;
    private Process? child;
    private Task? output;
    private string? socket;
    private IDisposable? job;

    private EmbeddedPostgres(ServerStorage storage, string bin)
    {
        this.bin = bin;
        cluster = Path.Combine(storage.DataPath, "pgdata");
        Storage = storage;
    }

    internal ServerStorage Storage { get; private set; }

    internal static async Task<EmbeddedPostgres?> StartAsync(ServerStorage storage, IConfiguration config, CancellationToken ct)
    {
        if (!storage.Embedded) return null;
        var runtime = new EmbeddedPostgres(storage, PostgresTools.Find(config));
        try
        {
            await runtime.StartAsync(ct);
            return runtime;
        }
        catch
        {
            await runtime.DisposeAsync();
            throw;
        }
    }

    private async Task StartAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) PostgresJob.RequireRestrictedIdentity();
        foreach (var tool in new[] { "postgres", "initdb", "pg_ctl", "pg_dump", "pg_restore" })
        {
            var version = await PostgresTools.RunAsync(bin, tool, ["--version"], ct);
            if (!System.Text.RegularExpressions.Regex.IsMatch(version, @"\(PostgreSQL\) 18(?:[.\s]|$)"))
                throw new InvalidOperationException($"Embedded Cairn requires PostgreSQL 18 ({tool}).");
        }
        if (!File.Exists(Path.Combine(cluster, "PG_VERSION")))
        {
            var staging = cluster + ".init";
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            DataDirectory.CreatePrivate(staging);
            try
            {
                await PostgresTools.RunAsync(bin, "initdb",
                    ["-D", staging, "--encoding=UTF8", "--locale-provider=libc", "--locale=C", "--username=cairn",
                        "--auth-host=reject", OperatingSystem.IsWindows() ? "--auth-local=reject" : "--auth-local=peer"], ct);
                Directory.Move(staging, cluster);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
        }
        if (File.ReadAllText(Path.Combine(cluster, "PG_VERSION")).Trim() != "18")
            throw new InvalidOperationException("Embedded pgdata requires PostgreSQL 18. Use backup/restore to migrate from another major version.");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(cluster, DataDirectory.DirectoryMode);
            await StopOrphanAsync(ct);
        }

        var connection = new NpgsqlConnectionStringBuilder
        {
            Username = "cairn", Database = "postgres", SslMode = SslMode.Disable, Timeout = 2, Pooling = false
        };
        var start = PostgresTools.StartInfo(bin, "postgres");
        var arguments = new List<string> { "-D", cluster, "-c", "timezone=Asia/Shanghai", "-c", "log_min_error_statement=panic" };
        if (OperatingSystem.IsWindows())
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            probe.ExclusiveAddressUse = true;
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            connection.Host = "127.0.0.1";
            connection.Port = ((IPEndPoint)probe.LocalEndPoint!).Port;
            connection.Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await PostgresTools.RunAsync(bin, "postgres", ["--single", "-D", cluster, "-c", "log_min_error_statement=panic", "postgres"], ct,
                $"ALTER ROLE cairn PASSWORD '{connection.Password}';");
            File.WriteAllText(Path.Combine(cluster, "cairn_hba.conf"), "host all cairn 127.0.0.1/32 scram-sha-256\n");
            arguments.AddRange(["-h", connection.Host, "-p", connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-c", "unix_socket_directories="]);
            job = PostgresJob.Create();
        }
        else
        {
            var candidate = Path.Combine(Storage.DataPath, "pgsock");
            if (!UsableSocketPath(candidate))
            {
                var name = "cairn-pg-" + Guid.NewGuid().ToString("N");
                candidate = Path.Combine(Path.GetTempPath(), name);
                if (!UsableSocketPath(candidate)) candidate = Path.Combine("/tmp", name);
            }
            DataDirectory.CreatePrivate(candidate);
            File.SetUnixFileMode(candidate, DataDirectory.DirectoryMode);
            socket = candidate;
            connection.Host = socket;
            var user = Environment.UserName;
            if (user.StartsWith('/') || user.Any(char.IsControl))
                throw new InvalidOperationException("The current OS user name cannot be used for PostgreSQL peer authentication.");
            File.WriteAllText(Path.Combine(cluster, "cairn_ident.conf"), $"cairn_owner \"{user.Replace("\"", "\"\"")}\" cairn\n");
            File.WriteAllText(Path.Combine(cluster, "cairn_hba.conf"), "local all cairn peer map=cairn_owner\n");
            arguments.AddRange(["-c", "listen_addresses=", "-c", $"unix_socket_directories=\"{socket}\"",
                "-c", "unix_socket_permissions=0700", "-c", $"ident_file={Path.Combine(cluster, "cairn_ident.conf")}"]);
        }
        arguments.AddRange(["-c", $"hba_file={Path.Combine(cluster, "cairn_hba.conf")}"]);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (OperatingSystem.IsWindows())
        {
            child = ((PostgresJob)job!).Start(start);
        }
        else
        {
            child = Process.Start(start) ?? throw new InvalidOperationException("Could not start embedded PostgreSQL.");
            output = Task.WhenAll(child.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
                child.StandardError.BaseStream.CopyToAsync(Stream.Null));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await using var admin = await ConnectAsync(connection.ConnectionString, deadline.Token);
            await using (var exists = new NpgsqlCommand("SELECT EXISTS (SELECT FROM pg_database WHERE datname = 'cairn')", admin))
            {
                if (await exists.ExecuteScalarAsync(deadline.Token) is false)
                {
                    await using var create = new NpgsqlCommand("CREATE DATABASE cairn", admin);
                    await create.ExecuteNonQueryAsync(deadline.Token);
                }
            }

            connection.Database = "cairn";
            await using var db = await ConnectAsync(connection.ConnectionString, deadline.Token);
            await using (var check = new NpgsqlCommand("""
                SELECT current_setting('server_encoding') = 'UTF8'
                    AND current_setting('TimeZone') = 'Asia/Shanghai'
                    AND (SELECT datlocprovider = 'c' AND datcollate = 'C' AND datctype = 'C'
                         FROM pg_database WHERE datname = current_database())
                    AND EXISTS (SELECT FROM pg_available_extensions WHERE name = 'pg_trgm')
                """, db))
                if (await check.ExecuteScalarAsync(deadline.Token) is not true)
                    throw new InvalidOperationException("Embedded PostgreSQL requires UTF8, libc/C, Asia/Shanghai and pg_trgm.");

            await using (var probe = await db.BeginTransactionAsync(deadline.Token))
            {
                await using var extension = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS pg_trgm", db, probe);
                await extension.ExecuteNonQueryAsync(deadline.Token);
                await using var verify = new NpgsqlCommand("SELECT public.similarity('cairn', 'cairn') = 1", db, probe);
                if (await verify.ExecuteScalarAsync(deadline.Token) is not true)
                    throw new InvalidOperationException("The embedded PostgreSQL pg_trgm extension could not be loaded.");
                await probe.RollbackAsync(deadline.Token);
            }
            connection.Pooling = true;
            Storage = Storage with { Connection = connection.ConnectionString, PgBin = bin };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Embedded PostgreSQL did not become ready. Check PostgreSQL 18 runtime files and data directory permissions.");
        }
    }

    private static bool UsableSocketPath(string path) =>
        Path.IsPathFullyQualified(path) && !path.Contains(',') && !path.Contains('"')
        && Encoding.UTF8.GetByteCount(Path.Combine(path, ".s.PGSQL.5432")) < 90;

    private async Task StopOrphanAsync(CancellationToken ct)
    {
        var file = Path.Combine(cluster, "postmaster.pid");
        if (!File.Exists(file)) return;

        // pg_ctl status only checks liveness. A stale PID may now belong to another process.
        // Leave dead PIDs to PostgreSQL's normal startup recovery.
        var lines = await File.ReadAllLinesAsync(file, ct);
        if (lines.Length == 0 || !int.TryParse(lines[0], out var pid) || pid <= 1) return;
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            if (lines.Length < 5 || lines[1] != cluster || !long.TryParse(lines[2], out var started)
                || lines[3] != "5432" || !Path.IsPathFullyQualified(lines[4])
                || process.ProcessName != "postgres"
                || Math.Abs(new DateTimeOffset(process.StartTime).ToUnixTimeSeconds() - started) > 5)
                throw new InvalidOperationException("Cannot verify embedded PostgreSQL process identity. Check postmaster.pid before restarting.");

            // PostgreSQL writes the same PID, cluster, start time, port and socket to both locks.
            var socketLock = Path.Combine(lines[4], ".s.PGSQL.5432.lock");
            if (!File.Exists(socketLock) || !File.ReadLines(socketLock).Take(5).SequenceEqual(lines.Take(5))
                || process.HasExited || !File.ReadLines(file).Take(5).SequenceEqual(lines.Take(5)))
                throw new InvalidOperationException("Cannot verify embedded PostgreSQL socket ownership. Check the cluster before restarting.");

            await PostgresTools.RunAsync(bin, "pg_ctl", ["-D", cluster, "-m", "fast", "-w", "-t", "25", "stop"], ct);
        }
    }

    private async Task<NpgsqlConnection> ConnectAsync(string connection, CancellationToken ct)
    {
        while (!child!.HasExited)
        {
            var db = new NpgsqlConnection(connection);
            try
            {
                await db.OpenAsync(ct);
                return db;
            }
            catch (NpgsqlException error) when (error.IsTransient)
            {
                await db.DisposeAsync();
                await Task.Delay(100, ct);
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }
        throw new InvalidOperationException($"Embedded PostgreSQL exited during startup ({child.ExitCode}). Check runtime files and data directory permissions.");
    }

    internal Task WaitForExitAsync(CancellationToken ct) => child!.WaitForExitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (child is { HasExited: false })
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await PostgresTools.RunAsync(bin, "pg_ctl", ["-D", cluster, "-m", "fast", "-w", "-t", "25", "stop"], deadline.Token);
                    await child.WaitForExitAsync(deadline.Token);
                }
                catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                    throw new InvalidOperationException("Embedded PostgreSQL could not complete fast shutdown.", error);
                }
            }
        }
        finally
        {
            job?.Dispose();
            child?.Dispose();
            if (output is not null) await output;
            if (socket is not null && Directory.Exists(socket) && !Directory.EnumerateFileSystemEntries(socket).Any())
                Directory.Delete(socket);
        }
    }
}
