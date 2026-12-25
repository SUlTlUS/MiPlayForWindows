using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DLNACast.Core.Audio;

/// <summary>
/// High-resolution asynchronous wait backed by Windows high-resolution waitable
/// timers (CREATE_WAITABLE_TIMER_HIGH_RESOLUTION). Avoids 15.6 ms OS timer-tick
/// overshoots on 20 ms / 21.33 ms audio frames without altering global system
/// timer resolution.
/// </summary>
internal static class HighResolutionDelay
{
    private const uint CreateWaitableTimerManualReset = 0x0000_0001;
    private const uint CreateWaitableTimerHighResolution = 0x0000_0002;
    private const uint TimerAllAccess = 0x001F_0003;

    public static async ValueTask DelayAsync(
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        if (duration <= TimeSpan.Zero)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        // For long delays (> 100 ms), standard Task.Delay is cheap and accurate enough.
        if (!OperatingSystem.IsWindows() || duration.TotalMilliseconds > 100)
        {
            await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
            return;
        }

        var timerHandle = CreateWaitableTimerEx(
            IntPtr.Zero,
            null,
            CreateWaitableTimerManualReset | CreateWaitableTimerHighResolution,
            TimerAllAccess);
        if (timerHandle.IsInvalid)
        {
            timerHandle.Dispose();
            await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
            return;
        }

        using (timerHandle)
        {
            // Relative due time in 100-nanosecond intervals (negative value).
            var dueTime = -Math.Max(1L, duration.Ticks);
            if (!SetWaitableTimerEx(
                    timerHandle,
                    ref dueTime,
                    0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    0))
            {
                await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
                return;
            }

            using var waitHandle = new TimerWaitHandle(timerHandle);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registeredWait = ThreadPool.RegisterWaitForSingleObject(
                waitHandle,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                completion,
                Timeout.Infinite,
                executeOnlyOnce: true);
            using var cancellation = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetCanceled(),
                completion);
            try
            {
                await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                registeredWait.Unregister(null);
            }
        }
    }

    private sealed class TimerWaitHandle : WaitHandle
    {
        public TimerWaitHandle(SafeWaitHandle handle)
        {
            SafeWaitHandle = handle;
        }

        protected override void Dispose(bool explicitDisposing)
        {
            // Ownership of the SafeWaitHandle stays with the caller.
            SafeWaitHandle = new SafeWaitHandle(IntPtr.Zero, ownsHandle: false);
            base.Dispose(explicitDisposing);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimerEx(
        SafeWaitHandle hTimer,
        ref long lpDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        IntPtr wakeContext,
        uint tolerableDelay);
}
