using System.Collections.Concurrent;
using System.Diagnostics;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Streaming PCM-to-ADTS adapter for the MiPlay WFD source path. It owns only
/// a local FFmpeg child process and never opens a network endpoint.
/// </summary>
public sealed class MiPlayFfmpegAacEncoder : IMiPlayAacEncoder
{
    public bool IsLowLatencyInProcess => false;
    public const int InputSampleRate = 48_000;
    public const int InputChannels = 2;
    public const int InputBitsPerSample = 16;
    public const int OutputSampleRate = 48_000;
    public const int OutputChannels = 2;
    public const int OutputBitRate = 128_000;
    public const int InputProbeSizeBytes = 32;

    private static readonly ConcurrentDictionary<string, bool> FdkAacSupportCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Process process;
    private readonly MiPlayAdtsStreamParser parser = new();
    private readonly bool isLatm;
    private readonly List<byte> latmPending = new(8 * 1024);
    private readonly Queue<byte[]> readyAccessUnits = new();
    private readonly byte[] outputBuffer = new byte[16 * 1024];
    private readonly Task<string> standardErrorTask;
    private bool inputCompleted;
    private bool outputCompleted;
    private bool disposed;

    private MiPlayFfmpegAacEncoder(Process process, bool isLatm = false)
    {
        this.process = process;
        this.isLatm = isLatm;
        standardErrorTask = process.StandardError.ReadToEndAsync();
    }

    public int ProcessId => process.Id;

    /// <summary>
    /// Probes an external FFmpeg executable (outside `rust/miplay-core`) for `libfdk_aac`
    /// encoder support, cached per path with a bounded timeout.
    /// </summary>
    public static bool ProbeFdkAacSupport(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) ||
            string.Equals(
                executablePath,
                MiPlayMediaFoundationAacEncoder.InProcessEncoderSentinel,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if ((Path.IsPathRooted(executablePath) || executablePath.Contains(Path.DirectorySeparatorChar)) &&
            !File.Exists(executablePath))
        {
            return false;
        }

        return FdkAacSupportCache.GetOrAdd(executablePath, static path =>
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                startInfo.ArgumentList.Add("-hide_banner");
                startInfo.ArgumentList.Add("-encoders");
                using var proc = Process.Start(startInfo);
                if (proc is null)
                {
                    return false;
                }
                var outputTask = proc.StandardOutput.ReadToEndAsync();
                if (!proc.WaitForExit(1500))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return false;
                }
                var stdout = outputTask.GetAwaiter().GetResult();
                return proc.ExitCode == 0 && stdout.Contains("libfdk_aac", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        });
    }

    public static IReadOnlyList<string> CreateArgumentList(
        int outputBitRate = OutputBitRate,
        string codecName = "aac")
    {
        if (outputBitRate is < 64_000 or > 320_000)
        {
            throw new ArgumentOutOfRangeException(nameof(outputBitRate));
        }
        if (codecName is not ("aac" or "aac_mf" or "libfdk_aac"))
        {
            throw new ArgumentOutOfRangeException(nameof(codecName));
        }

        return
        [
            "-hide_banner",
            "-loglevel", "error",
            "-nostdin",
            // The format, rate, channels, and sample width are all explicit.
            // Without a bounded probe FFmpeg still buffers about 200 AAC-sized
            // PCM frames before starting aac_mf, adding more than four seconds
            // of content age to a live stream.
            "-probesize", InputProbeSizeBytes.ToString(),
            "-f", "s16le",
            "-ar", InputSampleRate.ToString(),
            "-ac", InputChannels.ToString(),
            "-i", "pipe:0",
            "-map_metadata", "-1",
            "-vn",
            "-c:a", codecName,
            "-profile:a", codecName == "aac_mf" ? "1" : "aac_low",
            "-ar", OutputSampleRate.ToString(),
            "-ac", OutputChannels.ToString(),
            "-b:a", outputBitRate.ToString(),
            "-f", "adts",
            "-flush_packets", "1",
            "pipe:1",
        ];
    }

    public static IReadOnlyList<string> CreateAacEldArgumentList(int outputBitRate = OutputBitRate)
    {
        if (outputBitRate is < 64_000 or > 320_000)
        {
            throw new ArgumentOutOfRangeException(nameof(outputBitRate));
        }

        return
        [
            "-hide_banner",
            "-loglevel", "error",
            "-nostdin",
            "-probesize", InputProbeSizeBytes.ToString(),
            "-f", "s16le",
            "-ar", InputSampleRate.ToString(),
            "-ac", InputChannels.ToString(),
            "-i", "pipe:0",
            "-map_metadata", "-1",
            "-vn",
            "-c:a", "libfdk_aac",
            "-profile:a", "aac_eld",
            "-ar", OutputSampleRate.ToString(),
            "-ac", OutputChannels.ToString(),
            "-b:a", outputBitRate.ToString(),
            "-f", "latm",
            "-flush_packets", "1",
            "pipe:1",
        ];
    }

    public static MiPlayFfmpegAacEncoder Start(
        string executablePath,
        int outputBitRate = OutputBitRate,
        string codecName = "aac") =>
        StartInternal(executablePath, CreateArgumentList(outputBitRate, codecName), isLatm: false);

    public static MiPlayFfmpegAacEncoder StartAacEld(
        string executablePath,
        int outputBitRate = OutputBitRate) =>
        StartInternal(executablePath, CreateAacEldArgumentList(outputBitRate), isLatm: true);

    private static MiPlayFfmpegAacEncoder StartInternal(
        string executablePath,
        IReadOnlyList<string> arguments,
        bool isLatm)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if ((Path.IsPathRooted(executablePath) || executablePath.Contains(Path.DirectorySeparatorChar)) &&
            !File.Exists(executablePath))
        {
            throw new FileNotFoundException("The requested FFmpeg executable does not exist.", executablePath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("FFmpeg did not start.");
            }
            return new MiPlayFfmpegAacEncoder(process, isLatm);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public async ValueTask WritePcmAsync(
        ReadOnlyMemory<byte> pcm,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (inputCompleted)
        {
            throw new InvalidOperationException("The FFmpeg PCM input has already completed.");
        }
        if (pcm.IsEmpty || pcm.Length % (InputChannels * (InputBitsPerSample / 8)) != 0)
        {
            throw new ArgumentException("PCM input must contain complete stereo signed-16 samples.", nameof(pcm));
        }

        await process.StandardInput.BaseStream.WriteAsync(pcm, cancellationToken).ConfigureAwait(false);
        await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (inputCompleted)
        {
            return;
        }

        await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        process.StandardInput.Close();
        inputCompleted = true;
    }

    /// <summary>
    /// Returns one normalized MPEG-2 AAC-LC 48 kHz stereo ADTS access unit, or
    /// null after a clean FFmpeg EOF. This method has a single-reader contract.
    /// </summary>
    public async ValueTask<byte[]?> ReadAccessUnitAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (readyAccessUnits.Count != 0)
        {
            return readyAccessUnits.Dequeue();
        }
        if (outputCompleted)
        {
            return null;
        }

        while (readyAccessUnits.Count == 0)
        {
            var read = await process.StandardOutput.BaseStream
                .ReadAsync(outputBuffer, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                outputCompleted = true;
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                var standardError = await standardErrorTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"FFmpeg AAC encoder exited with code {process.ExitCode}: {standardError.Trim()}");
                }
                var pendingBytes = isLatm ? latmPending.Count : parser.PendingByteCount;
                if (pendingBytes != 0)
                {
                    throw new InvalidDataException(
                        $"FFmpeg ended with {pendingBytes} incomplete {(isLatm ? "LATM" : "ADTS")} bytes.");
                }
                return null;
            }

            if (isLatm)
            {
                latmPending.AddRange(outputBuffer.AsSpan(0, read));
                var offset = 0;
                while (latmPending.Count - offset >= 3)
                {
                    if (latmPending[offset] != 0x56 || (latmPending[offset + 1] & 0xE0) != 0xE0)
                    {
                        throw new InvalidDataException("FFmpeg LATM stream lost LOAS synchronization.");
                    }
                    var payloadLen = ((latmPending[offset + 1] & 0x1F) << 8) | latmPending[offset + 2];
                    var totalLen = 3 + payloadLen;
                    if (latmPending.Count - offset < totalLen)
                    {
                        break;
                    }
                    var frame = new byte[totalLen];
                    latmPending.CopyTo(offset, frame, 0, totalLen);
                    readyAccessUnits.Enqueue(frame);
                    offset += totalLen;
                }
                if (offset > 0)
                {
                    latmPending.RemoveRange(0, offset);
                }
            }
            else
            {
                foreach (var accessUnit in parser.Push(outputBuffer.AsSpan(0, read)))
                {
                    readyAccessUnits.Enqueue(accessUnit);
                }
            }
        }

        return readyAccessUnits.Dequeue();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        try
        {
            if (!inputCompleted)
            {
                process.StandardInput.Close();
                inputCompleted = true;
            }
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The process may exit between HasExited and Kill.
        }
        finally
        {
            process.Dispose();
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(disposed, this);
}
