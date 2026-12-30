using System.Security.Cryptography;

namespace Cairn.Server.Hosting;

internal static class ServerCommands
{
    internal static bool IsMaintenance(string[] args) => args.FirstOrDefault() is
        "vault-stop" or "vault-reset" or "vault-rotate" or "vault-export" or "vault-open-public" or "vault-setup" or "vault-cancel" or "pair" or "devices" or "backup" or "restore";

    internal static async Task<int> RunAsync(string[] args, IConfiguration configuration)
    {
        using var stopping = new ServerStopSignal(stopOnStandardInput: false);
        try
        {
            var (command, directory, revokeAll) = Parse(args);
            var storage = ServerStorage.Open(configuration, directory);
            if (command.Command == "restore")
            {
                using var dataLock = DataDirectory.Acquire(storage.DataPath);
                if (BackupStore.RestoreInterrupted(storage.DataPath))
                    throw new InvalidOperationException("An interrupted restore requires recovery of its data directory before retrying.");
                await using var postgres = await EmbeddedPostgres.StartAsync(storage, configuration, stopping.Token);
                var backup = new BackupStore(postgres?.Storage ?? storage, new WriteFreeze(), configuration);
                await backup.RestoreAsync(command.Value!, command.Passphrase, revokeAll, stopping.Token, command.VaultRestore, command.Name, command.NewRecovery);
                Console.WriteLine("Restore completed.");
                return 0;
            }
            var response = await ControlPlane.SendAsync(storage.DataPath, command, stopping.Token);
            if (!response.Ok)
            {
                Console.Error.WriteLine(response.Error);
                return 1;
            }
            Console.WriteLine(response.Result.ToString());
            return 0;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException
            or UnauthorizedAccessException
            or CryptographicException or System.Text.Json.JsonException or OperationCanceledException or Npgsql.NpgsqlException)
        {
            Console.Error.WriteLine(error switch
            {
                CryptographicException => "Archive authentication failed. Check the passphrase and archive integrity.",
                Npgsql.NpgsqlException => "Could not connect to or restore the configured PostgreSQL database.",
                OperationCanceledException => "The maintenance command was interrupted.",
                _ => error.Message
            });
            return 1;
        }
    }

    private static (ControlRequest Request, string? Directory, bool RevokeAll) Parse(string[] args)
    {
        var verb = args[0];
        if (verb == "vault-setup" && Console.IsOutputRedirected)
            throw new ArgumentException("Use an interactive terminal for vault setup.");
        if (verb is "vault-cancel" or "vault-stop" or "vault-reset" or "vault-rotate" or "vault-export")
            args = [verb, "local", .. args.Skip(1)];
        if (verb == "vault-open-public")
        {
            if (args.ElementAtOrDefault(1) != "--reviewed") throw new ArgumentException("Review all public entries first. Use vault-open-public --reviewed.");
            args = [verb, "reviewed", .. args.Skip(2)];
        }
        if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("A pairing target, devices action or archive path is required.");
        var value = args[1];
        var start = 2;
        if (verb == "pair" && value is not ("desktop" or "cli" or "web"))
            throw new ArgumentException("Use cairn-server pair desktop|cli|web.");
        if (verb == "devices")
        {
            verb = value switch
            {
                "list" => "devices-list",
                "revoke" => "devices-revoke",
                _ => throw new ArgumentException("Use cairn-server devices list or devices revoke <id>.")
            };
            if (verb == "devices-revoke")
            {
                if (args.Length < 3 || !Guid.TryParse(args[2], out _))
                    throw new ArgumentException("A valid authorization or session id is required.");
                value = args[2];
                start++;
            }
        }
        if (verb is "backup" or "restore") value = Path.GetFullPath(value);

        string? directory = null, url = null, name = null, passphrase = null;
        var revokeAll = false;
        var vaultRestore = false;
        string? newRecovery = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = start; index < args.Length; index++)
        {
            var option = args[index];
            if (!seen.Add(option)) throw new ArgumentException("A maintenance option was specified twice.");
            switch (option)
            {
                case "--vault" when verb == "restore": vaultRestore = true; break;
                case "--new-recovery-file" when verb == "restore": newRecovery = Path.GetFullPath(Next()); break;
                case "--recovery-file" when verb is "vault-setup" or "vault-reset" or "vault-rotate" or "vault-export" or "restore": name = Path.GetFullPath(Next()); break;
                case "--data-dir": directory = Next(); break;
                case "--url" when verb == "pair": url = Next(); break;
                case "--name" when verb == "pair": name = Next(); break;
                case "--revoke-all-sessions" when verb == "restore": revokeAll = true; break;
                case "--passphrase-stdin" when verb is "backup" or "restore":
                    passphrase = ReadPassphrase(Console.ReadLine);
                    break;
                case "--passphrase-env" when verb is "backup" or "restore":
                    var variable = Next();
                    passphrase = ReadPassphrase(() => Environment.GetEnvironmentVariable(variable));
                    break;
                default: throw new ArgumentException("Unknown maintenance option for this command.");
            }

            string Next()
            {
                if (++index == args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("A maintenance option value is missing.");
                return args[index];
            }

            string ReadPassphrase(Func<string?> read)
            {
                if (passphrase is not null) throw new ArgumentException("Choose one passphrase input method.");
                return read() is { Length: > 0 and <= 4096 } secret ? secret
                    : throw new ArgumentException("Provide a nonempty archive passphrase of at most 4096 characters.");
            }
        }

        if (verb == "vault-setup" && (name == null || !Guid.TryParse(value, out _)))
            throw new ArgumentException("Use cairn-server vault-setup <intentId> --recovery-file <new-file>.");
        if (verb is "vault-reset" or "vault-rotate" or "vault-export" && name == null)
            throw new ArgumentException("Specify --recovery-file <path> on independent encrypted media.");
        if (verb == "restore" && (!vaultRestore && (name != null || newRecovery != null) || vaultRestore && !revokeAll))
            throw new ArgumentException("Use restore --vault --revoke-all-sessions for isolated vault recovery.");
        return (new ControlRequest(verb, value, url, name, passphrase, vaultRestore, newRecovery), directory, revokeAll);
    }
}
