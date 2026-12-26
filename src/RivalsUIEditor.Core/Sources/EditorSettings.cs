using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RivalsUIEditor.Core.Sources;

public sealed class EditorSettings
{
    public const string DefaultAesKey = "0x0C263D8C22DCB085894899C3A3796383E9BF9DE0CBFB08C9BF2DEF2E84F29D74";

    public string GamePaksPath { get; set; } = string.Empty;
    public string UsmapPath { get; set; } = string.Empty;
    public bool AutoFetchRemoteUsmap { get; set; } = true;
    public string ThemeAccent { get; set; } = "Sky";
    public string ThemeCustomAccentHex { get; set; } = string.Empty;
    public string ThemeTone { get; set; } = "Blue";
    public bool WidgetPreviewEnabled { get; set; } = false;
    public string WidgetLevel { get; set; } = "68";
    public string WidgetPlayerName { get; set; } = "Player";
    public bool WidgetIsSelf { get; set; } = true;
    public string WidgetTitle { get; set; } = "RIVALS' DAY 2026";
    public int WidgetTitleQuality { get; set; } = 1; // 0=Normal, 1=Purple, 2=Orange
    public string WidgetFrameId { get; set; } = string.Empty;
    public string LastExportDirectory { get; set; } = string.Empty;
    public System.Collections.Generic.List<string> FavoriteAssetIds { get; set; } = new();
    public System.Collections.Generic.List<string> RecentAssetIds { get; set; } = new();

    // Settable so tests don't write to the user's own settings.
    internal static string SettingsFilePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RivalsUIEditor", "settings.json");

    /// <summary>Moves everything left in the pre-rename RivalsSPEditor folders into the RivalsUIEditor ones.</summary>
    private static void MigrateLegacyFolders()
    {
        try
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            MergeLegacyFolder(Path.Combine(roaming, "RivalsSPEditor"), Path.Combine(roaming, "RivalsUIEditor"));

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            MergeLegacyFolder(Path.Combine(local, "RivalsSPEditor"), Path.Combine(local, "RivalsUIEditor"));
        }
        catch
        {
            // Locked or inaccessible files stay where they are; the next launch retries
        }
    }

    /// <summary>
    /// Moves files missing from <paramref name="newDir"/>, then removes <paramref name="legacyDir"/>.
    /// Files already in newDir win; a superseded settings.json is kept as settings.legacy.json.
    /// </summary>
    public static void MergeLegacyFolder(string legacyDir, string newDir)
    {
        if (!Directory.Exists(legacyDir)) return;

        foreach (string src in Directory.GetFiles(legacyDir, "*", SearchOption.AllDirectories))
        {
            string dst = Path.Combine(newDir, Path.GetRelativePath(legacyDir, src));
            if (File.Exists(dst) && Path.GetFileName(src) == "settings.json")
                dst = Path.Combine(Path.GetDirectoryName(dst)!, "settings.legacy.json");
            if (File.Exists(dst)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Move(src, dst);
        }
        Directory.Delete(legacyDir, recursive: true);
    }

    public static EditorSettings LoadOrAutoDetect()
    {
        MigrateLegacyFolders();

        EditorSettings settings;
        try
        {
            string path = SettingsFilePath;
            if (File.Exists(path))
            {
                settings = JsonSerializer.Deserialize<EditorSettings>(File.ReadAllText(path)) ?? new EditorSettings();
            }
            else
            {
                settings = new EditorSettings();
            }
        }
        catch
        {
            settings = new EditorSettings();
        }

        // A .usmap picked from the old folder moved along with it
        string movedUsmap = settings.UsmapPath.Replace(@"\RivalsSPEditor\", @"\RivalsUIEditor\", StringComparison.OrdinalIgnoreCase);
        if (movedUsmap != settings.UsmapPath && !File.Exists(settings.UsmapPath) && File.Exists(movedUsmap))
        {
            settings.UsmapPath = movedUsmap;
            settings.Save();
        }

        AutoFillMissingDefaults(settings);
        return settings;
    }

    public void Save()
    {
        try
        {
            SaveTo(SettingsFilePath);
        }
        catch
        {
            // Ignore settings write failures
        }
    }

    /// <summary>Writes beside the target and swaps, so a crash mid-write never leaves a cut-off file.</summary>
    internal void SaveTo(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
        {
            JsonSerializer.Serialize(fs, this, new JsonSerializerOptions { WriteIndented = true });
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static void AutoFillMissingDefaults(EditorSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.GamePaksPath) || !Directory.Exists(s.GamePaksPath))
        {
            if (TryDetectGamePaksDirectory(out string detectedPaks, out _))
                s.GamePaksPath = detectedPaks;
        }

        if (string.IsNullOrWhiteSpace(s.UsmapPath) || !File.Exists(s.UsmapPath))
        {
            s.UsmapPath = FindLatestUsmap() ?? s.UsmapPath;
        }
    }

    /// <summary>
    /// Automatically detects the Marvel Rivals Paks directory across Steam (registry or home folder + libraryfolders.vdf),
    /// Epic Games Launcher manifests, and common install folders on all fixed drives.
    /// </summary>
    public static bool TryDetectGamePaksDirectory(out string paksPath, out string source)
    {
        // 1. Steam Uninstall registry key for Marvel Rivals (AppID 2767030)
        if (OperatingSystem.IsWindows())
        {
            string? steamAppInstall = ReadWindowsRegistryString(
                HKEY_LOCAL_MACHINE,
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 2767030",
                "InstallLocation");
            if (TryResolvePaksFromInstallRoot(steamAppInstall, out paksPath))
            {
                source = "Steam";
                return true;
            }
        }

        // 2. Steam libraryfolders.vdf (all Steam libraries)
        foreach (string steamRoot in GetSteamRoots())
        {
            if (TryResolvePaksFromInstallRoot(Path.Combine(steamRoot, "steamapps", "common", "MarvelRivals"), out paksPath))
            {
                source = "Steam";
                return true;
            }

            foreach (string libRoot in ParseSteamLibraryFolders(steamRoot))
            {
                if (TryResolvePaksFromInstallRoot(Path.Combine(libRoot, "steamapps", "common", "MarvelRivals"), out paksPath))
                {
                    source = "Steam Library";
                    return true;
                }
            }
        }

        // 3. Epic Games Launcher manifests
        if (TryDetectEpicGamesPaks(out paksPath))
        {
            source = "Epic Games";
            return true;
        }

        // 4. Common install paths across all ready fixed drives
        string[] relativeCandidates =
        {
            @"SteamLibrary\steamapps\common\MarvelRivals",
            @"Games\SteamLibrary\steamapps\common\MarvelRivals",
            @"Program Files (x86)\Steam\steamapps\common\MarvelRivals",
            @"Program Files\Steam\steamapps\common\MarvelRivals",
            @"Steam\steamapps\common\MarvelRivals",
            @"Program Files\Epic Games\MarvelRivals",
            @"Epic Games\MarvelRivals",
            @"Games\Epic Games\MarvelRivals",
            // shortcut: only Loading Bay's default folder, read its config if users pick custom ones
            @"Loading Bay Games\Marvel Rivals",
            @"Games\MarvelRivals",
            @"MarvelRivals"
        };

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                string root = drive.RootDirectory.FullName;
                foreach (string rel in relativeCandidates)
                {
                    if (TryResolvePaksFromInstallRoot(Path.Combine(root, rel), out paksPath))
                    {
                        source = $"Drive {drive.Name.TrimEnd('\\')}";
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore drive enumeration errors
        }

        paksPath = string.Empty;
        source = string.Empty;
        return false;
    }

    private static bool TryResolvePaksFromInstallRoot(string? installRoot, out string paksPath)
    {
        paksPath = string.Empty;
        if (string.IsNullOrWhiteSpace(installRoot)) return false;

        string trimmed = installRoot.Trim().Trim('"');
        string[] candidates =
        {
            trimmed,
            Path.Combine(trimmed, "MarvelGame", "Marvel", "Content", "Paks"),
            Path.Combine(trimmed, "Marvel", "Content", "Paks"),
            Path.Combine(trimmed, "Content", "Paks")
        };

        foreach (string dir in candidates)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                if (File.Exists(Path.Combine(dir, "global.utoc")) ||
                    Directory.EnumerateFiles(dir, "*.utoc", SearchOption.TopDirectoryOnly).Any())
                {
                    paksPath = Path.GetFullPath(dir);
                    return true;
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }

        return false;
    }

    private static IEnumerable<string> GetSteamRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string norm = path.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
            if (Directory.Exists(norm)) seen.Add(norm);
        }

        if (OperatingSystem.IsWindows())
        {
            TryAdd(ReadWindowsRegistryString(HKEY_CURRENT_USER, @"Software\Valve\Steam", "SteamPath"));
            TryAdd(ReadWindowsRegistryString(HKEY_LOCAL_MACHINE, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"));
            TryAdd(ReadWindowsRegistryString(HKEY_LOCAL_MACHINE, @"SOFTWARE\Valve\Steam", "InstallPath"));
        }

        TryAdd(@"C:\Program Files (x86)\Steam");
        TryAdd(@"C:\Program Files\Steam");

        if (OperatingSystem.IsLinux())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            TryAdd(Path.Combine(home, ".steam/steam"));
            TryAdd(Path.Combine(home, ".local/share/Steam"));
            TryAdd(Path.Combine(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam")); // Flatpak
            TryAdd(Path.Combine(home, "snap/steam/common/.local/share/Steam"));
        }
        return seen;
    }

    private static readonly Regex SteamLibraryPathRegex = new(
        "\"path\"\\s+\"(?<path>[^\"]+)\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static IEnumerable<string> ParseSteamLibraryFolders(string steamRoot)
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] vdfPaths =
        {
            Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
            Path.Combine(steamRoot, "config", "libraryfolders.vdf")
        };

        foreach (string vdf in vdfPaths)
        {
            if (!File.Exists(vdf)) continue;
            try
            {
                string content = File.ReadAllText(vdf);
                foreach (Match m in SteamLibraryPathRegex.Matches(content))
                {
                    string raw = m.Groups["path"].Value.Replace(@"\\", @"\");
                    if (!string.IsNullOrWhiteSpace(raw) && Directory.Exists(raw))
                        results.Add(raw);
                }
            }
            catch
            {
                // Ignore malformed or locked VDF files
            }
        }

        return results;
    }

    private static bool TryDetectEpicGamesPaks(out string paksPath)
    {
        paksPath = string.Empty;
        try
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string manifestsDir = Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
            if (!Directory.Exists(manifestsDir)) return false;

            foreach (string itemFile in Directory.EnumerateFiles(manifestsDir, "*.item", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(itemFile));
                    var root = doc.RootElement;
                    string displayName = root.TryGetProperty("DisplayName", out var dn) ? dn.GetString() ?? string.Empty : string.Empty;
                    string installLoc = root.TryGetProperty("InstallLocation", out var il) ? il.GetString() ?? string.Empty : string.Empty;

                    if (displayName.Contains("Marvel Rivals", StringComparison.OrdinalIgnoreCase) ||
                        installLoc.Contains("MarvelRivals", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryResolvePaksFromInstallRoot(installLoc, out paksPath))
                            return true;
                    }
                }
                catch
                {
                    // Skip unreadable manifest
                }
            }
        }
        catch
        {
            // Ignore Epic manifest lookup errors
        }

        return false;
    }

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private static readonly IntPtr HKEY_LOCAL_MACHINE = new(unchecked((int)0x80000002));
    private const uint RRF_RT_REG_SZ = 0x00000002;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValueW(
        IntPtr hkey,
        string lpSubKey,
        string lpValue,
        uint dwFlags,
        out uint pdwType,
        char[]? pvData,
        ref uint pcbData);

    private static string? ReadWindowsRegistryString(IntPtr rootKey, string subKey, string valueName)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            uint size = 0;
            int status = RegGetValueW(rootKey, subKey, valueName, RRF_RT_REG_SZ, out _, null, ref size);
            if (status != 0 || size == 0) return null;

            var buf = new char[size / sizeof(char)];
            status = RegGetValueW(rootKey, subKey, valueName, RRF_RT_REG_SZ, out _, buf, ref size);
            if (status != 0) return null;

            int len = Array.IndexOf(buf, '\0');
            return len >= 0 ? new string(buf, 0, len) : new string(buf);
        }
        catch
        {
            return null;
        }
    }

    public static string? FindLatestUsmap()
    {
        try
        {
            var candidates = new System.Collections.Generic.List<string>();

            if (Directory.Exists(UsmapRemoteFetcher.CacheDirectory))
            {
                candidates.AddRange(Directory.GetFiles(UsmapRemoteFetcher.CacheDirectory, "*.usmap", SearchOption.TopDirectoryOnly));
            }

            if (Directory.Exists(@"C:\Dumper-7"))
            {
                candidates.AddRange(Directory.GetFiles(@"C:\Dumper-7", "*.usmap", SearchOption.AllDirectories));
            }

            if (candidates.Count > 0)
            {
                return candidates
                    .OrderByDescending(f => f, System.Collections.Generic.Comparer<string>.Create(UsmapRemoteFetcher.CompareUsmapFileNames))
                    .ThenByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            }
        }
        catch
        {
            // Ignore filesystem scan errors
        }
        return null;
    }

    /// <summary>
    /// Ensures oo2core_9_win64.dll is available beside the app or in %LocalAppData%\UAssetTool
    /// before mounting Oodle-compressed IoStore containers.
    /// </summary>
    public static void EnsureOodleAvailable(string? gamePaksPath = null)
    {
        if (!OperatingSystem.IsWindows()) return; // the game only has the Windows library; UAssetTool downloads the Linux one
        const string dllName = "oo2core_9_win64.dll";
        string targetPath = Path.Combine(AppContext.BaseDirectory, dllName);
        if (File.Exists(targetPath)) return;

        string localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UAssetTool", dllName);
        if (File.Exists(localAppData)) return;

        if (string.IsNullOrWhiteSpace(gamePaksPath)) return;
        string candidate = Path.GetFullPath(Path.Combine(gamePaksPath, "..", "..", "Binaries", "Win64", dllName));
        if (!File.Exists(candidate)) return;
        try
        {
            File.Copy(candidate, targetPath, overwrite: false);
        }
        catch
        {
            // Fallback to UAssetTool's built-in loader/downloader
        }
    }
}
