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
    static Dictionary<string, string>? _exeNames;                  // a program's full path → its installed name
    static List<(string Folder, string Name)>? _folderNames;       // an install folder → the name it was installed as
    static Dictionary<string, string>? _exeByProcess;              // every program in a game's folder, by process name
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
            BuildNameIndex(list);
            return _cache;
        }
    }

    // ---- Installed names ------------------------------------------------------------------------------------

    /// <summary>
    /// The name an app was installed as, from its program's path: the Steam or Epic name, or the name in Windows'
    /// installed programs. <paramref name="exact"/> is true when this exact program was installed under that name,
    /// false when only its folder was (a helper or second program of that app).
    /// </summary>
    public static string? InstalledName(string? exePath, out bool exact)
    {
        exact = false;
        if (string.IsNullOrWhiteSpace(exePath))
            return null;
        All();
        string path = Path.GetFullPath(exePath);
        lock (Lock)
        {
            if (_exeNames!.TryGetValue(path, out var name))
            {
                exact = true;
                return name;
            }
            // The deepest install folder that holds it
            return _folderNames!
                .Where(f => path.StartsWith(f.Folder, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Folder.Length)
                .Select(f => f.Name)
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// The program for a process name, found in the installed games' folders ("EM-Win64-Shipping" in Duet Night
    /// Abyss's), for apps Leyline knows only by the process name a channel saved.
    /// </summary>
    public static string? FindExe(string processName)
    {
        All();
        string name = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        lock (Lock)
            return _exeByProcess!.TryGetValue(name, out var exe) ? exe : null;
    }

    static void BuildNameIndex(List<KnownAppInfo> apps)
    {
        var exes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<(string, string)>();
        void Folder(string? folder, string name)
        {
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(name))
                return;
            try
            {
                folder = Path.GetFullPath(folder.Trim('"', ' ')).TrimEnd('\\') + "\\";
            }
            catch { return; }
            if (!IsGenericFolder(folder))
                folders.Add((folder, name.Trim()));
        }

        foreach (var app in apps.Where(a => !string.IsNullOrEmpty(a.ExePath)))
        {
            try { exes.TryAdd(Path.GetFullPath(app.ExePath), app.DisplayName); } catch { }
            if (app.Category == AppCategory.Game)
                Folder(GameFolder(app.ExePath), app.DisplayName);
        }
        try
        {
            foreach (var (name, icon, location) in UninstallEntries())
            {
                if (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !IsLauncherExe(icon))
                {
                    try { exes.TryAdd(Path.GetFullPath(icon), name); } catch { }
                }
                Folder(location.Length > 0 ? location
                    : icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !IsLauncherExe(icon) ? Path.GetDirectoryName(icon) : null, name);
            }
        }
        catch { }
        _exeNames = exes;
        _folderNames = folders;

        // Every program in the games' folders, so a game's own process is found even when it isn't the one
        // Leyline picked as its main program
        var byProcess = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in apps.Where(a => a.Category == AppCategory.Game && !string.IsNullOrEmpty(a.ExePath))
                     .Select(a => GameFolder(a.ExePath)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (string exe in Directory.EnumerateFiles(folder, "*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true }))
                    byProcess.TryAdd(Path.GetFileNameWithoutExtension(exe), exe);
            }
            catch { }
        }
        _exeByProcess = byProcess;
    }

    /// <summary>A game's own folder: the one right under steamapps\common (or the folder of its program).</summary>
    static string? GameFolder(string exe)
    {
        var m = Regex.Match(exe, @"^(.*?\\steamapps\\common\\[^\\]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : Path.GetDirectoryName(exe);
    }

    static bool IsLauncherExe(string exe) =>
        Regex.IsMatch(Path.GetFileName(exe), "^(update|squirrel|unins\\d*|uninstall|setup|launcher)\\.exe$", RegexOptions.IgnoreCase);

    /// <summary>Folders that hold many apps (Program Files, a drive, a Steam library): never one app's name.</summary>
    static bool IsGenericFolder(string folder)
    {
        string f = folder.TrimEnd('\\');
        if (f.Length <= 3)
            return true;
        string[] generic =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        ];
        return generic.Any(g => g.Length > 0 && f.Equals(g.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) ||
               Regex.IsMatch(f, @"\\(steamapps|steamapps\\common|games|program files[^\\]*)$", RegexOptions.IgnoreCase);
    }

    /// <summary>Every entry in Windows' installed programs: its name, icon program and install folder.</summary>
    static IEnumerable<(string Name, string Icon, string Location)> UninstallEntries()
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
                (string, string, string)? entry = null;
                try
                {
                    using var item = key.OpenSubKey(sub);
                    string name = item?.GetValue("DisplayName") as string ?? "";
                    // Updates and components hide under their parent's name
                    bool hidden = item?.GetValue("SystemComponent") is int sc && sc == 1 || item?.GetValue("ParentKeyName") != null;
                    if (name.Length > 0 && !hidden)
                        entry = (name, (item?.GetValue("DisplayIcon") as string ?? "").Split(',')[0].Trim('"', ' '),
                            (item?.GetValue("InstallLocation") as string ?? "").Trim('"', ' '));
                }
                catch { }
                if (entry is { } e)
                    yield return e;
            }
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
