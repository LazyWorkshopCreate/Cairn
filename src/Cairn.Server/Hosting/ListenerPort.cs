using System.Net;
using System.Net.Sockets;

namespace Cairn.Server.Hosting;

internal sealed class ListenerPort(Socket socket, IPEndPoint endpoint) : IDisposable
{
    private Socket? reservedSocket = socket;

    internal int Port => endpoint.Port;

    internal static ListenerPort Reserve(IPAddress address, int preferred, int? reserved, bool pinned) =>
        Reserve(address, preferred, reserved, pinned, OperatingSystem.IsWindows(), Bind);

    internal static ListenerPort Reserve(IPAddress address, int preferred, int? reserved, bool pinned,
        bool windows, Func<IPEndPoint, bool, Socket> bind)
    {
        var limit = pinned ? preferred : Math.Min(preferred + 49, 65535);
        for (var port = preferred; port <= limit; port++)
        {
            if (port == reserved) continue;
            var endpoint = new IPEndPoint(address, port);
            try
            {
                // Winsock can bind a wildcard around an already occupied specific address.
                // Check the loopback addresses before reserving the wildcard.
                if (windows && address.Equals(IPAddress.IPv6Any))
                    using (bind(new IPEndPoint(IPAddress.IPv6Loopback, port), false)) { }
                if (windows && (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)))
                    using (bind(new IPEndPoint(IPAddress.Loopback, port), false)) { }
                return new ListenerPort(bind(endpoint, true), endpoint);
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse ||
                (windows && error.SocketErrorCode == SocketError.AccessDenied))
            {
                // A pinned port gets exactly one attempt.
            }
        }
        throw new InvalidOperationException(pinned
            ? $"CAIRN_PORT {preferred} is already in use."
            : $"No available Cairn HTTP port between {preferred} and {limit}. Set CAIRN_PORT explicitly.");
    }

    private static Socket Bind(IPEndPoint endpoint, bool listen)
    {
        var candidate = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (OperatingSystem.IsWindows()) candidate.ExclusiveAddressUse = true;
            else
            {
                // .NET's Unix ReuseAddress also sets SO_REUSEPORT, allowing two live listeners.
                // Enable only SO_REUSEADDR so a restart can recover from TIME_WAIT.
                var linux = OperatingSystem.IsLinux();
                candidate.SetRawSocketOption(linux ? 1 : 0xffff, linux ? 2 : 4, BitConverter.GetBytes(1));
            }
            if (endpoint.Address.Equals(IPAddress.IPv6Any)) candidate.DualMode = true;
            candidate.Bind(endpoint);
            // Listen now to make the reservation exclusive on Linux even against SO_REUSEADDR.
            if (listen) candidate.Listen(512);
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    // Kestrel owns the socket after its transport takes it.
    internal Socket? Take(EndPoint requested) => endpoint.Equals(requested)
        ? Interlocked.Exchange(ref reservedSocket, null)
        : null;

    public void Dispose() => Interlocked.Exchange(ref reservedSocket, null)?.Dispose();
}
