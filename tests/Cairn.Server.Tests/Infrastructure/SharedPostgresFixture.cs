using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Cairn.Server.Tests.Infrastructure.SharedPostgresFixture))]

namespace Cairn.Server.Tests.Infrastructure;

public sealed class SharedPostgresFixture : IAsyncLifetime
{
    private readonly SemaphoreSlim initialization = new(1, 1);
    private readonly string binaries = Environment.GetEnvironmentVariable("CAIRN_TEST_PG_BIN")
        ?? "/usr/lib/postgresql/18/bin";
    private PostgreSqlContainer? container;
    private string? directory;
    private string? adminConnectionString;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async Task<TestDatabase> RentEmptyDatabaseAsync(CancellationToken ct)
    {
        var admin = await GetAdminConnectionStringAsync(ct);
        var database = new TestDatabase(admin, $"cairn_test_{Guid.NewGuid():N}");
        try
        {
            await ExecuteAsync(admin, $"""CREATE DATABASE "{database.Name}" """, ct);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public async Task RestoreBackupAsync(TestDatabase source, TestDatabase target, CancellationToken ct)
    {
        if (container is not null)
        {
            var user = new NpgsqlConnectionStringBuilder(source.ConnectionString).Username!;
            var containerArchive = $"/tmp/{source.Name}.dump";
            try
            {
                var dump = await container.ExecAsync(["pg_dump", "--username", user, "--format=custom",
                    "--file", containerArchive, source.Name], ct);
                Assert.True(dump.ExitCode == 0, dump.Stderr);
                var restore = await container.ExecAsync(["pg_restore", "--username", user, "--exit-on-error",
                    "--single-transaction", "--dbname", target.Name, containerArchive], ct);
                Assert.True(restore.ExitCode == 0, restore.Stderr);
            }
            finally
            {
                await container.ExecAsync(["unlink", containerArchive], CancellationToken.None);
            }
            return;
        }

        var backupDirectory = Directory.CreateTempSubdirectory("cairn-backup-");
        var archive = Path.Combine(backupDirectory.FullName, "backup.dump");
        try
        {
            await RunDatabaseUtilityAsync("pg_dump", source, ["--format=custom", "--file", archive], ct);
            await RunDatabaseUtilityAsync("pg_restore", target, ["--exit-on-error", "--single-transaction", archive], ct);
        }
        finally
        {
            backupDirectory.Delete(recursive: true);
        }
    }

    private async Task<string> GetAdminConnectionStringAsync(CancellationToken ct)
    {
        await initialization.WaitAsync(ct);
        try
        {
            if (adminConnectionString is not null) return adminConnectionString;
            var configured = Environment.GetEnvironmentVariable("CAIRN_TEST_PG_ADMIN_CONNECTION_STRING");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                await using var connection = new NpgsqlConnection(configured);
                await connection.OpenAsync(ct);
                await using var version = new NpgsqlCommand("SELECT current_setting('server_version_num')::integer", connection);
                if (await version.ExecuteScalarAsync(ct) is not int number || number < 180000)
                    throw new InvalidOperationException("CAIRN_TEST_PG_ADMIN_CONNECTION_STRING must target PostgreSQL 18 or later.");
                return adminConnectionString = configured;
            }

            if (File.Exists(Path.Combine(binaries, "initdb")))
            {
                directory = Directory.CreateTempSubdirectory("cairn-pg-").FullName;
                var data = Path.Combine(directory, "data");
                var port = FreePort();
                await RunAsync(Path.Combine(binaries, "initdb"),
                    ["-D", data, "--encoding=UTF8", "--locale-provider=libc", "--locale=C", "--auth=trust", "--username=cairn"], ct);
                await RunAsync(Path.Combine(binaries, "pg_ctl"),
                    ["-D", data, "-l", Path.Combine(directory, "postgres.log"), "-o",
                        $"-h 127.0.0.1 -p {port} -k {directory}", "-w", "start"], ct);
                return adminConnectionString = $"Host=127.0.0.1;Port={port};Database=postgres;Username=cairn";
            }

            try
            {
                await RunAsync("docker", ["info", "--format", "{{.ServerVersion}}"], ct);
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new InvalidOperationException("PostgreSQL 18 requires a local installation, an admin connection string, or a reachable Docker server.", error);
            }
            container = new PostgreSqlBuilder("postgres:18")
                .WithLabel("io.cairn.tests.pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture))
                .Build();
            await container.StartAsync(ct);
            return adminConnectionString = container.GetConnectionString();
        }
        finally
        {
            initialization.Release();
        }
    }

    private Task RunDatabaseUtilityAsync(string name, TestDatabase database, string[] options, CancellationToken ct)
    {
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        var utility = Path.Combine(binaries, name);
        return RunAsync(File.Exists(utility) ? utility : name,
            ["--host", connection.Host!, "--port", connection.Port.ToString(CultureInfo.InvariantCulture),
                "--username", connection.Username!, "--dbname", database.Name, .. options], ct, connection.Password);
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task RunAsync(string binary, string[] arguments, CancellationToken ct, string? password = null)
    {
        var start = new ProcessStartInfo(binary)
        {
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (!string.IsNullOrEmpty(password)) start.Environment["PGPASSWORD"] = password;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not launch {binary}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(binary)} exited with code {process.ExitCode}: {error}");
    }

    public async ValueTask DisposeAsync()
    {
        initialization.Dispose();
        if (container is not null) await container.DisposeAsync();
        if (directory is null) return;
        var data = Path.Combine(directory, "data");
        if (File.Exists(Path.Combine(data, "postmaster.pid")))
            await RunAsync(Path.Combine(binaries, "pg_ctl"), ["-D", data, "-m", "immediate", "-w", "stop"], CancellationToken.None);
        Directory.Delete(directory, recursive: true);
    }

    public sealed class TestDatabase(string admin, string name) : IAsyncDisposable
    {
        internal string Name { get; } = name;
        public string ConnectionString { get; } = new NpgsqlConnectionStringBuilder(admin) { Database = name, Pooling = false }.ConnectionString;
        public CairnDbContext CreateContext() => new(new DbContextOptionsBuilder<CairnDbContext>()
            .UseNpgsql(ConnectionString).UseOpenIddict().Options);

        public async ValueTask DisposeAsync() =>
            await ExecuteAsync(admin, $"""DROP DATABASE IF EXISTS "{Name}" WITH (FORCE)""", CancellationToken.None);
    }
}
