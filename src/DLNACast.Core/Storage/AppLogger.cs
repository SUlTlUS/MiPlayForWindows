using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace DLNACast.Core.Storage;

public sealed class AppLogger
{
    private const long MaximumLogBytes = 2 * 1024 * 1024;
    private readonly string _logDirectory;
    private readonly Lock _sync = new();

    public AppLogger(string basePath)
    {
        BasePath = basePath;
        _logDirectory = Path.Combine(basePath, "logs");
        Directory.CreateDirectory(_logDirectory);
    }

    public string BasePath { get; }
    public string LogDirectory => _logDirectory;

    public void Info(string message) => Write("INFO", message);
    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message} | {FormatException(exception)}");

    private static string FormatException(Exception exception)
    {
        var sb = new StringBuilder();
        sb.Append(exception.GetType().Name).Append(": ").Append(exception.Message);

        var inner = exception.InnerException;
        for (var depth = 0; inner is not null && depth < 3; depth++)
        {
            sb.Append(" <- ").Append(inner.GetType().Name).Append(": ").Append(inner.Message);
            inner = inner.InnerException;
        }

        if (!string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            var topFrames = exception.StackTrace
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(6);
            var joined = string.Join(" | ", topFrames);
            if (!string.IsNullOrEmpty(joined))
            {
                sb.Append(" [Stack: ").Append(joined).Append(']');
            }
        }

        return sb.ToString();
    }

    public void ExportDiagnosticArchive(
        string destinationZipPath,
        string? appVersion = null,
        string? diagnosticsSnapshot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationZipPath);
        var destinationDir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrWhiteSpace(destinationDir))
        {
            Directory.CreateDirectory(destinationDir);
        }

        var temporaryPath = destinationZipPath + ".tmp";
        try
        {
            lock (_sync)
            {
                using var archiveStream = File.Create(temporaryPath);
                using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create);

                var logFiles = new[]
                {
                    "dlnacast.log",
                    "dlnacast.1.log",
                    "dlnacast.2.log",
                    "dlnacast.3.log",
                    "dlnacast.4.log",
                    "dlnacast.5.log",
                };
                foreach (var fileName in logFiles)
                {
                    CopyFileIntoArchive(archive, Path.Combine(_logDirectory, fileName), $"logs/{fileName}");
                }

                CopyFileIntoArchive(archive, Path.Combine(BasePath, "startup.log"), "startup.log");
                CopyFileIntoArchive(archive, Path.Combine(BasePath, "settings.json"), "settings.json");

                var envEntry = archive.CreateEntry("environment.txt", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(envEntry.Open(), new UTF8Encoding(false)))
                {
                    writer.WriteLine($"ExportedAt: {DateTimeOffset.Now:O}");
                    writer.WriteLine($"AppVersion: {(string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion)}");
                    writer.WriteLine($"OS: {Environment.OSVersion}");
                    writer.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
                    writer.WriteLine($"Architecture: {RuntimeInformation.ProcessArchitecture}");
                }

                if (!string.IsNullOrWhiteSpace(diagnosticsSnapshot))
                {
                    var diagEntry = archive.CreateEntry("diagnostics.txt", CompressionLevel.Optimal);
                    using var diagWriter = new StreamWriter(diagEntry.Open(), new UTF8Encoding(false));
                    diagWriter.Write(diagnosticsSnapshot);
                }
            }

            File.Move(temporaryPath, destinationZipPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
            catch
            {
            }
            throw;
        }
    }

    private static void CopyFileIntoArchive(ZipArchive archive, string sourcePath, string entryName)
    {
        if (!File.Exists(sourcePath)) return;
        using var sourceStream = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        sourceStream.CopyTo(entryStream);
    }

    private void Write(string level, string message)
    {
        lock (_sync)
        {
            RotateIfNeeded();
            var sanitized = message.Replace("\r", " ").Replace("\n", " ");
            File.AppendAllText(
                Path.Combine(_logDirectory, "dlnacast.log"),
                $"{DateTimeOffset.Now:O} [{level}] {sanitized}{Environment.NewLine}");
        }
    }

    private void RotateIfNeeded()
    {
        var active = Path.Combine(_logDirectory, "dlnacast.log");
        if (!File.Exists(active) || new FileInfo(active).Length < MaximumLogBytes)
        {
            return;
        }

        var oldest = Path.Combine(_logDirectory, "dlnacast.5.log");
        if (File.Exists(oldest)) File.Delete(oldest);
        for (var index = 4; index >= 1; index--)
        {
            var source = Path.Combine(_logDirectory, index == 1 ? "dlnacast.log" : $"dlnacast.{index}.log");
            var destination = Path.Combine(_logDirectory, $"dlnacast.{index + 1}.log");
            if (File.Exists(source)) File.Move(source, destination, overwrite: true);
        }
    }
}
