using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;

namespace HostMcp.CLI;

internal static partial class DaemonLauncher
{
    internal static void Start(string provider)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine the CLI executable path.");
        var command = $"\"{executable}\"";
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assembly = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(assembly))
            {
                throw new InvalidOperationException("Unable to locate the CLI assembly.");
            }

            command += $" \"{assembly}\"";
        }

        if (provider.Trim().ToLowerInvariant() is not ("auto" or "pcomm" or "ehllapi" or "fake"))
        {
            throw new ArgumentException($"Unknown terminal provider '{provider}'.", nameof(provider));
        }

        // Redirecting the daemon's own output still lets it inherit the caller's pipe handles.
        // Disable handle inheritance entirely so the parent can observe EOF when the CLI exits.
        const uint createNoWindow = 0x08000000;
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        var args = $"{command} daemon --provider {provider.Trim()}\0".ToCharArray();
        if (!CreateProcessW(executable, args, 0, 0, false, createNoWindow, 0, AppContext.BaseDirectory,
            ref startup, out var child))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        _ = CloseHandle(child.Thread);
        _ = CloseHandle(child.Process);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Attributes, Flags;
        public short ShowWindow, ReservedSize;
        public nint ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(string application, [In, Out] char[] commandLine,
        nint processAttributes, nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags, nint environment, string directory, ref StartupInfo startup, out ProcessInfo child);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
