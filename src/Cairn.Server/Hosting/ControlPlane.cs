using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Cairn.Server.Identity;

namespace Cairn.Server.Hosting;

internal sealed record ControlRequest(string Command, string? Value = null, string? Url = null,
    string? Name = null, string? Passphrase = null, bool VaultRestore = false, string? NewRecovery = null);

internal sealed record ControlResponse(bool Ok, JsonElement Result, string? Error = null)
{
    internal static ControlResponse Success(object result) => new(true, JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web));
    internal static ControlResponse Failure(string error) => new(false, JsonSerializer.SerializeToElement<object?>(null), error);
}

internal sealed class ControlPlane(
    ServerStorage storage, ServerInstanceSettings instance, IServiceScopeFactory scopes, BackupStore backup,
    WriteFreeze freeze, IConfiguration configuration, TaskCompletionSource ready, ILogger<ControlPlane> log) : BackgroundService
{
    private const int RequestLimit = 16 * 1024;
    private const int ResponseLimit = 16 * 1024 * 1024;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => OperatingSystem.IsWindows()
        ? ListenPipeAsync(stoppingToken) : ListenSocketAsync(stoppingToken);

    [UnsupportedOSPlatform("windows")]
    private async Task ListenSocketAsync(CancellationToken ct)
    {
        var (path, pointerPath, tempDir) = AllocateSocketPath(storage.DataPath);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        File.Delete(path);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        try
        {
            File.SetUnixFileMode(path, DataDirectory.FileMode);
            listener.Listen(8);
            if (pointerPath is not null)
            {
                var tmpPointer = pointerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await using (var file = DataDirectory.CreateFile(tmpPointer))
                        await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(path), ct);
                    File.Move(tmpPointer, pointerPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tmpPointer)) File.Delete(tmpPointer); } catch { }
                }
            }
            while (!ct.IsCancellationRequested)
            {
                using var peer = await listener.AcceptAsync(ct);
                if (!IsSameUser(peer)) continue;
                using var stream = new NetworkStream(peer);
                await ServeAsync(stream, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            try { File.Delete(path); } catch { }
            if (pointerPath is not null) { try { File.Delete(pointerPath); } catch { } }
            if (tempDir is not null) { try { Directory.Delete(tempDir, recursive: true); } catch { } }
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task ListenPipeAsync(CancellationToken ct)
    {
        await using var pipe = LocalControlPipe.Create(PipeName(instance.InstanceId));
        while (!ct.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(ct);
            await ServeAsync(pipe, ct);
            // DisconnectNamedPipe discards unread response bytes. Give the client time to read and close.
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drain.CancelAfter(TimeSpan.FromSeconds(1));
            try { await pipe.ReadExactlyAsync(new byte[1], drain.Token); }
            catch (Exception error) when (error is OperationCanceledException or IOException) { }
            pipe.Disconnect();
        }
    }

    private async Task ServeAsync(Stream stream, CancellationToken stopping)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var request = await ReadAsync<ControlRequest>(stream, RequestLimit, deadline.Token);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            ControlResponse response;
            try
            {
                await ready.Task.WaitAsync(stopping);
                response = await DispatchAsync(request, stopping);
            }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException
                or InvalidDataException or UnauthorizedAccessException)
            {
                response = ControlResponse.Failure(error.Message);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log.LogError("Local control operation failed ({ErrorType})", error.GetType().Name);
                response = ControlResponse.Failure("The local control operation failed.");
            }
            using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            responseTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            await WriteAsync(stream, response, ResponseLimit, responseTimeout.Token);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            if (!stopping.IsCancellationRequested)
                log.LogDebug("A local control connection closed before completing.");
        }
    }

    private async Task<ControlResponse> DispatchAsync(ControlRequest request, CancellationToken ct)
    {
        if (request.Command == "backup")
        {
            if (string.IsNullOrWhiteSpace(request.Value)) return ControlResponse.Failure("An archive path is required.");
            await backup.BackupAsync(request.Value, request.Passphrase, ct);
            return ControlResponse.Success(new { archive = request.Value });
        }

        using var writer = freeze.TryEnter() ?? throw new InvalidOperationException("Cairn is taking a backup.");
        await using var scope = scopes.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<AuthorizationCatalog>();
        switch (request.Command)
        {
            case "vault-stop":
            case "vault-reset":
            case "vault-rotate":
            case "vault-export":
            case "vault-open-public":
                return await scope.ServiceProvider.GetRequiredService<Vault.VaultMaintenance>().ExecuteAsync(request, ct);
            case "vault-setup":
            case "vault-cancel":
                return await scope.ServiceProvider.GetRequiredService<Vault.VaultSetup>().RunAsync(request, ct);
            case "desktop-bootstrap":
                if (!Guid.TryParse(request.Value, out var expected) || expected != instance.InstanceId)
                    return ControlResponse.Failure("The local Cairn instance changed.");
                var bootstrap = await scope.ServiceProvider.GetRequiredService<PairingCodes>()
                    .IssueAsync("desktop", "Cairn Desktop", $"http://127.0.0.1:{instance.Port}", ct, TimeSpan.FromMinutes(1));
                return ControlResponse.Success(new { instance.InstanceId, instance.Port, bootstrap.Code, bootstrap.ExpiresAt });
            case "pair":
                var url = request.Url is null
                    ? scope.ServiceProvider.GetRequiredService<CanonicalOriginResolver>().Configured
                        ?? $"http://127.0.0.1:{instance.Port}"
                    : CanonicalOriginResolver.ParseOrigin(request.Url,
                        configuration.GetValue<bool>("CAIRN_ALLOW_LAN_HTTP"), "--url").GetLeftPart(UriPartial.Authority);
                var pairing = scope.ServiceProvider.GetRequiredService<PairingCodes>();
                return ControlResponse.Success(await pairing.IssueAsync(request.Value ?? "", request.Name, url, ct));
            case "devices-list":
                return ControlResponse.Success(new
                {
                    devices = await catalog.ListAsync(mcp: false, ct),
                    webSessions = await catalog.WebSessionsAsync(ct),
                    mcpTokens = await catalog.ListAsync(mcp: true, ct)
                });
            case "devices-revoke":
                if (Guid.TryParse(request.Value, out var id) && (await catalog.RevokeAsync(id.ToString(), mcp: false, ct)
                    || await catalog.RevokeWebAsync(id, ct) || await catalog.RevokeAsync(id.ToString(), mcp: true, ct)))
                    return ControlResponse.Success(new { revoked = id });
                return ControlResponse.Failure("The authorization or session was not found.");
            default:
                return ControlResponse.Failure("Unknown local control command.");
        }
    }

    internal static async Task<ControlResponse> SendAsync(string directory, ControlRequest request, CancellationToken ct)
    {
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var id = ServerInstanceSettings.Read(directory).InstanceId;
                await using var pipe = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(connectTimeout.Token);
                return await ExchangeAsync(pipe, request, ct);
            }

            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var targetSocket = ResolveClientSocketPath(directory);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(targetSocket), connectTimeout.Token);
            if (!IsSameUser(socket)) throw new InvalidOperationException("The local IPC peer is not the current OS user.");
            using var stream = new NetworkStream(socket);
            return await ExchangeAsync(stream, request, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is SocketException or TimeoutException or OperationCanceledException)
        {
            throw new InvalidOperationException("The Cairn daemon is unavailable. Start it with the same data directory.", error);
        }
    }

    private static async Task<ControlResponse> ExchangeAsync(Stream stream, ControlRequest request, CancellationToken ct)
    {
        await WriteAsync(stream, request, RequestLimit, ct);
        return await ReadAsync<ControlResponse>(stream, ResponseLimit, ct);
    }

    private static async Task WriteAsync<T>(Stream stream, T value, int limit, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        if (data.Length > limit) throw new InvalidDataException("Local control message exceeds its limit.");
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        await stream.WriteAsync(length, ct);
        await stream.WriteAsync(data, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<T> ReadAsync<T>(Stream stream, int limit, CancellationToken ct)
    {
        var length = new byte[4];
        await stream.ReadExactlyAsync(length, ct);
        var size = BinaryPrimitives.ReadInt32BigEndian(length);
        if (size < 1 || size > limit) throw new InvalidDataException("Invalid local control frame.");
        var data = new byte[size];
        await stream.ReadExactlyAsync(data, ct);
        return JsonSerializer.Deserialize<T>(data, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Invalid local control message.");
    }

    private static (string SocketPath, string? PointerPath, string? TempDir) AllocateSocketPath(string directory)
    {
        var direct = Path.Combine(directory, "cairn-server.sock");
        if (System.Text.Encoding.UTF8.GetByteCount(direct) < 100) return (direct, null, null);
        var pointer = Path.Combine(directory, "cairn-server.sock.path");
        var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string parent = xdg is not null && Path.IsPathFullyQualified(xdg) && Directory.Exists(xdg)
            && System.Text.Encoding.UTF8.GetByteCount(Path.Combine(xdg, "cairn-ipc-0000000000000000", "s.sock")) < 100
            ? xdg
            : Path.GetTempPath();
        if (System.Text.Encoding.UTF8.GetByteCount(Path.Combine(parent, "cairn-ipc-0000000000000000", "s.sock")) >= 100)
            parent = "/tmp";
        var dir = Path.Combine(parent, "cairn-ipc-" + Convert.ToHexStringLower(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)));
        DataDirectory.CreatePrivate(dir);
        return (Path.Combine(dir, "s.sock"), pointer, dir);
    }

    private static string ResolveClientSocketPath(string directory)
    {
        var direct = Path.Combine(directory, "cairn-server.sock");
        if (System.Text.Encoding.UTF8.GetByteCount(direct) < 100) return direct;
        var pointer = Path.Combine(directory, "cairn-server.sock.path");
        if (!File.Exists(pointer))
            throw new InvalidOperationException("The Cairn daemon is unavailable. Start it with the same data directory.");
        var target = File.ReadAllText(pointer).Trim();
        if (target.Length == 0 || !Path.IsPathFullyQualified(target))
            throw new InvalidOperationException("Invalid local control socket pointer.");
        return target;
    }
    private static string PipeName(Guid instanceId) => "cairn-server-" + instanceId.ToString("D");

    private static bool IsSameUser(Socket peer)
    {
        var handle = peer.Handle.ToInt32();
        if (OperatingSystem.IsLinux())
        {
            var length = (uint)Marshal.SizeOf<PeerCredentials>();
            return GetSocketOption(handle, 1, 17, out var credentials, ref length) == 0 && credentials.UserId == GetEffectiveUid();
        }
        if (OperatingSystem.IsMacOS())
            return GetPeerEid(handle, out var user, out _) == 0 && user == GetEffectiveUid();
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PeerCredentials
    {
        public int ProcessId;
        public uint UserId;
        public uint GroupId;
    }

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetSocketOption(int socket, int level, int option, out PeerCredentials value, ref uint length);

    [DllImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static extern int GetPeerEid(int socket, out uint uid, out uint gid);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();
}
