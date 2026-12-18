using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nox.Infrastructure;

public static class WindowsCoreSignal
{
    private static readonly object gate = new();
    public static bool TryInterrupt(Process process) => TryInterrupt(process, out _);
    internal static bool TryInterrupt(Process process, out string reason)
    {
        lock (gate)
        {
            // Only a GUI/no-console coordinator may temporarily attach. Never detach a
            // developer's terminal or broadcast a signal into an inherited/shared console.
            reason = "";
            if (GetConsoleCP() != 0) { reason = "Coordinator has a console"; return false; }
            if (process.HasExited) { reason = "Process already exited"; return false; }
            if (!AttachConsole((uint)process.Id)) { reason = "AttachConsole: " + Marshal.GetLastWin32Error(); return false; }
            try
            {
                var ids = new uint[16];
                var count = GetConsoleProcessList(ids, (uint)ids.Length);
                if (count != 2 || !ids.Take((int)count).Contains((uint)Environment.ProcessId) ||
                    !ids.Take((int)count).Contains((uint)process.Id)) { reason = "Console not private: " + count; return false; }
                // A new console gives its root process its own process group. Target that
                // group with CTRL_BREAK: unlike a CTRL_C broadcast it never hits the UI.
                return GenerateConsoleCtrlEvent(1, (uint)process.Id);
            }
            finally
            {
                FreeConsole();
            }
        }
    }
    [DllImport("kernel32.dll")] private static extern uint GetConsoleCP();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetConsoleProcessList([Out] uint[] ids, uint count);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint signal, uint processGroup);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeConsole();
}
