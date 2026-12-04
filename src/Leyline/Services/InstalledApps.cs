using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Leyline.Services;

/// <summary>
/// Apps installed on this PC that the setup can offer before they run: Steam and Epic games, and programs from
/// Windows' installed list that Leyline can sort (voice, music, browser). Built once, on a background thread.
/// </summary>
public static class InstalledApps
{
    static List<KnownAppInfo>? _cache;
    static readonly object Lock = new();

    static readonly string[] NotGames =
    [
        "Steamworks Common Redistributables", "SteamVR", "Proton", "Steam Linux Runtime", "Wallpaper Engine",
        "Soundpad", "Spacewar", "Source SDK", "Dedicated Server",
    ];

    public static List<KnownAppInfo> All()
    {
        lock (Lock)
        {
            if (_cache != null)
                return _cache;
            var list = new List<KnownAppInfo>();
            try { list.AddRange(SteamGames()); } catch { }
            try { list.AddRange(EpicGames()); } catch { }
            try { list.AddRange(RegistryApps()); } catch { }
            _cache = list
                .Where(a => !string.IsNullOrWhiteSpace(a.ProcessName))
                .GroupBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            return _cache;
        }
    }

    /// <summary>The installed app for a process name or a display name, if any.</summary>
    public static KnownAppInfo? Find(string name) =>
        All().FirstOrDefault(a => a.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                                  a.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase));

    // ---- Steam -----------------------------------------------------------------------------------------------

    static IEnumerable<KnownAppInfo> SteamGames()
    {
        string? steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        if (string.IsNullOrEmpty(steam))
            yield break;
        steam = steam.Replace('/', '\\');

        var libraries = new List<string> { steam };
        string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        }

        foreach (string library in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps))
                continue;
            foreach (string manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                string text = File.ReadAllText(manifest);
                string name = Field(text, "name");
                string dir = Field(text, "installdir");
                if (name.Length == 0 || dir.Length == 0 || NotGames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase)))
                    continue;
                string folder = Path.Combine(apps, "common", dir);
                string? exe = MainExe(folder, name);
                if (exe != null)
                    yield return Game(name, exe);
            }
        }
    }

    static string Field(string vdfText, string key)
    {
        var m = Regex.Match(vdfText, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    // ---- Epic ------------------------------------------------------------------------------------------------

    static IEnumerable<KnownAppInfo> EpicGames()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir))
            yield break;
        foreach (string item in Directory.EnumerateFiles(dir, "*.item"))
        {
            KnownAppInfo? game = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(item));
                var root = doc.RootElement;
                string name = root.TryGetProperty("DisplayName", out var n) ? n.GetString() ?? "" : "";
                string location = root.TryGetProperty("InstallLocation", out var l) ? l.GetString() ?? "" : "";
                string launch = root.TryGetProperty("LaunchExecutable", out var e) ? e.GetString() ?? "" : "";
                string exe = Path.Combine(location, launch);
                if (name.Length > 0 && launch.Length > 0 && File.Exists(exe))
                    game = Game(name, exe);
            }
            catch { }
            if (game != null)
                yield return game;
        }
    }

    static KnownAppInfo Game(string name, string exe) => new()
    {
        ProcessName = Path.GetFileNameWithoutExtension(exe),
        DisplayName = name,
        ExePath = exe,
        Category = AppCategory.Game
    };

    /// <summary>
    /// A game folder's main program: the .exe named most like the game, else the biggest one near the top
    /// (skipping crash reporters, installers and redistributables).
    /// </summary>
    static string? MainExe(string folder, string gameName)
    {
        if (!Directory.Exists(folder))
            return null;
        var exes = Directory.EnumerateFiles(folder, "*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true })
            .Where(f => !Regex.IsMatch(Path.GetFileName(f), "crash|report|setup|install|redist|vc_|dxsetup|unins|launcher|helper|update|easyanticheat|battleye|dotnet|ue4prereq|ueprereq|cefprocess|webhelper", RegexOptions.IgnoreCase))
            .ToList();
        if (exes.Count == 0)
            return null;

        string compact = Regex.Replace(gameName, "[^A-Za-z0-9]", "");
        var named = exes.FirstOrDefault(f => Regex.Replace(Path.GetFileNameWithoutExtension(f), "[^A-Za-z0-9]", "")
            .Equals(compact, StringComparison.OrdinalIgnoreCase));
        if (named != null)
            return named;
        var shipping = exes.FirstOrDefault(f => f.Contains("-Shipping", StringComparison.OrdinalIgnoreCase));
        if (shipping != null)
            return shipping;
        return exes.OrderByDescending(f => new FileInfo(f).Length).First();
    }

    // ---- Windows' installed programs -------------------------------------------------------------------------

    static IEnumerable<KnownAppInfo> RegistryApps()
    {
        var roots = new[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, path) in roots)
        {
            using var key = hive.OpenSubKey(path);
            if (key == null)
                continue;
            foreach (string sub in key.GetSubKeyNames())
            {
                KnownAppInfo? app = null;
                try
                {
                    using var entry = key.OpenSubKey(sub);
                    string name = entry?.GetValue("DisplayName") as string ?? "";
                    string icon = (entry?.GetValue("DisplayIcon") as string ?? "").Split(',')[0].Trim('"', ' ');
                    if (name.Length == 0 || !icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(icon))
                        continue;
                    string process = Path.GetFileNameWithoutExtension(icon);
                    // Discord and similar install an Update.exe launcher: the app itself sits next to it
                    if (process.Equals("Update", StringComparison.OrdinalIgnoreCase) || process.Equals("Squirrel", StringComparison.OrdinalIgnoreCase))
                    {
                        string guess = Path.Combine(Path.GetDirectoryName(icon) ?? "", name.Replace(" ", "") + ".exe");
                        if (!File.Exists(guess))
                            continue;
                        icon = guess;
                        process = Path.GetFileNameWithoutExtension(guess);
                    }
                    var category = AppCatalog.Categorize(process, icon);
                    if (category is AppCategory.Voice or AppCategory.Music or AppCategory.Browser)
                        app = new KnownAppInfo { ProcessName = process, DisplayName = name, ExePath = icon, Category = category };
                }
                catch { }
                if (app != null)
                    yield return app;
            }
        }
    }
}
