using DLNACast.Core.Platform;
using Xunit;

namespace DLNACast.Tests;

public sealed class WindowsStartupManagerTests
{
    [Fact]
    public void BuildCommandLineAndDetectsMinimizedArguments()
    {
        var minimized = WindowsStartupManager.BuildCommandLine(@"D:\Tools\MiPlayCast\MiPlay Cast.exe", startMinimized: true);
        Assert.Equal("\"D:\\Tools\\MiPlayCast\\MiPlay Cast.exe\" --minimized", minimized);

        var normal = WindowsStartupManager.BuildCommandLine(@"D:\Tools\MiPlayCast\MiPlay Cast.exe", startMinimized: false);
        Assert.Equal("\"D:\\Tools\\MiPlayCast\\MiPlay Cast.exe\"", normal);

        Assert.True(WindowsStartupManager.HasMinimizedArgument(["DLNACast.App.exe", "--minimized"]));
        Assert.True(WindowsStartupManager.HasMinimizedArgument(["DLNACast.App.exe", "/MINIMIZED"]));
        Assert.False(WindowsStartupManager.HasMinimizedArgument(["DLNACast.App.exe"]));
    }

    [Fact]
    public void ResolvePreferredStartupExecutablePathPrefersVelopackParentStubWhenPresent()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"miplay-startup-{Guid.NewGuid():N}");
        var currentDir = Path.Combine(tempRoot, "current");
        var currentExe = Path.Combine(currentDir, "DLNACast.App.exe");
        var parentStub = Path.Combine(tempRoot, WindowsStartupManager.VelopackLauncherFileName);
        Directory.CreateDirectory(currentDir);
        try
        {
            File.WriteAllText(currentExe, string.Empty);

            // Without parent launcher stub, keeps current executable path.
            Assert.Equal(currentExe, WindowsStartupManager.ResolvePreferredStartupExecutablePath(currentExe));

            // With Velopack parent stub present, returns the stable parent launcher path.
            File.WriteAllText(parentStub, string.Empty);
            Assert.Equal(parentStub, WindowsStartupManager.ResolvePreferredStartupExecutablePath(currentExe));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
