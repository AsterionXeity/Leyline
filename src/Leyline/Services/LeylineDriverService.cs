using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using Leyline.VirtualAudio;
using Microsoft.Win32;

namespace Leyline.Services;

public enum LeylineDriverState
{
    /// <summary>usbip-win2 is not installed and no installer ships next to Leyline.exe (local build).</summary>
    NotBundled,
    /// <summary>usbip-win2 is not installed; the bundled installer can install it.</summary>
    NotInstalled,
    /// <summary>Leyline's former kernel driver is still installed: it must go before the USB sound card is installed.</summary>
    OldDriverPresent,
    /// <summary>usbip-win2 is installed.</summary>
    Installed
}

/// <summary>
/// What Leyline's audio devices need from Windows: usbip-win2, whose Microsoft-signed driver attaches Leyline's
/// virtual USB sound card (<see cref="VirtualAudioHost"/>), and the removal of Leyline's former test-signed kernel
/// driver. Leyline ships the usbip-win2 installer in a Redist\ folder next to Leyline.exe.
/// </summary>
public static class LeylineDriverService
{
    public const string DeviceName = "Leyline Virtual Audio";

    // Leyline's former kernel driver (driver\LeylineVAD, removed): its device and driver package.
    private const string OldDriverHardwareId = @"Root\LeylineVAD";
    private const string OldDriverInfName = "leylinevad.inf";

    // Devices from before that: copies of Valve's Steam Streaming Microphone driver renamed Leyline / VoidPatch.
    private const string LegacyValveHardwareId = @"ROOT\SteamStreamingMicrophone";

    private static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Leyline");

    private static string LogFilePath => Path.Combine(AppDataDir, "driver.log");

    private static string LegacyNodesFilePath => Path.Combine(AppDataDir, "leyline-driver-nodes.json");

    /// <summary>The usbip-win2 installer shipped with this build, or null.</summary>
    public static string? BundledUsbipInstaller
    {
        get
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Redist", "usbip-win2-setup.exe");
                return File.Exists(path) ? path : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>Appends a line to %APPDATA%\Leyline\driver.log (the elevated helper's only record).</summary>
    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            string elevation = IsRunningAsAdministrator() ? "admin" : "user";
            File.AppendAllText(LogFilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId} {elevation}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static LeylineDriverState GetState()
    {
        if (FindDeviceInstances(OldDriverHardwareId).Count > 0)
            return LeylineDriverState.OldDriverPresent;
        if (VirtualAudioHost.FindUsbip() != null)
            return LeylineDriverState.Installed;
        return BundledUsbipInstaller != null ? LeylineDriverState.NotInstalled : LeylineDriverState.NotBundled;
    }

    /// <summary>
    /// Sets up Leyline's audio devices with one administrator prompt (Leyline.exe --setup-audio, elevated): removes
    /// the old kernel driver and installs usbip-win2 from the bundled installer when it is missing.
    /// </summary>
    public static bool RunElevatedSetup(out string statusMessage)
    {
        if (GetState() == LeylineDriverState.NotBundled)
        {
            statusMessage = "usbip-win2 is not installed, and this build of Leyline does not include its installer.";
            return false;
        }

        int code = RunElevated(Environment.ProcessPath ?? string.Empty, "--setup-audio");
        bool ok = GetState() == LeylineDriverState.Installed;
        statusMessage = ok
            ? "Leyline Virtual Audio is set up: its devices are starting."
            : code == -1 ? "Administrator approval was cancelled."
            : $@"Setup failed (code {code}); see %APPDATA%\Leyline\driver.log.";
        return ok;
    }

    /// <summary>
    /// Elevated (--setup-audio, run by the installer and by <see cref="RunElevatedSetup"/>): removes Leyline's old
    /// driver, then installs usbip-win2 silently from the bundled installer when it is not installed yet.
    /// </summary>
    public static bool SetupElevated(out string message)
    {
        if (!RemoveOldDriverElevated(out message))
            return false;

        if (VirtualAudioHost.FindUsbip() != null)
        {
            message += " usbip-win2 is installed.";
            return true;
        }

        string? installer = BundledUsbipInstaller;
        if (installer == null)
        {
            message += " usbip-win2 is not installed and no installer is bundled.";
            return false;
        }

        try
        {
            Log($"installing {Path.GetFileName(installer)}");
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = installer,
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(300000);
            Log($"usbip-win2 installer exited with {(proc is { HasExited: true } ? proc.ExitCode : -2)}");
        }
        catch (Exception ex)
        {
            message += $" usbip-win2 installer failed: {ex.Message}";
            return false;
        }

        bool ok = VirtualAudioHost.FindUsbip() != null;
        message += ok ? " Installed usbip-win2." : " usbip-win2 did not install.";
        return ok;
    }

    /// <summary>Starts a program elevated and waits; returns its exit code, or -1 when the prompt was cancelled.</summary>
    private static int RunElevated(string fileName, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (proc == null)
                return -1;
            proc.WaitForExit(300000);
            return proc.HasExited ? proc.ExitCode : -2;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return -1;   // the administrator prompt was cancelled
        }
    }

    /// <summary>
    /// Elevated (part of --setup-audio): removes Leyline's former kernel driver device and
    /// package, and the even older Valve-based devices. Leyline's USB sound card is named like the old device, and
    /// Windows numbers a second device of the same name ("2- Leyline Virtual Audio") for good, so this runs before
    /// the sound card is first installed.
    /// </summary>
    public static bool RemoveOldDriverElevated(out string message)
    {
        if (!IsRunningAsAdministrator())
        {
            message = "Administrator rights are required.";
            return false;
        }

        try
        {
            int removed = 0;
            foreach (string instanceId in FindDeviceInstances(OldDriverHardwareId))
            {
                if (RunTool("pnputil.exe", $"/remove-device \"{instanceId}\"") == 0)
                    removed++;
            }
            foreach (string published in FindPublishedDriverPackages(OldDriverInfName))
                RunTool("pnputil.exe", $"/delete-driver {published} /uninstall /force");

            RemoveLegacyValveDevices();

            message = $"Removed {removed} old Leyline Virtual Audio device(s).";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Removing the old driver failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Removes copies of Valve's Steam Streaming Microphone driver renamed "Leyline ..." / "VoidPatch ...", plus leftover
    /// endpoint entries named VoidPatch. Valve's own Steam devices (ROOT\STEAMSTREAMINGMICROPHONE) are never touched.
    /// </summary>
    private static void RemoveLegacyValveDevices()
    {
        foreach (string instanceId in FindDeviceInstances(LegacyValveHardwareId))
        {
            string friendlyName = string.Empty;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
                friendlyName = key?.GetValue("FriendlyName") as string ?? key?.GetValue("DeviceDesc") as string ?? string.Empty;
            }
            catch { }

            if (friendlyName.Contains("Leyline", StringComparison.OrdinalIgnoreCase) ||
                friendlyName.Contains("VoidPatch", StringComparison.OrdinalIgnoreCase))
            {
                int code = RunTool("pnputil.exe", $"/remove-device \"{instanceId}\"");
                Log($"Removed legacy device {instanceId} ({friendlyName}): exit {code}");
            }
        }

        RunTool("powershell.exe",
            "-NoProfile -WindowStyle Hidden -Command \"Get-PnpDevice -Class AudioEndpoint | " +
            "Where-Object FriendlyName -like '*VoidPatch*' | ForEach-Object { pnputil /remove-device $_.InstanceId | Out-Null }\"");

        try
        {
            if (File.Exists(LegacyNodesFilePath))
                File.Delete(LegacyNodesFilePath);
        }
        catch { }
    }

    /// <summary>Device instance IDs (under ROOT\MEDIA) whose hardware ID list contains <paramref name="hardwareId"/>.</summary>
    private static List<string> FindDeviceInstances(string hardwareId)
    {
        var result = new List<string>();
        try
        {
            using var media = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\MEDIA");
            if (media == null)
                return result;

            foreach (string sub in media.GetSubKeyNames())
            {
                using var dev = media.OpenSubKey(sub);
                if (dev?.GetValue("HardwareID") is string[] ids &&
                    ids.Any(id => id.Equals(hardwareId, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add($@"ROOT\MEDIA\{sub}");
                }
            }
        }
        catch { }
        return result;
    }

    /// <summary>Published names (oemNN.inf) of driver-store packages whose original name is <paramref name="originalInfName"/>.</summary>
    private static List<string> FindPublishedDriverPackages(string originalInfName)
    {
        var result = new List<string>();
        string output = RunToolCapture("pnputil.exe", "/enum-drivers", out _);
        string? published = null;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("Published Name:", StringComparison.OrdinalIgnoreCase))
                published = line["Published Name:".Length..].Trim();
            else if (line.StartsWith("Original Name:", StringComparison.OrdinalIgnoreCase) &&
                     line["Original Name:".Length..].Trim().Equals(originalInfName, StringComparison.OrdinalIgnoreCase) &&
                     published != null)
                result.Add(published);
        }
        return result;
    }

    private static int RunTool(string fileName, string arguments)
    {
        string output = RunToolCapture(fileName, arguments, out int exitCode);
        if (!string.IsNullOrWhiteSpace(output))
            Log($"{Path.GetFileNameWithoutExtension(fileName)} {arguments}: {output.Trim().Replace(Environment.NewLine, " | ")}");
        return exitCode;
    }

    private static string RunToolCapture(string fileName, string arguments, out int exitCode)
    {
        exitCode = -1;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null)
                return string.Empty;
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(60000);
            exitCode = p.ExitCode;
            return output;
        }
        catch (Exception ex)
        {
            Log($"{fileName} {arguments}: {ex.Message}");
            return string.Empty;
        }
    }
}
