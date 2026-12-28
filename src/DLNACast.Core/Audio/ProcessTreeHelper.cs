using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DLNACast.Core.Audio;

internal static class ProcessTreeHelper
{
    private const uint Th32csSnapProcess = 0x0000_0002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    public static Dictionary<int, int> GetParentProcessMap()
    {
        var map = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == InvalidHandleValue || snapshot == IntPtr.Zero)
        {
            return map;
        }

        try
        {
            var entry = new ProcessEntry32W
            {
                dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>()
            };
            if (!Process32FirstW(snapshot, ref entry))
            {
                return map;
            }

            do
            {
                var pid = unchecked((int)entry.th32ProcessID);
                var parentPid = unchecked((int)entry.th32ParentProcessID);
                if (pid > 0 && parentPid > 0)
                {
                    map[pid] = parentPid;
                }
            } while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return map;
    }

    public static IReadOnlyList<int> GetProcessTreeIds(int rootProcessId)
    {
        if (rootProcessId <= 0)
        {
            return [];
        }

        var parentMap = GetParentProcessMap();
        var childrenByParent = new Dictionary<int, List<int>>();
        foreach (var (pid, parentPid) in parentMap)
        {
            if (!childrenByParent.TryGetValue(parentPid, out var children))
            {
                children = [];
                childrenByParent[parentPid] = children;
            }
            children.Add(pid);
        }

        var result = new List<int>();
        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        if (visited.Add(rootProcessId))
        {
            queue.Enqueue(rootProcessId);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            result.Add(current);
            if (!childrenByParent.TryGetValue(current, out var children))
            {
                continue;
            }
            foreach (var child in children)
            {
                if (visited.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }

        return result;
    }

    public static int ResolveSameNameRootProcessId(
        int processId,
        IReadOnlyDictionary<int, int> parentMap)
    {
        if (processId <= 0 || parentMap.Count == 0)
        {
            return processId;
        }

        string rootName;
        try
        {
            using var currentProc = Process.GetProcessById(processId);
            if (currentProc.HasExited)
            {
                return processId;
            }
            rootName = currentProc.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return processId;
        }

        var currentPid = processId;
        var visited = new HashSet<int> { currentPid };
        while (parentMap.TryGetValue(currentPid, out var parentPid) &&
               parentPid > 0 &&
               visited.Add(parentPid))
        {
            try
            {
                using var parentProc = Process.GetProcessById(parentPid);
                if (parentProc.HasExited ||
                    !string.Equals(parentProc.ProcessName, rootName, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                currentPid = parentPid;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                break;
            }
        }

        return currentPid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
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
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
