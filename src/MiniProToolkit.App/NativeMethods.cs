using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MiniProToolkit.App;

internal static class NativeMethods
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(
        SafePipeHandle pipe,
        out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        IntPtr process,
        uint flags,
        StringBuilder imagePath,
        ref int imagePathLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Confirms that a connected command pipe is served by a process with the same
    /// executable image as this client. Failure is deliberately fail-closed: a
    /// connected same-user pipe is not trusted merely because it has the expected name.
    /// </summary>
    internal static bool IsExpectedCommandPipeServer(SafePipeHandle pipe)
    {
        if (pipe is null || pipe.IsInvalid || pipe.IsClosed)
            return false;

        try
        {
            if (!GetNamedPipeServerProcessId(pipe, out var serverProcessId) || serverProcessId == 0)
                return false;

            var expectedPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(expectedPath))
                return false;

            var process = OpenProcess(ProcessQueryLimitedInformation, false, serverProcessId);
            if (process == IntPtr.Zero)
                return false;
            try
            {
                var buffer = new StringBuilder(1024);
                var length = buffer.Capacity;
                if (!QueryFullProcessImageName(process, 0, buffer, ref length))
                    return false;

                var actualPath = buffer.ToString(0, length);
                return string.Equals(
                    Path.GetFullPath(actualPath),
                    Path.GetFullPath(expectedPath),
                    StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                _ = CloseHandle(process);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
            Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
