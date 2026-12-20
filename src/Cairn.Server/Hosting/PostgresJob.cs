using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cairn.Server.Hosting;

[SupportedOSPlatform("windows")]
internal sealed class PostgresJob : IDisposable
{
    private readonly SafeFileHandle handle;

    private PostgresJob(SafeFileHandle handle) => this.handle = handle;

    internal static void RequireRestrictedIdentity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Embedded PostgreSQL must run as a standard user or the restricted CairnServer service account.");
    }

    internal static PostgresJob Create()
    {
        var handle = CreateJobObject(IntPtr.Zero, null);
        const uint killOnJobClose = 0x2000;
        var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = killOnJobClose } };
        if (!handle.IsInvalid && SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            return new PostgresJob(handle);
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, "Could not establish the PostgreSQL shutdown Job Object.");
    }

    internal Process Start(ProcessStartInfo start)
    {
        var size = UIntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(checked((int)size.ToUInt64()));
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize PostgreSQL process attributes.");
            try
            {
                return StartAssigned(start, attributes);
            }
            finally { DeleteProcThreadAttributeList(attributes); }
        }
        finally { Marshal.FreeHGlobal(attributes); }
    }

    private Process StartAssigned(ProcessStartInfo start, IntPtr attributes)
    {
        // Assign the process when Windows creates it, before any PostgreSQL code can run.
        const int jobList = 0x0002000d;
        var jobs = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            Marshal.WriteIntPtr(jobs, handle.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(jobList), jobs, (UIntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not assign PostgreSQL to its shutdown Job Object.");

            var startup = new ExtendedStartup
            {
                Startup = new StartupInfo { Size = Marshal.SizeOf<ExtendedStartup>() },
                Attributes = attributes
            };
            var command = new StringBuilder(string.Join(' ', start.ArgumentList.Prepend(start.FileName).Select(Quote)));
            const uint extendedStartup = 0x00080000, noWindow = 0x08000000;
            if (!CreateProcess(start.FileName, command, IntPtr.Zero, IntPtr.Zero, false, extendedStartup | noWindow,
                IntPtr.Zero, null, ref startup, out var child))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start embedded PostgreSQL in its shutdown Job Object.");
            using var processHandle = new SafeFileHandle(child.Process, ownsHandle: true);
            using var threadHandle = new SafeFileHandle(child.Thread, ownsHandle: true);
            return Process.GetProcessById(child.ProcessId);
        }
        finally { Marshal.FreeHGlobal(jobs); }
    }

    private static string Quote(string argument)
    {
        var quoted = new StringBuilder().Append('"');
        var slashes = 0;
        foreach (var value in argument)
        {
            if (value == '\\')
            {
                slashes++;
                continue;
            }
            quoted.Append('\\', value == '"' ? slashes * 2 + 1 : slashes).Append(value);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        internal uint ActiveProcessLimit;
        internal UIntPtr Affinity;
        internal uint Priority, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        internal BasicLimits Basic;
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits info, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        internal int Size;
        internal IntPtr Reserved, Desktop, Title;
        internal uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        internal ushort Show, ReservedSize;
        internal IntPtr ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedStartup
    {
        internal StartupInfo Startup;
        internal IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal IntPtr Process, Thread;
        internal int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, int flags, ref UIntPtr size);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value,
        UIntPtr size, IntPtr previous, IntPtr returnedSize);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment,
        string? directory, ref ExtendedStartup startup, out ProcessInfo process);
}
