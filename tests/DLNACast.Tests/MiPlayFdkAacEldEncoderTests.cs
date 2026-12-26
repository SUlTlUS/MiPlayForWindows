using DLNACast.Core.MiPlay;

namespace DLNACast.Tests;

public sealed class MiPlayFdkAacEldEncoderTests
{
    [Fact]
    public void NativeStructSizesMatchFraunhoferAacEncAbiOnX64()
    {
        var (bufDesc, inArgs, outArgs, infoStruct) = MiPlayFdkAacEldEncoder.GetNativeStructSizes();
        if (IntPtr.Size == 8)
        {
            Assert.Equal(40, bufDesc);
        }
        Assert.Equal(8, inArgs);
        Assert.Equal(16, outArgs);
        Assert.Equal(96, infoStruct);
    }

    [Fact]
    public void AvailabilityCheckAndStartFailGracefullyWhenDllAbsent()
    {
        var available = MiPlayFdkAacEldEncoder.IsAvailable;
        if (!available)
        {
            Assert.Null(MiPlayFdkAacEldEncoder.LoadedLibraryPath);
            Assert.Throws<DllNotFoundException>(() => MiPlayFdkAacEldEncoder.Start());
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(MiPlayFdkAacEldEncoder.LoadedLibraryPath));
        }
    }
}
