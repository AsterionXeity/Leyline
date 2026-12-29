using Microsoft.UI.Xaml;
using Leyline.Services;
using Leyline.ViewModels;
using Leyline.Views;
using Leyline.Vst;

namespace Leyline;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private MainWindow? _mainWindow;

    public App()
    {
        InitializeComponent();
        // Audio runs in this process: avoid the long blocking garbage collections that would stall it (a click)
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        // Also when the service runs the sound card: the app's side of the cables needs the 1 ms timer too
        VirtualAudio.PreciseTimer.Enable();
        // A UI error otherwise only shows as a crash in WinUI with no message: write what it was to the log
        UnhandledException += (_, e) => LeylineDriverService.Log($"UI error: {e.Exception}");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string[] cliArgs = Environment.GetCommandLineArgs();

        // 0. Carry settings and driver-node records over from the app's former name (VoidPatch)
        LegacyMigration.Run();

        // 1. Handle isolated VST probe CLI mode
        int probeIdx = Array.FindIndex(cliArgs, a => a.Equals("--probe-vst", StringComparison.OrdinalIgnoreCase));
        if (probeIdx >= 0 && probeIdx + 1 < cliArgs.Length)
        {
            int code = VstScanner.RunIsolatedVstProbeCli(cliArgs[probeIdx + 1]);
            Environment.Exit(code);
            return;
        }

        // 2. Elevated setup of Leyline's audio devices: removes the old kernel driver and installs usbip-win2
        //    (the installer and LeylineDriverService run this)
        if (cliArgs.Contains("--setup-audio", StringComparer.OrdinalIgnoreCase))
        {
            LeylineDriverService.Log("--setup-audio: started");
            bool ok = LeylineDriverService.SetupElevated(out string message);
            LeylineDriverService.Log($"--setup-audio: {(ok ? "ok" : "FAILED")} - {message}");
            Environment.Exit(ok ? 0 : 1);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "Global\\Leyline_AudioEngine_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Win32DialogService.ShowMessage(
                IntPtr.Zero,
                "Leyline is already running (check your Windows System Tray).",
                "Leyline Audio Mixer",
                Win32DialogService.MB_OK | Win32DialogService.MB_ICONINFORMATION);
            Environment.Exit(0);
            return;
        }

        // Before the view model, whose startup plugin scan can report progress
        NotificationService.Initialize();

        // Leyline's virtual sound card: its cables run from now on; Windows sees the devices a few seconds later
        // (unless Leyline's old kernel driver is still installed, which the driver setup prompt removes first)
        if (LeylineDriverService.GetState() == LeylineDriverState.Installed)
            LeylineCableService.Host.Start();

        var vm = new MainViewModel();
        NotificationService.IsEnabled = () => vm.Config.ShowNotifications;
        _mainWindow = new MainWindow(vm);

        bool minimized = cliArgs.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        _mainWindow.Activate();
        if (minimized)
            _mainWindow.HideToTray();
        NotificationService.ShowStarted(inTray: minimized);
    }
}
