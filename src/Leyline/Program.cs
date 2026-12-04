using Leyline.Service;

namespace Leyline;

/// <summary>
/// Leyline.exe's entry point (in place of the one WinUI generates): <c>--service</c> runs the Leyline Audio service
/// (Windows starts it so; see <see cref="LeylineAudioService"/>) and <c>--service-console</c> runs it in a console,
/// both without any UI; <c>--install-service</c> and <c>--uninstall-service</c> (elevated, run by the installer)
/// register and remove it. Everything else starts the app.
/// </summary>
public static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--service", StringComparer.OrdinalIgnoreCase))
            return LeylineAudioService.RunAsService();
        if (args.Contains("--service-console", StringComparer.OrdinalIgnoreCase))
            return LeylineAudioService.RunInConsole();
        if (args.Contains("--install-service", StringComparer.OrdinalIgnoreCase))
            return LeylineAudioService.Install();
        if (args.Contains("--uninstall-service", StringComparer.OrdinalIgnoreCase))
            return LeylineAudioService.Uninstall();

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Microsoft.UI.Xaml.Application.Start(_ =>
        {
            var context = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }
}
