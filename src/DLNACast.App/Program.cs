using Microsoft.UI.Dispatching;
using Velopack;

namespace DLNACast.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Must execute first so Velopack install/update/uninstall hooks exit promptly.
        VelopackApp.Build().Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Microsoft.UI.Xaml.Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(
                DispatcherQueue.GetForCurrentThread());
            System.Threading.SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }
}
