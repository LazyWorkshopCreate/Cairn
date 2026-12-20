using System.Net;
using System.Net.Sockets;
using Cairn.Server.Hosting;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Cairn.Server.Tests;

public sealed class S6HostingRegressionTests(SharedPostgresFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingLinuxInstallationWinsOverPreviewDirectory(bool customXdg)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var xdg = customXdg ? Path.Combine(temp.FullName, "xdg") : null;
            var parent = xdg ?? Path.Combine(temp.FullName, ".local", "share");
            var preview = Path.Combine(parent, "cairn");
            var legacy = Path.Combine(parent, "Cairn");
            Directory.CreateDirectory(preview);
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
                File.WriteAllText(Path.Combine(preview, "server.json"), "preview");
            Directory.CreateDirectory(Path.Combine(legacy, "keys"));
            Directory.CreateDirectory(Path.Combine(legacy, "blobs"));
            var settings = new ServerInstanceSettings(Guid.NewGuid(), 18764);
            settings.Save(legacy);
            File.WriteAllText(Path.Combine(legacy, "keys", "previous.xml"), "old key");
            File.WriteAllText(Path.Combine(legacy, "blobs", "previous"), "old blob");

            var chosen = DataDirectory.LinuxDefaultPath(temp.FullName, xdg);
            Assert.Equal(legacy, chosen);
            Assert.Equal(settings, ServerInstanceSettings.Read(chosen));
            Assert.Equal("old key", File.ReadAllText(Path.Combine(chosen, "keys", "previous.xml")));
            Assert.Equal("old blob", File.ReadAllText(Path.Combine(chosen, "blobs", "previous")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void ReservationHoldsThePortAndTransfersTheSameSocket()
    {
        using var probe = new Socket(SocketType.Stream, ProtocolType.Tcp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)probe.LocalEndPoint!).Port;
        probe.Dispose();

        using var first = ListenerPort.Reserve(IPAddress.Loopback, port, null, pinned: true);
        using var second = ListenerPort.Reserve(IPAddress.Loopback, port, null, pinned: false);
        Assert.Equal(port, first.Port);
        Assert.NotEqual(port, second.Port);
        Assert.Throws<InvalidOperationException>(() => ListenerPort.Reserve(IPAddress.Loopback, port, null, pinned: true));
        using var transferred = first.Take(new IPEndPoint(IPAddress.Loopback, port));
        Assert.NotNull(transferred);
        first.Dispose();
        Assert.True(transferred.IsBound);
        Assert.Null(first.Take(new IPEndPoint(IPAddress.Loopback, port)));
    }

    [Theory]
    [InlineData(SocketError.AddressAlreadyInUse, false)]
    [InlineData(SocketError.AddressAlreadyInUse, true)]
    [InlineData(SocketError.AccessDenied, true)]
    public void ReservationRetriesUnpinnedButRejectsPinnedCollisions(SocketError error, bool windows)
    {
        const int preferred = 18760;
        var ports = new List<int>();
        Socket Bind(IPEndPoint endpoint, bool listen)
        {
            Assert.True(listen);
            ports.Add(endpoint.Port);
            return endpoint.Port == preferred
                ? throw new SocketException((int)error)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
        }

        using var listener = ListenerPort.Reserve(IPAddress.Loopback, preferred, null, false, windows, Bind);
        Assert.Equal(preferred + 1, listener.Port);
        Assert.Equal([preferred, preferred + 1], ports);

        ports.Clear();
        Assert.Contains($"CAIRN_PORT {preferred}", Assert.Throws<InvalidOperationException>(() =>
            ListenerPort.Reserve(IPAddress.Loopback, preferred, null, true, windows, Bind)).Message);
        Assert.Equal([preferred], ports);
    }

    [Fact]
    public void AccessDeniedOutsideWindowsIsNotTreatedAsAPortCollision()
    {
        var error = Assert.Throws<SocketException>(() => ListenerPort.Reserve(
            IPAddress.Loopback, 18760, null, false, false,
            (_, _) => throw new SocketException((int)SocketError.AccessDenied)));
        Assert.Equal(SocketError.AccessDenied, error.SocketErrorCode);
    }

    [Theory]
    [InlineData("0.0.0.0", "127.0.0.1")]
    [InlineData("::", "::1")]
    [InlineData("::", "127.0.0.1")]
    public void WindowsWildcardSkipsPortsWhereLoopbackCannotBeReserved(string wildcard, string occupied)
    {
        const int preferred = 18760;
        var wildcardAddress = IPAddress.Parse(wildcard);
        var occupiedAddress = IPAddress.Parse(occupied);
        var attempts = new List<(IPAddress Address, int Port, bool Listen)>();
        var probes = new List<Socket>();
        Socket Bind(IPEndPoint endpoint, bool listen)
        {
            attempts.Add((endpoint.Address, endpoint.Port, listen));
            if (endpoint.Port == preferred && endpoint.Address.Equals(occupiedAddress))
                throw new SocketException((int)SocketError.AccessDenied);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            if (!listen) probes.Add(socket);
            return socket;
        }

        using var listener = ListenerPort.Reserve(wildcardAddress, preferred, null, false, true, Bind);
        Assert.Equal(preferred + 1, listener.Port);
        Assert.Contains((occupiedAddress, preferred, false), attempts);
        Assert.DoesNotContain((wildcardAddress, preferred, true), attempts);
        Assert.Contains((IPAddress.Loopback, preferred + 1, false), attempts);
        if (wildcardAddress.Equals(IPAddress.IPv6Any))
            Assert.Contains((IPAddress.IPv6Loopback, preferred + 1, false), attempts);
        Assert.Equal((wildcardAddress, preferred + 1, true), attempts[^1]);
        Assert.All(probes, probe => Assert.True(probe.SafeHandle.IsClosed));

        attempts.Clear();
        Assert.Throws<InvalidOperationException>(() =>
            ListenerPort.Reserve(wildcardAddress, preferred, null, true, true, Bind));
        Assert.DoesNotContain(attempts, attempt => attempt.Listen || attempt.Port != preferred);
    }

    [Fact]
    public async Task InterruptedMaintenanceRefusesRetryBeforeStartingPostgres()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var marker = Path.Combine(temp.FullName, ".restore-in-progress");
            File.WriteAllText(marker, "");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CAIRN_DB_MODE"] = "Embedded",
                ["CAIRN_PG_BIN_DIR"] = Path.Combine(temp.FullName, "missing-tools")
            }).Build();
            var outcome = await ServerCommands.RunAsync(["restore", "unused.tar", "--data-dir", temp.FullName], config);
            Assert.Equal(1, outcome);
            Assert.True(File.Exists(marker));
            Assert.False(Directory.Exists(Path.Combine(temp.FullName, "pgdata")));
            using var held = DataDirectory.Acquire(temp.FullName);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task ExternalPreflightAcceptsEmptyPostgres18WithoutInstallingExtension()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await fixture.RentEmptyDatabaseAsync(ct);
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var installed = new NpgsqlCommand("SELECT EXISTS (SELECT FROM pg_extension WHERE extname = 'pg_trgm')",
            connection);
        Assert.Equal(false, await installed.ExecuteScalarAsync(ct));
        var storage = new ServerStorage("", "", database.ConnectionString, Embedded: false);
        await ExternalPostgres.ValidateAsync(storage, ct);
        Assert.Equal(false, await installed.ExecuteScalarAsync(ct));
    }
}
