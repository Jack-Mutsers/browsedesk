using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BrowseDesk.Audio;

/// <summary>
/// Browsers play sound from a child process (Chrome's audio service, Firefox's content processes). Capturing and
/// routing work on the app's root process, the topmost ancestor with the same executable name.
/// </summary>
public static class ProcessTree
{
    public sealed record Entry(int ProcessId, int ParentId, string ExeName);

    public static int RootOf(int processId, IReadOnlyDictionary<int, Entry> processes)
    {
        if (!processes.TryGetValue(processId, out var current))
        {
            return processId;
        }

        var seen = new HashSet<int> { current.ProcessId };
        while (processes.TryGetValue(current.ParentId, out var parent)
            && string.Equals(parent.ExeName, current.ExeName, StringComparison.OrdinalIgnoreCase)
            && seen.Add(parent.ProcessId))
        {
            current = parent;
        }

        return current.ProcessId;
    }

    /// <summary>All processes with their parent, from a Toolhelp snapshot.</summary>
    public static Dictionary<int, Entry> Snapshot()
    {
        var processes = new Dictionary<int, Entry>();
        var snapshot = CreateToolhelp32Snapshot(0x2, 0);
        if (snapshot == -1)
        {
            return processes;
        }

        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
            {
                processes[(int)entry.th32ProcessID] = new Entry((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return processes;
    }

    public static string DisplayName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            var description = process.MainModule?.FileVersionInfo.FileDescription;
            return string.IsNullOrWhiteSpace(description) ? process.ProcessName : description;
        }
        catch (Exception)
        {
            return $"Process {processId}";
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
