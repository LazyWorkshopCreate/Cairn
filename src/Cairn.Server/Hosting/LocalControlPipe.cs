using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Cairn.Server.Hosting;

[SupportedOSPlatform("windows")]
internal static class LocalControlPipe
{
    internal static NamedPipeServerStream Create(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User?.Value ?? throw new InvalidOperationException("Could not identify the local control user.");
        var sddl = $"O:{user}D:P(A;;GA;;;{user})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the local control pipe ACL.");

        try
        {
            const uint duplex = 3, overlapped = 0x40000000, firstInstance = 0x00080000, rejectRemoteClients = 8;
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var pipe = CreateNamedPipe(@"\\.\pipe\" + name, duplex | overlapped | firstInstance,
                rejectRemoteClients, 1, 16 * 1024, 16 * 1024, 0, ref attributes);
            if (!pipe.IsInvalid)
                return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, pipe);
            var error = Marshal.GetLastWin32Error();
            pipe.Dispose();
            throw new Win32Exception(error, "Could not create the same-user local control pipe.");
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        internal int Inherit;
    }

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision,
        out IntPtr descriptor, IntPtr length);

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode,
        uint maxInstances, uint outSize, uint inSize, uint timeout, ref SecurityAttributes attributes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
