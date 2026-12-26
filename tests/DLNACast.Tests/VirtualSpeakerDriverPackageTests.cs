using DLNACast.Core.Audio;

namespace DLNACast.Tests;

public sealed class VirtualSpeakerDriverPackageTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "DLNACast.Tests.DriverPkg." + Guid.NewGuid().ToString("N"));

    [Fact]
    public void TryLocateFindsBundledInstallerWhenRequiredFilesExist()
    {
        var bundledDir = Path.Combine(_tempRoot, VirtualSpeakerDriverPackage.BundledFolderName);
        var packageDir = Path.Combine(bundledDir, "package");
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(Path.Combine(bundledDir, VirtualSpeakerDriverPackage.InstallScriptFileName), "# script");
        File.WriteAllText(Path.Combine(bundledDir, VirtualSpeakerDriverPackage.InstallLauncherFileName), "@echo off");
        File.WriteAllText(Path.Combine(bundledDir, VirtualSpeakerDriverPackage.DefaultZipFileName), "zip");
        File.WriteAllText(Path.Combine(packageDir, "VirtualAudioDriver.inf"), "[Version]");
        File.WriteAllText(Path.Combine(packageDir, "dlnacastvirtualspeaker.cat"), "cat");

        var located = VirtualSpeakerDriverPackage.TryLocate(_tempRoot);

        Assert.NotNull(located);
        Assert.True(located!.IsInstallable);
        Assert.Equal(bundledDir, located.InstallerDirectory);
        Assert.Equal(packageDir, located.PackageDirectory);
        Assert.Equal(Path.Combine(bundledDir, VirtualSpeakerDriverPackage.InstallLauncherFileName), located.InstallLauncherPath);
        Assert.Equal(Path.Combine(bundledDir, VirtualSpeakerDriverPackage.DefaultZipFileName), located.ZipArchivePath);
    }

    [Fact]
    public void TryLocateReturnsNullWhenCatalogOrInfIsMissing()
    {
        var bundledDir = Path.Combine(_tempRoot, VirtualSpeakerDriverPackage.BundledFolderName);
        var packageDir = Path.Combine(bundledDir, "package");
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(Path.Combine(bundledDir, VirtualSpeakerDriverPackage.InstallScriptFileName), "# script");
        File.WriteAllText(Path.Combine(packageDir, "VirtualAudioDriver.inf"), "[Version]");

        var located = VirtualSpeakerDriverPackage.TryLocate(_tempRoot);

        Assert.Null(located);
    }

    [Fact]
    public void StageForUserAccessCopiesInstallerFilesAndZipToTargetDirectory()
    {
        var sourceDir = Path.Combine(_tempRoot, "source", VirtualSpeakerDriverPackage.BundledFolderName);
        var sourcePackageDir = Path.Combine(sourceDir, "package");
        var stagingDir = Path.Combine(_tempRoot, "staging");
        Directory.CreateDirectory(sourcePackageDir);
        File.WriteAllText(Path.Combine(sourceDir, VirtualSpeakerDriverPackage.InstallScriptFileName), "# script");
        File.WriteAllText(Path.Combine(sourceDir, VirtualSpeakerDriverPackage.InstallLauncherFileName), "@echo off");
        File.WriteAllText(Path.Combine(sourceDir, VirtualSpeakerDriverPackage.DefaultZipFileName), "zip-content");
        File.WriteAllText(Path.Combine(sourcePackageDir, "VirtualAudioDriver.inf"), "[Version]");
        File.WriteAllText(Path.Combine(sourcePackageDir, "dlnacastvirtualspeaker.cat"), "cat");
        File.WriteAllText(Path.Combine(sourcePackageDir, "DLNACastVirtualSpeaker.sys"), "sys");

        var sourceInfo = VirtualSpeakerDriverPackage.TryLocate(Path.Combine(_tempRoot, "source"));
        Assert.NotNull(sourceInfo);

        var staged = VirtualSpeakerDriverPackage.StageForUserAccess(sourceInfo!, stagingDir);

        Assert.True(staged.IsInstallable);
        Assert.Equal(stagingDir, staged.InstallerDirectory);
        Assert.True(File.Exists(Path.Combine(stagingDir, VirtualSpeakerDriverPackage.InstallScriptFileName)));
        Assert.True(File.Exists(Path.Combine(stagingDir, VirtualSpeakerDriverPackage.InstallLauncherFileName)));
        Assert.True(File.Exists(Path.Combine(stagingDir, VirtualSpeakerDriverPackage.DefaultZipFileName)));
        Assert.True(File.Exists(Path.Combine(stagingDir, "package", "VirtualAudioDriver.inf")));
        Assert.True(File.Exists(Path.Combine(stagingDir, "package", "dlnacastvirtualspeaker.cat")));
        Assert.True(File.Exists(Path.Combine(stagingDir, "package", "DLNACastVirtualSpeaker.sys")));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}
