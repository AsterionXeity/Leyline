using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Leyline.Services;

/// <summary>What kind of app it is, which decides the channel the setup suggests for it.</summary>
public enum AppCategory { Other, Voice, Game, Music, Browser }

/// <summary>An app Leyline has seen: its real name, where its program is, and its category. Saved in the config.</summary>
public sealed class KnownAppInfo
{
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
    public AppCategory Category { get; set; }
}

/// <summary>
/// Names, icons and categories for apps: the name people know an app by (a game's window title, other apps' product
/// name) instead of its exe name, and whether it is a voice, game, music or browser app.
/// </summary>
public static class AppCatalog
{
    static readonly HashSet<string> Voice = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord", "discordptb", "discordcanary", "discorddevelopment", "vesktop", "teams", "ms-teams", "zoom",
        "skype", "slack", "ts3client_win64", "teamspeak", "teamspeak3", "mumble", "element", "signal", "whatsapp",
        "telegram", "guilded", "webex", "ciscowebex", "ringcentral",
    };

    static readonly HashSet<string> Browser = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi", "arc", "waterfox", "librewolf",
        "floorp", "zen", "thorium", "chromium", "iexplore", "yandex", "duckduckgo",
    };

    static readonly HashSet<string> Music = new(StringComparer.OrdinalIgnoreCase)
    {
        "spotify", "itunes", "applemusic", "music.ui", "musicbee", "foobar2000", "aimp", "winamp", "tidal", "deezer",
        "ytmdesktop", "youtube music desktop app", "youtube music", "amazon music", "amazonmusic", "qobuz",
        "soundcloud", "vlc", "fl64", "fl", "reaper", "ableton live", "bitwig studio", "cubase", "studio one",
    };

    // Tools and launchers that play sound now and then but are not something to give a channel
    static readonly HashSet<string> NotApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "obs64", "obs32", "obs", "streamlabs obs", "xsplit", "sharex", "openrgb", "claude", "explorer", "taskmgr",
        "taskmanagerdark", "teracopy", "steam", "steamwebhelper", "epicgameslauncher", "battle.net", "eadesktop",
        "galaxyclient", "upc", "leyline", "systemsettings", "shellexperiencehost", "audiodg", "nvcontainer",
        "nvidia share", "rtkuwp", "searchhost", "msedgewebview2",
    };

    static readonly string[] GamePathParts =
    [
        @"\steamapps\common\", @"\epic games\", @"\gog galaxy\games\", @"\gog games\", @"\riot games\",
        @"\ubisoft game launcher\games\", @"\ea games\", @"\xboxgames\", @"\battle.net\games\", @"\games\",
        @"\hoyoplay\games\", @"\wuthering waves\",
    ];

    /// <summary>A tool or launcher (OBS, ShareX, Steam, ...), never suggested for a channel.</summary>
    public static bool IsTool(string processName) =>
        NotApps.Contains(processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim());

    /// <summary>The category for an app: known names first, then where its program is installed.</summary>
    public static AppCategory Categorize(string processName, string? exePath)
    {
        string name = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (NotApps.Contains(name)) return AppCategory.Other;
        if (Voice.Contains(name)) return AppCategory.Voice;
        if (Browser.Contains(name)) return AppCategory.Browser;
        if (Music.Contains(name)) return AppCategory.Music;

        if (name.EndsWith("-Shipping", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("-Win64-", StringComparison.OrdinalIgnoreCase))
            return AppCategory.Game;
        if (!string.IsNullOrEmpty(exePath) && GamePathParts.Any(p => exePath.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return AppCategory.Game;
        return AppCategory.Other;
    }

    /// <summary>Everything Leyline can find out about a running process.</summary>
    public static KnownAppInfo Describe(uint processId, string processName)
    {
        string exe = ProcessPath(processId);
        var category = Categorize(processName, exe);
        return new KnownAppInfo
        {
            ProcessName = processName,
            ExePath = exe,
            Category = category,
            DisplayName = FriendlyName(processId, processName, exe, category)
        };
    }

    /// <summary>
    /// The name people know the app by, as it is installed: its Steam or Epic name, or its name in Windows' installed
    /// programs ("Arknights: Endfield", "Helium"), matched by its program or its install folder. Without one: the
    /// program's own description ("Google Chrome"), then for games the window title, and last its program name made
    /// readable ("BlueArchive" → "Blue Archive"). Window titles change with what an app shows (a tab, a song, a chat),
    /// so they come late.
    /// </summary>
    public static string FriendlyName(uint processId, string processName, string? exePath, AppCategory category)
    {
        // The exact program an installer or store named
        string? installed = InstalledApps.InstalledName(exePath, out bool exact);
        if (installed != null && exact)
            return installed;

        string title = string.Empty;
        try
        {
            using var p = Process.GetProcessById((int)processId);
            title = p.MainWindowTitle?.Trim() ?? string.Empty;
        }
        catch { }

        string product = string.Empty;
        try
        {
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                product = (info.FileDescription ?? string.Empty).Trim();
                if (IsUnhelpful(product, processName))
                    product = (info.ProductName ?? string.Empty).Trim();
                if (IsUnhelpful(product, processName))
                    product = string.Empty;
            }
        }
        catch { }

        // Another program in an installed app's folder (a game's own exe, a helper): games go by the folder's name,
        // other apps by their own description first ("Assetto Corsa CEF Layer" stays itself)
        if (installed != null && (category == AppCategory.Game || product.Length == 0))
            return installed;
        if (product.Length > 0)
            return product;
        if (category == AppCategory.Game && title.Length > 0 && title.Length <= 48)
            return title;
        if (title.Length > 0 && title.Length <= 48 && category != AppCategory.Other)
            return title;
        return Readable(processName);
    }

    /// <summary>A program name made readable: "BlueArchive" → "Blue Archive", "Control_DX12" → "Control DX12".</summary>
    public static string Readable(string processName)
    {
        string name = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        name = Regex.Replace(name, "[-_]+(Win64|Win32|Shipping)\b", "", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, "[_]+", " ");
        name = Regex.Replace(name, "(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
        return name.Trim().Length > 0 ? name.Trim() : processName;
    }

    static bool IsUnhelpful(string name, string processName) =>
        name.Length == 0 || name.Equals(processName, StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Unreal Engine", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BootstrapPackagedGame", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Unity", StringComparison.OrdinalIgnoreCase) && name.Length < 20;

    // ---- Program path and icon ---------------------------------------------------------------------------------

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    /// <summary>The program file of a running process (works for other users' and elevated processes too).</summary>
    public static string ProcessPath(uint processId)
    {
        IntPtr h = OpenProcess(0x1000, false, processId);   // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero)
            return string.Empty;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : string.Empty;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The program's icon (UI thread), or null.</summary>
    public static ImageSource? Icon(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath))
            return null;
        if (IconCache.TryGetValue(exePath, out var cached))
            return cached;

        ImageSource? image = null;
        try
        {
            if (File.Exists(exePath))
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (icon != null)
                {
                    using var bitmap = icon.ToBitmap();
                    var png = new MemoryStream();
                    bitmap.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                    png.Position = 0;
                    var bmp = new BitmapImage();
                    bmp.SetSource(png.AsRandomAccessStream());
                    image = bmp;
                }
            }
        }
        catch { }
        IconCache[exePath] = image;
        return image;
    }
}
