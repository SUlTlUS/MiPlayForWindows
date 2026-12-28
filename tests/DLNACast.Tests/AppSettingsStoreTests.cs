using System.IO.Compression;
using DLNACast.Core.Storage;

namespace DLNACast.Tests;

public sealed class AppSettingsStoreTests
{
    [Fact]
    public void ExportDiagnosticArchiveIncludesLogsSettingsAndEnvironment()
    {
        var basePath = Path.Combine(Path.GetTempPath(), $"dlnacast-export-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(basePath, "export", "logs.zip");
        try
        {
            var logger = new AppLogger(basePath);
            logger.Info("hello diagnostic log");
            logger.Error("outer failure", new InvalidOperationException("outer msg", new IOException("root cause")));
            File.WriteAllText(Path.Combine(basePath, "startup.log"), "startup ok");
            File.WriteAllText(Path.Combine(basePath, "settings.json"), """{"TransportMode":"MiPlay"}""");

            logger.ExportDiagnosticArchive(zipPath, "0.3.0", "Audio: Speakers (Realtek)");

            Assert.True(File.Exists(zipPath));
            using var archive = ZipFile.OpenRead(zipPath);
            var logEntry = archive.GetEntry("logs/dlnacast.log");
            Assert.NotNull(logEntry);
            using (var logReader = new StreamReader(logEntry!.Open()))
            {
                var logText = logReader.ReadToEnd();
                Assert.Contains("InvalidOperationException: outer msg", logText);
                Assert.Contains("IOException: root cause", logText);
            }
            Assert.NotNull(archive.GetEntry("startup.log"));
            Assert.NotNull(archive.GetEntry("settings.json"));
            var diagEntry = archive.GetEntry("diagnostics.txt");
            Assert.NotNull(diagEntry);
            using (var diagReader = new StreamReader(diagEntry!.Open()))
            {
                Assert.Contains("Speakers (Realtek)", diagReader.ReadToEnd());
            }
            var envEntry = archive.GetEntry("environment.txt");
            Assert.NotNull(envEntry);
            using var reader = new StreamReader(envEntry!.Open());
            var envText = reader.ReadToEnd();
            Assert.Contains("AppVersion: 0.3.0", envText);
        }
        finally
        {
            if (Directory.Exists(basePath)) Directory.Delete(basePath, recursive: true);
        }
    }

    [Fact]
    public async Task PersistsMiPlayTimeOffsetMilliseconds()
    {
        var basePath = Path.Combine(Path.GetTempPath(), $"dlnacast-settings-{Guid.NewGuid():N}");
        try
        {
            var store = new AppSettingsStore(basePath);
            await store.SaveAsync(new AppSettings(MiPlayTimeOffsetMilliseconds: 650));

            var loaded = await store.LoadAsync();

            Assert.Equal(650, loaded.MiPlayTimeOffsetMilliseconds);
        }
        finally
        {
            if (Directory.Exists(basePath)) Directory.Delete(basePath, recursive: true);
        }
    }

    [Fact]
    public async Task OlderSettingsKeepTheTabletPlaybackDelayDefault()
    {
        var basePath = Path.Combine(Path.GetTempPath(), $"dlnacast-settings-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(basePath);
            await File.WriteAllTextAsync(
                Path.Combine(basePath, "settings.json"),
                """
                {
                  "TransportMode": "MiPlay",
                  "SpeakerOnlyPlayback": true
                }
                """);

            var loaded = await new AppSettingsStore(basePath).LoadAsync();

            Assert.Equal(0, loaded.MiPlayTimeOffsetMilliseconds);
        }
        finally
        {
            if (Directory.Exists(basePath)) Directory.Delete(basePath, recursive: true);
        }
    }
}
