namespace DLNACast.Core.Audio;

public sealed record VirtualSpeakerDriverPackageInfo(
    string InstallerDirectory,
    string InstallScriptPath,
    string? InstallLauncherPath,
    string PackageDirectory,
    string? ZipArchivePath)
{
    public bool IsInstallable =>
        File.Exists(InstallScriptPath) &&
        File.Exists(Path.Combine(PackageDirectory, "VirtualAudioDriver.inf")) &&
        File.Exists(Path.Combine(PackageDirectory, "dlnacastvirtualspeaker.cat"));
}

public static class VirtualSpeakerDriverPackage
{
    public const string BundledFolderName = "VirtualSpeakerDriver";
    public const string InstallScriptFileName = "Install-VirtualSpeaker.ps1";
    public const string InstallLauncherFileName = "Install-VirtualSpeaker.cmd";
    public const string DefaultZipFileName = "DLNACast-VirtualSpeaker-x64.zip";

    public static string GetInstallLogPath() =>
        Path.Combine(Path.GetTempPath(), "DLNACast-VirtualSpeaker-install.log");

    public static VirtualSpeakerDriverPackageInfo? TryLocate(string? baseDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);

        var bundled = CreateInfo(
            Path.Combine(root, BundledFolderName),
            Path.Combine(root, BundledFolderName, "package"));
        if (bundled.IsInstallable)
        {
            return bundled;
        }

        var current = new DirectoryInfo(root);
        for (var depth = 0; depth < 6 && current is not null; depth++, current = current.Parent)
        {
            var installerDir = Path.Combine(
                current.FullName,
                "drivers",
                "DLNACast.VirtualSpeaker",
                "x64",
                "Release",
                "installer",
                "DLNACast-VirtualSpeaker-x64");
            var installerCandidate = CreateInfo(installerDir, Path.Combine(installerDir, "package"));
            if (installerCandidate.IsInstallable)
            {
                return installerCandidate;
            }

            var repoDriverDir = Path.Combine(current.FullName, "drivers", "DLNACast.VirtualSpeaker");
            var repoCandidate = CreateInfo(
                repoDriverDir,
                Path.Combine(repoDriverDir, "x64", "Release", "package"));
            if (repoCandidate.IsInstallable)
            {
                return repoCandidate;
            }
        }

        return null;
    }

    public static VirtualSpeakerDriverPackageInfo StageForUserAccess(
        VirtualSpeakerDriverPackageInfo source,
        string? stagingRoot = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        var targetRoot = string.IsNullOrWhiteSpace(stagingRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MiPlayCast",
                BundledFolderName)
            : Path.GetFullPath(stagingRoot);

        if (Directory.Exists(targetRoot))
        {
            Directory.Delete(targetRoot, recursive: true);
        }
        Directory.CreateDirectory(targetRoot);

        CopyDirectoryRecursive(source.InstallerDirectory, targetRoot);

        var targetPackageDir = Path.Combine(targetRoot, "package");
        if (!string.Equals(
                Path.GetFullPath(source.PackageDirectory),
                Path.GetFullPath(Path.Combine(source.InstallerDirectory, "package")),
                StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(source.PackageDirectory))
        {
            CopyDirectoryRecursive(source.PackageDirectory, targetPackageDir);
        }

        var staged = CreateInfo(targetRoot, targetPackageDir);
        if (staged.ZipArchivePath is null &&
            !string.IsNullOrWhiteSpace(source.ZipArchivePath) &&
            File.Exists(source.ZipArchivePath))
        {
            var targetZip = Path.Combine(targetRoot, Path.GetFileName(source.ZipArchivePath));
            File.Copy(source.ZipArchivePath, targetZip, overwrite: true);
            staged = staged with { ZipArchivePath = targetZip };
        }

        return staged;
    }

    private static VirtualSpeakerDriverPackageInfo CreateInfo(
        string installerDirectory,
        string packageDirectory)
    {
        var installScriptPath = Path.Combine(installerDirectory, InstallScriptFileName);
        var launcherCandidate = Path.Combine(installerDirectory, InstallLauncherFileName);
        var installLauncherPath = File.Exists(launcherCandidate) ? launcherCandidate : null;

        string? zipPath = null;
        if (Directory.Exists(installerDirectory))
        {
            var defaultZip = Path.Combine(installerDirectory, DefaultZipFileName);
            zipPath = File.Exists(defaultZip)
                ? defaultZip
                : Directory.EnumerateFiles(installerDirectory, "DLNACast-VirtualSpeaker-*.zip").FirstOrDefault();
        }

        return new VirtualSpeakerDriverPackageInfo(
            installerDirectory,
            installScriptPath,
            installLauncherPath,
            packageDirectory,
            zipPath);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var targetFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, targetFile, overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var targetSubDir = Path.Combine(destinationDir, Path.GetFileName(subDir));
            CopyDirectoryRecursive(subDir, targetSubDir);
        }
    }
}
