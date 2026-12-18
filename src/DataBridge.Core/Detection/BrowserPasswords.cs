using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace DataBridge.Core.Detection;

/// <summary>
/// Browser password export / import (2.4). DataBridge never reads or decrypts the stored passwords: the browser itself
/// exports them to a CSV after the user confirms with Windows (Windows Hello or the session password). DataBridge only
/// opens the browser's own password page, picks up the CSV the user saved, and copies it into the backup. Firefox needs
/// nothing here: its passwords travel with the profile folder (logins.json + key4.db), already copied by the browser step.
/// </summary>
public sealed record PasswordBrowser(BrowserKind Kind, string DisplayName, bool Installed, string ManagerUrl)
{
    public bool CanExport => Installed && Kind is BrowserKind.Chrome or BrowserKind.Edge;
}

/// <summary>A CSV of passwords captured for one browser, staged in a temporary folder owned by DataBridge.</summary>
public sealed record PasswordCapture(BrowserKind Kind, string StagedPath, int Count, string? OriginalPath);

/// <summary>Taskbar-style result of copying the captured CSVs into the backup (Passwords\&lt;browser&gt;.csv).</summary>
public sealed record PasswordsBackupResult(IReadOnlyList<(BrowserKind Kind, string File, int Count)> Saved, string? Error)
{
    public bool Ok => Error is null;
}

/// <summary>One browser's password CSV to put back (2.4): copied out of the backup, then its import page opened.</summary>
public sealed record PasswordRestoreItem(BrowserKind Kind, string SourceCsv, int Count);

public sealed record PasswordRestoreResult(BrowserKind Kind, bool Prepared, bool Launched, string? TempPath, string Message)
{
    public bool Ok => Prepared;
}

public static class BrowserPasswordService
{
    public const string BackupRelative = "Passwords";

    public static string ManagerUrl(BrowserKind kind) => kind switch
    {
        BrowserKind.Chrome => "chrome://password-manager/passwords",
        BrowserKind.Edge => "edge://settings/passwords",
        _ => "",
    };

    /// <summary>Page where the browser imports a CSV back (the user clicks « Importer » and picks the file).</summary>
    public static string ImportUrl(BrowserKind kind) => kind switch
    {
        BrowserKind.Chrome => "chrome://password-manager/settings",
        BrowserKind.Edge => "edge://settings/passwords",
        _ => "",
    };

    public static string FileName(BrowserKind kind) => kind switch
    {
        BrowserKind.Chrome => "chrome-passwords.csv",
        BrowserKind.Edge => "edge-passwords.csv",
        _ => kind.ToString().ToLowerInvariant() + "-passwords.csv",
    };

    /// <summary>Chrome and Edge, marked installed when their executable is found. Firefox is never listed here.</summary>
    public static IReadOnlyList<PasswordBrowser> Detect()
    {
        var list = new List<PasswordBrowser>();
        foreach (var kind in new[] { BrowserKind.Chrome, BrowserKind.Edge })
            list.Add(new PasswordBrowser(kind, BrowserProcessService.DisplayName(kind), Executable(kind) != null, ManagerUrl(kind)));
        return list;
    }

    /// <summary>Opens the browser's own password page so the user can export. Never automated past this point.</summary>
    public static bool LaunchExport(BrowserKind kind) => LaunchAt(kind, ManagerUrl(kind));

    /// <summary>Opens the browser's import page; the user picks <paramref name="csvPath"/> themselves.</summary>
    public static bool LaunchImport(BrowserKind kind, string csvPath)
    {
        try
        {
            if (File.Exists(csvPath)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{csvPath}\"") { UseShellExecute = true });
        }
        catch
        {
            // showing the file in Explorer is a convenience; ignore if it fails
        }
        return LaunchAt(kind, ImportUrl(kind));
    }

    private static bool LaunchAt(BrowserKind kind, string url)
    {
        var exe = Executable(kind);
        if (exe is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo(exe, url) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Path of chrome.exe / msedge.exe through App Paths (HKCU then HKLM), then the usual install folders.</summary>
    public static string? Executable(BrowserKind kind)
    {
        var exeName = kind switch { BrowserKind.Chrome => "chrome.exe", BrowserKind.Edge => "msedge.exe", _ => null };
        if (exeName is null) return null;
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName);
                if (key?.GetValue("") is string path && File.Exists(path)) return path;
            }
            catch
            {
                // unreadable key: try the next root, then the fixed paths
            }
        }
        foreach (var dir in FixedFolders(kind))
        {
            var path = Path.Combine(dir, exeName);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static IEnumerable<string> FixedFolders(BrowserKind kind)
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (kind == BrowserKind.Chrome)
        {
            yield return Path.Combine(pf, @"Google\Chrome\Application");
            yield return Path.Combine(pfx86, @"Google\Chrome\Application");
            yield return Path.Combine(local, @"Google\Chrome\Application");
        }
        else if (kind == BrowserKind.Edge)
        {
            yield return Path.Combine(pfx86, @"Microsoft\Edge\Application");
            yield return Path.Combine(pf, @"Microsoft\Edge\Application");
        }
    }

    // ------------------------------------------------------------------ capture (the user exported; we pick the file up)

    /// <summary>
    /// The newest *.csv in <paramref name="folders"/> created at or after <paramref name="since"/> whose header is a
    /// password export. Used to catch the file the user just saved (Downloads by default), without reading its content twice.
    /// </summary>
    public static string? FindExportedCsv(DateTime since, IEnumerable<string> folders)
    {
        var found = new List<(string Path, DateTime When)>();
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in SafeEnumerate(folder))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.LastWriteTime >= since.AddSeconds(-2) && LooksLikePasswordCsv(file)) found.Add((file, fi.LastWriteTime));
                }
                catch
                {
                    // locked or vanished: skip
                }
            }
        }
        return found.OrderByDescending(f => f.When).Select(f => f.Path).FirstOrDefault();
    }

    private static IEnumerable<string> SafeEnumerate(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*.csv"); }
        catch { return []; }
    }

    /// <summary>True when the first line is a Chrome / Edge password export header (url + username + password columns).</summary>
    public static bool LooksLikePasswordCsv(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            var header = reader.ReadLine()?.ToLowerInvariant() ?? "";
            return header.Contains("url") && header.Contains("username") && header.Contains("password");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Number of password rows (data lines, quotes respected so a newline inside a field is not a row break).</summary>
    public static int CountRows(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            var lines = 0;
            var inQuotes = false;
            var lineHasContent = false;
            foreach (var c in text)
            {
                if (c == '"') inQuotes = !inQuotes;
                if (c == '\n' && !inQuotes)
                {
                    if (lineHasContent) lines++;
                    lineHasContent = false;
                }
                else if (c is not ('\r' or '\n')) lineHasContent = true;
            }
            if (lineHasContent) lines++;
            return Math.Max(0, lines - 1); // minus the header line
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Copies the found CSV into a staging folder owned by DataBridge, so the original can be deleted.</summary>
    public static PasswordCapture Stage(BrowserKind kind, string csvPath, string stagingRoot)
    {
        Directory.CreateDirectory(stagingRoot);
        var staged = Path.Combine(stagingRoot, FileName(kind));
        File.Copy(csvPath, staged, overwrite: true);
        return new PasswordCapture(kind, staged, CountRows(staged), csvPath);
    }

    // ------------------------------------------------------------------ backup

    // ------------------------------------------------------------------ restore (copy out, then open the import page)

    /// <summary>
    /// Copies the backup's CSV to a readable temp folder (the backup may be on read-only media) and, unless
    /// <paramref name="launch"/> is false, opens the browser's import page so the user imports it. DataBridge cannot
    /// import on its own: the browser gates the import exactly as it gates the export.
    /// </summary>
    public static PasswordRestoreResult PrepareImport(PasswordRestoreItem item, string tempRoot, bool launch)
    {
        try
        {
            Directory.CreateDirectory(tempRoot);
            var temp = Path.Combine(tempRoot, FileName(item.Kind));
            File.Copy(item.SourceCsv, temp, overwrite: true);
            var launched = launch && BrowserProcessService.DisplayName(item.Kind) is not null && LaunchImport(item.Kind, temp);
            var message = launched
                ? $"Page d'import de {BrowserProcessService.DisplayName(item.Kind)} ouverte. Importez le fichier : {temp}"
                : $"Fichier prêt pour l'import manuel : {temp}";
            return new PasswordRestoreResult(item.Kind, true, launched, temp, message);
        }
        catch (Exception ex)
        {
            return new PasswordRestoreResult(item.Kind, false, false, null, "Mots de passe non préparés : " + ex.Message);
        }
    }

    /// <summary>Copies each staged CSV into Passwords\&lt;browser&gt;.csv inside the backup.</summary>
    public static PasswordsBackupResult Backup(IReadOnlyList<PasswordCapture> captures, string backupRoot)
    {
        var saved = new List<(BrowserKind, string, int)>();
        try
        {
            if (captures.Count == 0) return new PasswordsBackupResult(saved, null);
            var folder = Path.Combine(backupRoot, BackupRelative);
            Directory.CreateDirectory(folder);
            foreach (var c in captures)
            {
                if (!File.Exists(c.StagedPath)) continue;
                var name = FileName(c.Kind);
                File.Copy(c.StagedPath, Path.Combine(folder, name), overwrite: true);
                saved.Add((c.Kind, name, c.Count));
            }
            return new PasswordsBackupResult(saved, null);
        }
        catch (Exception ex)
        {
            return new PasswordsBackupResult(saved, ex.Message);
        }
    }
}
