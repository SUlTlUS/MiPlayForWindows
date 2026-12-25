using System.Runtime.InteropServices;

namespace DLNACast.Core.Audio;

/// <summary>
/// Best-effort Windows Multimedia Class Scheduler Service (MMCSS) "Pro Audio"
/// scope. Because AvSetMmThreadCharacteristicsW is thread-affine, only keep
/// this scope alive on a single synchronous thread (never across an await).
/// </summary>
internal sealed class AudioThreadPriorityScope : IDisposable
{
    private static readonly AudioThreadPriorityScope NoOp = new(IntPtr.Zero);
    private IntPtr _handle;

    private AudioThreadPriorityScope(IntPtr handle)
    {
        _handle = handle;
    }

    public static AudioThreadPriorityScope TryEnterProAudio()
    {
        if (!OperatingSystem.IsWindows())
        {
            return NoOp;
        }

        try
        {
            uint taskIndex = 0;
            var handle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
            return handle == IntPtr.Zero ? NoOp : new AudioThreadPriorityScope(handle);
        }
        catch
        {
            return NoOp;
        }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            try { AvRevertMmThreadCharacteristics(handle); }
            catch { }
        }
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
}
