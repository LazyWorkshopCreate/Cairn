using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Cairn.Server.Data;
using Cairn.Server.Vault;

namespace Cairn.Server.Hosting;

internal sealed class BackupStore(ServerStorage storage, WriteFreeze freeze, IConfiguration configuration)
{
    private const string ManifestName = "manifest.json";
    private const string DumpName = "database.dump";
    private const string SettingsName = "server.json";
    private const string RestoreMarker = ".restore-in-progress";

    private sealed record VaultSnapshot(Guid VaultId, Guid SlotId, long Generation, DateTimeOffset CapturedAt, int PayloadFormat, string Source, long ConsumerGeneration);
    private sealed record Manifest(int FormatVersion, string PostgresVersion, Dictionary<string, string> Members,
        VaultSnapshot? Vault = null);

    internal static bool RestoreInterrupted(string dataPath) => File.Exists(Path.Combine(dataPath, RestoreMarker));

    internal async Task BackupAsync(string archive, string? passphrase, CancellationToken ct)
    {
        var target = Path.GetFullPath(archive);
        if (InDirectory(target, storage.BlobPath) || InDirectory(target, storage.KeyPath))
            throw new ArgumentException("The archive must be outside the blob and key directories.");
        if (File.Exists(target)) throw new IOException("The archive already exists.");
        var targetDirectory = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(targetDirectory))
            throw new DirectoryNotFoundException("The archive destination directory does not exist.");

        var staging = CreateStaging(storage.DataPath);
        var partial = Path.Combine(targetDirectory, $".cairn-backup-{Guid.NewGuid():N}.tmp");
        try
        {
            string version;
            VaultSnapshot? vault = null;
            using (await freeze.FreezeAsync(ct))
            {
                await using var db = await ConnectAsync(ct);
                version = db.PostgreSqlVersion.ToString();
                await using var check = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM vault_state WHERE \"SlotId\" IS NOT NULL)", db);
                if (await check.ExecuteScalarAsync(ct) is true)
                {
                    if (passphrase is null) throw new InvalidOperationException("Vault backups require an archive passphrase.");
                    await using var context = new Data.CairnDbContext(new DbContextOptionsBuilder<Data.CairnDbContext>()
                        .UseNpgsql(db).UseOpenIddict().Options);
                    var state = await context.Set<Vault.VaultState>().SingleAsync(ct);
                    using var slot = new Vault.VaultKeys(storage, configuration).Open(state);
                    var binding = await context.Set<ConsumerBinding>().SingleAsync(ct);
                    vault = new VaultSnapshot(state.VaultId, state.SlotId!.Value, state.Generation, DateTimeOffset.UtcNow, 1,
                        binding.Source, binding.Generation);
                }
                var dump = Path.Combine(staging, DumpName);
                await RunPgAsync("pg_dump", ["--exclude-table-data=vault_setup_intents", "--format=custom", "--no-owner", "--no-acl", "--file", dump], ct);
                CopyTree(storage.BlobPath, Path.Combine(staging, "blobs"), ct);
                CopyTree(storage.KeyPath, Path.Combine(staging, "keys"), ct);
                ServerInstanceSettings.Read(storage.DataPath).Save(staging);
            }

            await using (var output = DataDirectory.CreateFile(partial))
            {
                if (passphrase is null) await PackAsync(output, staging, version, vault, ct);
                else
                {
                    await using var compressed = DataDirectory.CreateFile(Path.Combine(staging, ".archive"));
                    await PackAsync(compressed, staging, version, vault, ct);
                    compressed.Position = 0;
                    await BackupEncryption.EncryptAsync(compressed, output, passphrase, ct);
                }
                await output.FlushAsync(ct);
                output.Flush(flushToDisk: true);
            }
            File.Move(partial, target);
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    internal async Task RestoreAsync(string archive, string? passphrase, bool revokeAll, CancellationToken ct,
        bool vaultRecovery = false, string? recovery = null, string? newRecovery = null)
    {
        if (vaultRecovery && !revokeAll) throw new ArgumentException("Vault recovery requires --revoke-all-sessions.");
        var marker = Path.Combine(storage.DataPath, RestoreMarker);
        if (File.Exists(marker)) throw new InvalidOperationException("An interrupted restore requires recovery of its data directory before retrying.");
        await ExternalPostgres.ValidateAsync(storage, ct);
        var staging = CreateStaging(storage.DataPath);
        var installed = new List<string>();
        var wroteSettings = false;
        var marked = false;
        var databaseRestoreStarted = false;
        var databaseRestored = false;
        var settingsPath = Path.Combine(storage.DataPath, SettingsName);
        var hadSettings = File.Exists(settingsPath);
        try
        {
            await using var input = File.OpenRead(archive);
            Manifest manifest;
            var encrypted = BackupEncryption.IsEncrypted(input);
            if (encrypted)
            {
                if (passphrase is null) throw new ArgumentException("This archive requires a passphrase.");
                await using var decrypted = DataDirectory.CreateFile(Path.Combine(staging, ".archive"));
                await BackupEncryption.DecryptAsync(input, decrypted, passphrase, ct);
                decrypted.Position = 0;
                manifest = await ExtractAsync(decrypted, staging, ct);
            }
            else
            {
                if (passphrase is not null) throw new ArgumentException("The supplied archive is unencrypted.");
                manifest = await ExtractAsync(input, staging, ct);
            }

            if (manifest.Vault != null && (!encrypted || !vaultRecovery || recovery == null || newRecovery == null))
                throw new InvalidDataException("Encrypted vault recovery requires --vault, --recovery-file and --new-recovery-file.");
            if (vaultRecovery && hadSettings) throw new InvalidOperationException("Use a fresh vault recovery directory.");
            var restoredSettings = ServerInstanceSettings.Read(staging);
            EnsureEmptyDirectory(storage.BlobPath);
            EnsureEmptyDirectory(storage.KeyPath);
            await using (var db = await ConnectAsync(ct))
            {
                await using var query = new NpgsqlCommand("""
                    SELECT EXISTS (
                        SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')
                            AND n.nspname NOT IN ('pg_catalog', 'information_schema')
                            AND n.nspname NOT LIKE 'pg_toast%' AND n.nspname NOT LIKE 'pg_temp%')
                    """, db);
                if (await query.ExecuteScalarAsync(ct) is true)
                    throw new InvalidOperationException("Restore requires an empty target database.");
            }

            var dump = Path.Combine(staging, DumpName);
            if (vaultRecovery) await PreflightAsync(dump, manifest, recovery, restoredSettings.InstanceId, ct);
            var script = Path.Combine(staging, ".restore.sql");
            const string invalidatePendingExternalAuthSql = """
                DO $$
                BEGIN
                    IF to_regclass('public.device_login_requests') IS NOT NULL THEN
                        UPDATE public.device_login_requests
                        SET "Status" = 'expired', "ExchangeCodeHash" = NULL, "CodeExpiresAt" = NULL
                        WHERE "Status" IN ('pending', 'verified', 'approved');
                    END IF;
                    IF to_regclass('public.pending_external_binds') IS NOT NULL THEN
                        UPDATE public.pending_external_binds
                        SET "ConsumedAt" = COALESCE("ConsumedAt", NOW()), "ExpiresAt" = LEAST("ExpiresAt", NOW())
                        WHERE "ConsumedAt" IS NULL;
                    END IF;
                END $$;
                """;
            if (revokeAll)
            {
                await RunPgAsync("pg_restore", ["--no-owner", "--no-acl", "--file", script, dump], ct, connect: false);
                await File.AppendAllTextAsync(script, """

                    UPDATE public.local_owner SET "AuthVersion" = "AuthVersion" + 1;
                    UPDATE public.web_sessions SET "RevokedAt" = COALESCE("RevokedAt", NOW()) WHERE "RevokedAt" IS NULL;
                    UPDATE public.device_pairing_codes SET revoked_at = COALESCE(revoked_at, NOW()) WHERE revoked_at IS NULL;
                    UPDATE public."OpenIddictAuthorizations" SET "Status" = 'revoked' WHERE "Status" = 'valid';
                    """ + "\n" + invalidatePendingExternalAuthSql + "\n", ct);
            }

            using (DataDirectory.CreateFile(marker)) { }
            marked = true;
            InstallDirectory("blobs", storage.BlobPath);
            if (!revokeAll) InstallDirectory("keys", storage.KeyPath);
            if (!hadSettings)
            {
                restoredSettings.Save(storage.DataPath);
                wroteSettings = true;
            }

            ct.ThrowIfCancellationRequested();
            databaseRestoreStarted = true;
            if (revokeAll)
                await RunPgAsync("psql", ["--no-psqlrc", "--single-transaction", "--set", "ON_ERROR_STOP=1", "--file", script], ct);
            else
            {
                await RunPgAsync("pg_restore", ["--no-owner", "--no-acl", "--exit-on-error", "--single-transaction", "--dbname",
                    new NpgsqlConnectionStringBuilder(storage.Connection).Database!, dump], ct);
                await using var db = await ConnectAsync(ct);
                await using var cmd = new NpgsqlCommand(invalidatePendingExternalAuthSql, db);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (vaultRecovery)
            {
                await using var context = Context(storage.Connection);
                await context.Database.MigrateAsync(ct);
                await using var tx = await context.Database.BeginTransactionAsync(ct);
                var state = await context.Set<VaultState>().SingleOrDefaultAsync(ct);
                var binding = await context.Set<ConsumerBinding>().SingleAsync(ct);
                if (manifest.Vault == null)
                {
                    // An intent can create a placeholder before the host ever issues a slot.
                    await RequireNoVaultAsync(context, state, ct);
                    if (state != null) context.Remove(state);
                    state = null;
                }
                else if (state?.SlotId != null)
                {
                    using var old = VaultKeys.Recovery(recovery!, state);
                    await VaultMaintenance.RewrapAsync(context, new VaultKeys(storage, configuration),
                        state, old, newRecovery!, false, ct);
                }
                else throw new InvalidDataException("Vault snapshot identity or format mismatch.");
                await VaultMaintenance.ResetAsync(context, state, binding, true, ct);
                context.Add(new VaultAudit { Action = "restore", Actor = "host", CreatedAt = DateTimeOffset.UtcNow });
                await context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                var persisted = await context.Set<ConsumerBinding>().AsNoTracking().SingleAsync(ct);
                if (persisted.Source != "Disabled" || !persisted.RecoveryIsolated || !persisted.RequirePairing)
                    throw new InvalidDataException("Vault recovery policy verification failed.");
            }
            databaseRestored = true;
        }
        finally
        {
            if (marked && !databaseRestoreStarted)
            {
                foreach (var path in installed) Directory.Delete(path, recursive: true);
                if (wroteSettings) File.Delete(settingsPath);
            }
            // A failed or interrupted client cannot tell us whether PostgreSQL already committed.
            // Preserve the installed files and startup guard until the operator checks the target.
            if (marked && (!databaseRestoreStarted || databaseRestored)) File.Delete(marker);
            Directory.Delete(staging, recursive: true);
        }

        void InstallDirectory(string member, string target)
        {
            EnsureEmptyDirectory(target);
            if (!Directory.Exists(target)) DataDirectory.CreatePrivate(target);
            installed.Add(target);
            CopyTree(Path.Combine(staging, member), target, ct);
        }
    }

    private static CairnDbContext Context(string connection) => new(new DbContextOptionsBuilder<CairnDbContext>()
        .UseNpgsql(connection).UseOpenIddict().Options);

    private static async Task RequireNoVaultAsync(CairnDbContext db, VaultState? state, CancellationToken ct)
    {
        if (state is not (null or { SlotId: null, KeyCheck: null, Generation: 0, Verifier: null,
                Salt: null, Iterations: 0, SessionEpoch: 0, ConsumerEpoch: 0 })
            || await db.Set<VaultItem>().AnyAsync(ct) || await db.Set<ItemVersion>().AnyAsync(ct))
            throw new InvalidDataException("Vault snapshot identity or format mismatch.");
    }

    private async Task PreflightAsync(string dump, Manifest manifest, string? recovery, Guid instance, CancellationToken ct)
    {
        var name = $"cairn_preflight_{Guid.NewGuid():N}";
        await using var admin = await ConnectAsync(ct);
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name} TEMPLATE template0", admin);
        try { await create.ExecuteNonQueryAsync(ct); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw new InvalidOperationException("Vault recovery preflight requires temporary PostgreSQL CREATEDB permission. The target was not modified.");
        }
        try
        {
            await RunPgAsync("pg_restore", ["--no-owner", "--no-acl", "--exit-on-error", "--single-transaction",
                "--dbname", name, dump], ct, database: name);
            var connection = new NpgsqlConnectionStringBuilder(storage.Connection) { Database = name, Pooling = false };
            await using var db = Context(connection.ConnectionString);
            await db.Database.MigrateAsync(ct);
            var state = await db.Set<VaultState>().SingleOrDefaultAsync(ct);
            var binding = await db.Set<ConsumerBinding>().SingleAsync(ct);
            if (manifest.Vault == null)
            {
                await RequireNoVaultAsync(db, state, ct);
                return;
            }
            if (manifest.Vault is not { PayloadFormat: 1 } snapshot || state == null || state.InstanceId != instance
                || state.VaultId != snapshot.VaultId || state.SlotId != snapshot.SlotId || state.Generation != snapshot.Generation
                || binding.Generation != snapshot.ConsumerGeneration || binding.Source != snapshot.Source
                || await db.Set<VaultItem>().AnyAsync(i => i.State != "purged"
                    && !db.Set<ItemVersion>().Any(v => v.ItemId == i.Id && v.Version == i.Version), ct))
                throw new InvalidDataException("Vault snapshot identity or format mismatch.");
            using var slot = VaultKeys.Recovery(recovery!, state);
            await foreach (var row in db.Set<ItemVersion>().AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
                CryptographicOperations.ZeroMemory(slot.Read(row));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static async Task PackAsync(Stream output, string staging, string pgVersion, VaultSnapshot? vault, CancellationToken ct)
    {
        var members = EnumerateTree(Path.Combine(staging, "blobs"))
            .Concat(EnumerateTree(Path.Combine(staging, "keys")))
            .Append(Path.Combine(staging, DumpName)).Append(Path.Combine(staging, SettingsName));
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        await using var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var path in members)
        {
            var name = Path.GetRelativePath(staging, path).Replace(Path.DirectorySeparatorChar, '/');
            await using var file = File.OpenRead(path);
            hashes.Add(name, Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)));
            file.Position = 0;
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name)
                { DataStream = file, Mode = DataDirectory.FileMode }, ct);
        }
        using var manifest = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new Manifest(vault == null ? 1 : 2, pgVersion, hashes, vault), JsonSerializerOptions.Web));
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, ManifestName)
            { DataStream = manifest, Mode = DataDirectory.FileMode }, ct);
    }

    private static async Task<Manifest> ExtractAsync(Stream input, string staging, CancellationToken ct)
    {
        await using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        await using var tar = new TarReader(gzip, leaveOpen: true);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        Manifest? manifest = null;
        while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                || manifest is not null || !ValidMember(entry.Name))
                throw new InvalidDataException("Unexpected archive member.");
            var emptyBlob = entry.Length == 0 && entry.Name.StartsWith("blobs/", StringComparison.Ordinal);
            if (!emptyBlob && (entry.Length == 0 || entry.DataStream is null))
                throw new InvalidDataException("Missing archive member data.");
            var content = entry.DataStream ?? Stream.Null;
            if (entry.Name == ManifestName)
            {
                if (entry.Length > 64 * 1024 * 1024) throw new InvalidDataException("Archive manifest is too large.");
                manifest = await JsonSerializer.DeserializeAsync<Manifest>(content, JsonSerializerOptions.Web, ct)
                    ?? throw new InvalidDataException("Archive manifest is missing.");
                continue;
            }
            var target = Path.Combine(staging, entry.Name);
            DataDirectory.CreatePrivate(Path.GetDirectoryName(target)!);
            await using var file = DataDirectory.CreateFile(target);
            await content.CopyToAsync(file, ct);
            file.Position = 0;
            hashes.Add(entry.Name, Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)));
        }
        await gzip.CopyToAsync(Stream.Null, ct);
        if (manifest == null || manifest.FormatVersion != (manifest.Vault == null ? 1 : 2) || !Version.TryParse(manifest.PostgresVersion, out _)
            || manifest.Members is null || hashes.Count != manifest.Members.Count
            || !hashes.ContainsKey(DumpName) || !hashes.ContainsKey(SettingsName)
            || !hashes.ContainsKey("keys/device-token-certificate.pfx")
            || hashes.Any(pair => !manifest.Members.TryGetValue(pair.Key, out var hash) || pair.Value != hash))
            throw new InvalidDataException("Archive manifest or checksums do not match.");
        return manifest;
    }

    private static bool ValidMember(string name)
    {
        if (name is ManifestName or DumpName or SettingsName) return true;
        var segments = name.Split('/');
        return segments.Length >= 2 && segments[0] is "blobs" or "keys"
            && segments.All(segment => segment.Length > 0 && segment is not ("." or "..")
                && !segment.EndsWith('.') && !segment.EndsWith(' ')
                && !segment.Any(c => c is '\\' or ':' || char.IsControl(c))
                && segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    private async Task<NpgsqlConnection> ConnectAsync(CancellationToken ct)
    {
        var db = new NpgsqlConnection(storage.Connection);
        try
        {
            await db.OpenAsync(ct);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private async Task RunPgAsync(string tool, string[] options, CancellationToken ct, bool connect = true, string? database = null)
    {
        var start = PostgresTools.BackupTool(configuration, storage.PgBin, tool);
        foreach (var argument in options) start.ArgumentList.Add(argument);
        if (connect)
        {
            var connection = new NpgsqlConnectionStringBuilder(storage.Connection);
            start.Environment["PGHOST"] = connection.Host;
            start.Environment["PGPORT"] = connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["PGDATABASE"] = database ?? connection.Database;
            start.Environment["PGUSER"] = connection.Username;
            start.Environment["PGPASSWORD"] = connection.Password;
            start.Environment["PGSSLMODE"] = connection.SslMode switch
            {
                SslMode.VerifyCA => "verify-ca",
                SslMode.VerifyFull => "verify-full",
                _ => connection.SslMode.ToString().ToLowerInvariant()
            };
            if (!string.IsNullOrWhiteSpace(connection.RootCertificate))
                start.Environment["PGSSLROOTCERT"] = connection.RootCertificate;
            start.ArgumentList.Add("--no-password");
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {tool}.");
        var output = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None));
        try
        {
            await process.WaitForExitAsync(ct);
            await output;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await output;
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{tool} failed with exit code {process.ExitCode}. Verify the PostgreSQL tools, connection and target database.");
    }

    private static string CreateStaging(string root)
    {
        var path = Path.Combine(root, $".maintenance-{Guid.NewGuid():N}");
        DataDirectory.CreatePrivate(path);
        return path;
    }

    private static bool InDirectory(string file, string directory)
    {
        var relative = Path.GetRelativePath(directory, file);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void EnsureEmptyDirectory(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            || Directory.EnumerateFileSystemEntries(path).Any()))
            throw new InvalidOperationException("Restore requires empty blob and key directories.");
    }

    private static void CopyTree(string source, string target, CancellationToken ct)
    {
        foreach (var path in EnumerateTree(source))
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(target, Path.GetRelativePath(source, path));
            DataDirectory.CreatePrivate(Path.GetDirectoryName(destination)!);
            using var input = File.OpenRead(path);
            using var output = DataDirectory.CreateFile(destination);
            input.CopyTo(output);
        }
    }

    private static IEnumerable<string> EnumerateTree(string root)
    {
        if (!Directory.Exists(root)) yield break;
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("The backup directories must not contain symbolic links.");
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var flags = File.GetAttributes(path);
            if (flags.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("The backup directories must not contain symbolic links.");
            if (!flags.HasFlag(FileAttributes.Directory)) yield return path;
            else foreach (var item in EnumerateTree(path)) yield return item;
        }
    }
}
