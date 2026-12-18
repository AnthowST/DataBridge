using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DataBridge.Core.Detection;

/// <summary>
/// One application pinned to the taskbar (2.3). Windows keeps the pins in two parallel registry blobs
/// (HKCU\...\Explorer\Taskband: Favorites and FavoritesResolve, one entry each per pin, in the same order) and, for the
/// desktop applications, a shortcut in %APPDATA%\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar.
/// </summary>
public sealed record TaskbarPin(int Index, string Name, bool IsStoreApp, string? ShortcutPath, byte[] Favorite, byte[] Resolve);

/// <summary>Taskbar pins of the session. <see cref="Supported"/> is false when the blobs cannot be read safely.</summary>
public sealed record TaskbarPinsInfo(IReadOnlyList<TaskbarPin> Pins, bool Supported, string Message)
{
    public static TaskbarPinsInfo Empty(string message) => new([], false, message);
}

/// <summary>Start menu pins of Windows 11 (start2.bin / start.bin): one opaque file, saved and restored as a whole.</summary>
public sealed record StartMenuInfo(string Folder, string? File, long Size)
{
    public bool Exists => File != null;
}

/// <summary>File written in the backup (Windows\BarreDesTaches\taskbar-pins.json): the selected pins, blobs in base64.</summary>
public sealed class TaskbarPinsFile
{
    public int Version { get; set; } = 1;
    public string WindowsBuild { get; set; } = "";
    public List<TaskbarPinsFileEntry> Pins { get; set; } = [];
}

public sealed class TaskbarPinsFileEntry
{
    public string Name { get; set; } = "";
    public bool StoreApp { get; set; }
    /// <summary>File name of the shortcut copied next to the JSON (desktop applications only).</summary>
    public string? Shortcut { get; set; }
    public string Favorite { get; set; } = "";
    public string Resolve { get; set; } = "";
}

public sealed record ShellPinsBackupResult(IReadOnlyList<string> SavedPins, string? TaskbarFile, string? StartMenuFile, string? Error)
{
    public bool Ok => Error is null;
}

public sealed record ShellPinsRestoreResult(IReadOnlyList<string> RestoredPins, bool StartMenuRestored, bool ExplorerRestarted, string Message, string? Error)
{
    public bool Ok => Error is null;
}

public static class ShellPinsService
{
    public const string TaskbarRelative = @"Windows\BarreDesTaches";
    public const string TaskbarFileName = "taskbar-pins.json";
    public const string StartMenuRelative = @"Windows\MenuDemarrer";
    public const string TaskbandKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband";
    /// <summary>Key used instead of the real one by tests (never read by Explorer).</summary>
    public const string TestTaskbandKeyPath = @"Software\DataBridge.Tests\Taskband";
    private const string StartMenuPackage = @"Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState";
    private static readonly string[] StartMenuFiles = ["start2.bin", "start.bin"];

    public static string ShortcutFolder(string roamingAppData) =>
        Path.Combine(roamingAppData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    public static string StartMenuFolder(string localAppData) => Path.Combine(localAppData, StartMenuPackage);

    public static string WindowsBuild()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return key?.GetValue("CurrentBuild") as string ?? "";
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ detection

    public static TaskbarPinsInfo DetectTaskbar(string roamingAppData)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(TaskbandKeyPath);
            if (key?.GetValue("Favorites") is not byte[] favorites || key.GetValue("FavoritesResolve") is not byte[] resolve)
                return TaskbarPinsInfo.Empty("Aucune application épinglée à la barre des tâches.");
            var folder = ShortcutFolder(roamingAppData);
            var shortcuts = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.lnk") : [];
            return Parse(favorites, resolve, shortcuts);
        }
        catch (Exception ex)
        {
            return TaskbarPinsInfo.Empty("Barre des tâches illisible : " + ex.Message);
        }
    }

    public static StartMenuInfo DetectStartMenu(string localAppData)
    {
        var folder = StartMenuFolder(localAppData);
        foreach (var name in StartMenuFiles)
        {
            var path = Path.Combine(folder, name);
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 0) return new StartMenuInfo(folder, path, fi.Length);
            }
            catch
            {
                // unreadable: treated as absent
            }
        }
        return new StartMenuInfo(folder, null, 0);
    }

    /// <summary>
    /// Splits the two blobs into one entry per pin. Favorites: [0x00][UInt32 length][data]… terminated by 0xFF.
    /// FavoritesResolve: [UInt32 length][data]…. Both must hold the same number of entries, otherwise nothing is offered.
    /// </summary>
    public static TaskbarPinsInfo Parse(byte[] favorites, byte[] resolve, IReadOnlyList<string> shortcuts)
    {
        var fav = SplitFavorites(favorites);
        var res = SplitResolve(resolve);
        if (fav is null || res is null || fav.Count != res.Count)
            return TaskbarPinsInfo.Empty("Format de la barre des tâches non reconnu sur ce PC : elle ne peut pas être sauvegardée.");
        var pins = new List<TaskbarPin>();
        for (var i = 0; i < fav.Count; i++)
        {
            var text = Encoding.Unicode.GetString(fav[i]) + " " + Encoding.Unicode.GetString(res[i]);
            var shortcut = shortcuts.Where(s => text.Contains(Path.GetFileName(s), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => Path.GetFileName(s).Length).FirstOrDefault();
            var aumid = Regex.Match(text, @"[A-Za-z0-9\.\-]+_[a-z0-9]{13}![A-Za-z0-9\.\-]+", RegexOptions.IgnoreCase);
            var isStore = shortcut is null && aumid.Success;
            var name = shortcut != null ? Path.GetFileNameWithoutExtension(shortcut)
                : isStore ? StoreAppName(Encoding.Unicode.GetString(fav[i]), aumid.Value)
                : Regex.Match(text, @"([A-Za-zÀ-ÿ0-9][A-Za-zÀ-ÿ0-9 \(\)\.\-]{1,60})\.lnk") is { Success: true } m ? m.Groups[1].Value.Trim()
                : $"Application {i + 1}";
            pins.Add(new TaskbarPin(i, name, isStore, shortcut, fav[i], res[i]));
        }
        return new TaskbarPinsInfo(pins, true, pins.Count == 0 ? "Aucune application épinglée à la barre des tâches." : "");
    }

    /// <summary>
    /// Display name of a Store application: Windows stores it as a string just before the "UserPinned" marker
    /// (« Microsoft Teams », « Bloc-notes »). Without it, the last part of the package name (« 3CX »).
    /// </summary>
    private static string StoreAppName(string favoriteText, string aumid)
    {
        var marker = favoriteText.IndexOf("UserPinned", StringComparison.Ordinal);
        if (marker > 0)
        {
            // Strings of the blob are separated by NUL characters: the name is the last readable one before the marker.
            var before = favoriteText[..marker].Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .LastOrDefault(s => s.Length >= 3 && Regex.IsMatch(s, @"^[A-Za-zÀ-ÿ0-9][A-Za-zÀ-ÿ0-9 \-'\.]{2,60}$")
                                    && !s.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !aumid.Contains(s, StringComparison.OrdinalIgnoreCase));
            if (before != null) return before;
        }
        var package = aumid.Split('_')[0];
        var last = package.Split('.')[^1];
        return last.Length > 0 ? last : package;
    }

    public static List<byte[]>? SplitFavorites(byte[] b)
    {
        var list = new List<byte[]>();
        var i = 0;
        while (i < b.Length)
        {
            if (b[i] == 0xFF) return i == b.Length - 1 ? list : null;
            if (b[i] != 0x00 || i + 5 > b.Length) return null;
            var len = BitConverter.ToUInt32(b, i + 1);
            if (len > b.Length - i - 5) return null;
            list.Add(b.AsSpan(i + 5, (int)len).ToArray());
            i += 5 + (int)len;
        }
        return null; // no terminator
    }

    public static List<byte[]>? SplitResolve(byte[] b)
    {
        var list = new List<byte[]>();
        var i = 0;
        while (i < b.Length)
        {
            if (i + 4 > b.Length) return null;
            var len = BitConverter.ToUInt32(b, i);
            if (len > b.Length - i - 4) return null;
            list.Add(b.AsSpan(i + 4, (int)len).ToArray());
            i += 4 + (int)len;
        }
        return list;
    }

    public static byte[] JoinFavorites(IEnumerable<byte[]> entries)
    {
        using var ms = new MemoryStream();
        foreach (var e in entries)
        {
            ms.WriteByte(0x00);
            ms.Write(BitConverter.GetBytes((uint)e.Length));
            ms.Write(e);
        }
        ms.WriteByte(0xFF);
        return ms.ToArray();
    }

    public static byte[] JoinResolve(IEnumerable<byte[]> entries)
    {
        using var ms = new MemoryStream();
        foreach (var e in entries)
        {
            ms.Write(BitConverter.GetBytes((uint)e.Length));
            ms.Write(e);
        }
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ backup (read-only for the PC)

    public static ShellPinsBackupResult Backup(IReadOnlyList<TaskbarPin> pins, StartMenuInfo? startMenu, string backupRoot)
    {
        string? taskbarFile = null, startFile = null;
        try
        {
            if (pins.Count > 0)
            {
                var folder = Path.Combine(backupRoot, TaskbarRelative);
                Directory.CreateDirectory(folder);
                var file = new TaskbarPinsFile { WindowsBuild = WindowsBuild() };
                foreach (var p in pins)
                {
                    string? shortcut = null;
                    if (p.ShortcutPath != null && File.Exists(p.ShortcutPath))
                    {
                        shortcut = Path.GetFileName(p.ShortcutPath);
                        File.Copy(p.ShortcutPath, Path.Combine(folder, shortcut), overwrite: true);
                    }
                    file.Pins.Add(new TaskbarPinsFileEntry
                    {
                        Name = p.Name, StoreApp = p.IsStoreApp, Shortcut = shortcut,
                        Favorite = Convert.ToBase64String(p.Favorite), Resolve = Convert.ToBase64String(p.Resolve),
                    });
                }
                taskbarFile = Path.Combine(folder, TaskbarFileName);
                File.WriteAllText(taskbarFile, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
            }
            if (startMenu?.File is { } start)
            {
                var folder = Path.Combine(backupRoot, StartMenuRelative);
                Directory.CreateDirectory(folder);
                startFile = Path.Combine(folder, Path.GetFileName(start));
                File.Copy(start, startFile, overwrite: true);
            }
            return new ShellPinsBackupResult(pins.Select(p => p.Name).ToList(), taskbarFile, startFile, null);
        }
        catch (Exception ex)
        {
            return new ShellPinsBackupResult(pins.Select(p => p.Name).ToList(), taskbarFile, startFile, ex.Message);
        }
    }

    public static TaskbarPinsFile? ReadFile(string path)
    {
        try
        {
            var f = JsonSerializer.Deserialize<TaskbarPinsFile>(File.ReadAllText(path));
            if (f is null || f.Pins.Any(p => p.Shortcut is { } s && (s.Contains('\\') || s.Contains('/') || s.Contains("..") || !s.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))))
                return null; // a shortcut name must stay a plain file name of the backup folder
            foreach (var p in f.Pins)
            {
                Convert.FromBase64String(p.Favorite);
                Convert.FromBase64String(p.Resolve);
            }
            return f;
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ restore (session rights)

    /// <summary>
    /// Replaces the taskbar pins with the selected ones (registry + shortcuts) and / or the Start menu with the saved file,
    /// then restarts Explorer once. The current pins and Start menu file are first copied to <paramref name="safetyFolder"/>.
    /// </summary>
    public static ShellPinsRestoreResult Restore(string? taskbarFolder, IReadOnlyList<TaskbarPinsFileEntry> pins, string? startMenuFile,
        string roamingAppData, string localAppData, string safetyFolder, bool restartExplorer = true, string taskbandKey = TaskbandKeyPath)
    {
        var restored = new List<string>();
        var startDone = false;
        try
        {
            Directory.CreateDirectory(safetyFolder);
            if (pins.Count > 0 && taskbarFolder != null)
            {
                using (var key = Registry.CurrentUser.CreateSubKey(taskbandKey))
                {
                    foreach (var name in new[] { "Favorites", "FavoritesResolve" })
                        if (key.GetValue(name) is byte[] old) File.WriteAllBytes(Path.Combine(safetyFolder, "Taskband-" + name + ".bin"), old);

                    var shortcutFolder = ShortcutFolder(roamingAppData);
                    Directory.CreateDirectory(shortcutFolder);
                    foreach (var p in pins.Where(p => p.Shortcut != null))
                    {
                        var source = Path.Combine(taskbarFolder, p.Shortcut!);
                        if (File.Exists(source)) File.Copy(source, Path.Combine(shortcutFolder, p.Shortcut!), overwrite: true);
                    }
                    key.SetValue("Favorites", JoinFavorites(pins.Select(p => Convert.FromBase64String(p.Favorite))), RegistryValueKind.Binary);
                    key.SetValue("FavoritesResolve", JoinResolve(pins.Select(p => Convert.FromBase64String(p.Resolve))), RegistryValueKind.Binary);
                }
                restored.AddRange(pins.Select(p => p.Name));
            }

            if (startMenuFile != null && File.Exists(startMenuFile))
            {
                var folder = StartMenuFolder(localAppData);
                Directory.CreateDirectory(folder);
                var target = Path.Combine(folder, Path.GetFileName(startMenuFile));
                if (File.Exists(target)) File.Copy(target, Path.Combine(safetyFolder, Path.GetFileName(target)), overwrite: true);
                if (restartExplorer) StopProcesses("StartMenuExperienceHost");
                File.Copy(startMenuFile, target, overwrite: true);
                startDone = true;
            }

            var restarted = restartExplorer && (restored.Count > 0 || startDone) && RestartExplorer();
            var parts = new List<string>();
            if (restored.Count > 0) parts.Add(Format.Plural(restored.Count, "application épinglée", "applications épinglées") + " à la barre des tâches");
            if (startDone) parts.Add("menu Démarrer restauré");
            var message = string.Join(", ", parts) + (restarted ? " (Explorateur relancé)." : restartExplorer ? " : redémarrez la session pour voir le résultat." : ".");
            return new ShellPinsRestoreResult(restored, startDone, restarted, message, null);
        }
        catch (Exception ex)
        {
            return new ShellPinsRestoreResult(restored, startDone, false, "Barre des tâches / menu Démarrer non restaurés.", ex.Message);
        }
    }

    private static void StopProcesses(string name)
    {
        var session = Process.GetCurrentProcess().SessionId;
        foreach (var p in Process.GetProcessesByName(name).Where(p => p.SessionId == session))
        {
            try { p.Kill(); p.WaitForExit(5000); }
            catch { /* already gone */ }
            finally { p.Dispose(); }
        }
    }

    /// <summary>Restarts Explorer of this session (Windows restarts it by itself; started again if it did not).</summary>
    private static bool RestartExplorer()
    {
        try
        {
            StopProcesses("explorer");
            for (var i = 0; i < 20; i++)
            {
                Thread.Sleep(250);
                if (Process.GetProcessesByName("explorer").Any(p => p.SessionId == Process.GetCurrentProcess().SessionId)) return true;
            }
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
