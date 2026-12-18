using System.Text.Json;
using DataBridge.Core.Copy;
using DataBridge.Core.Detection;
using DataBridge.Core.Restore;

namespace DataBridge.Tests;

/// <summary>
/// 2.4: browser password export / import. DataBridge never reads or decrypts passwords — the browser exports a CSV and
/// DataBridge only moves the file. These tests exercise that file plumbing (detection, backup, manifest, reader, import
/// staging); no browser is ever launched and no real password store is touched.
/// </summary>
public class BrowserPasswordTests
{
    private const string Header = "name,url,username,password,note";

    private static string WriteCsv(string path, params string[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, [Header, .. rows]);
        return path;
    }

    [Fact]
    public void A_password_export_is_recognised_and_its_rows_counted_with_quotes_respected()
    {
        using var t = new TempTree();
        // The note field holds a quoted comma and a quoted newline: still one row each.
        var csv = Path.Combine(t.Root, "Downloads", "Mots de passe.csv");
        WriteCsv(csv,
            "GitHub,https://github.com,alice,hunter2,\"a, note\"",
            "Mail,https://mail.example,bob,s3cret,\"ligne 1\nligne 2\"");

        Assert.True(BrowserPasswordService.LooksLikePasswordCsv(csv));
        Assert.Equal(2, BrowserPasswordService.CountRows(csv));

        var notPasswords = Path.Combine(t.Root, "Downloads", "export.csv");
        WriteCsv2(notPasswords, "date,amount", "2026-01-01,10");
        Assert.False(BrowserPasswordService.LooksLikePasswordCsv(notPasswords));
    }

    private static void WriteCsv2(string path, params string[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
    }

    [Fact]
    public void FindExportedCsv_picks_the_newest_password_csv_saved_after_the_click()
    {
        using var t = new TempTree();
        var downloads = t.Dir("Downloads");
        var since = DateTime.Now;

        var old = WriteCsv(Path.Combine(downloads, "old.csv"), "A,https://a,u,p,");
        File.SetLastWriteTime(old, since.AddMinutes(-10));             // exported before the click: ignored
        WriteCsv2(Path.Combine(downloads, "budget.csv"), "a,b", "1,2"); // not a password CSV: ignored
        var fresh = WriteCsv(Path.Combine(downloads, "Chrome Passwords.csv"), "B,https://b,u,p,");

        Assert.Equal(fresh, BrowserPasswordService.FindExportedCsv(since, [downloads]));
    }

    [Fact]
    public void A_download_still_in_progress_is_not_captured()
    {
        using var t = new TempTree();
        var downloads = t.Dir("Downloads");
        var since = DateTime.Now;

        // Chrome writes a .crdownload while the export is being saved; only the finished .csv must be picked up.
        File.WriteAllText(Path.Combine(downloads, "Chrome Passwords.csv.crdownload"), Header + "\nSite,https://s,u,p,");
        Assert.Null(BrowserPasswordService.FindExportedCsv(since, [downloads]));

        var final = WriteCsv(Path.Combine(downloads, "Chrome Passwords.csv"), "Site,https://s,u,p,");
        Assert.Equal(final, BrowserPasswordService.FindExportedCsv(since, [downloads]));
    }

    /// <summary>Stage → backup → manifest → read back → stage for import, with a sentinel that must never reach the manifest.</summary>
    [Fact]
    public void Password_csv_round_trips_through_backup_and_restore_without_leaking_values()
    {
        using var t = new TempTree();
        const string sentinel = "SENTINEL-PASSWORD-VALUE";
        var root = RestoreTests.RealBackup(t);

        // The user exported; DataBridge stages the file it found, then the copy engine persists it into the backup.
        var exported = WriteCsv(Path.Combine(t.Root, "Downloads", "Chrome.csv"), $"Site,https://site,user,{sentinel},");
        var capture = BrowserPasswordService.Stage(BrowserKind.Chrome, exported, t.Dir("Staging"));
        Assert.Equal(1, capture.Count);

        var backup = BrowserPasswordService.Backup([capture], root);
        Assert.True(backup.Ok);
        Assert.True(File.Exists(Path.Combine(root, "Passwords", "chrome-passwords.csv")));

        var plan = new CopyPlan
        {
            Profile = RestoreTests.Profile(t.Dir(@"Users\Old"), "Old"),
            DestinationBase = Path.GetDirectoryName(root)!,
            BackupFolderName = Path.GetFileName(root),
            Jobs = [],
            Passwords = new PasswordsJob([capture]),
        };
        var result = new CopyResult { BackupPath = root, StartedAt = DateTime.Now, Outcome = CopyOutcome.Completed, Passwords = backup };
        BackupManifestWriter.Write(root, BackupManifestWriter.Build(plan, result, DateTime.Now));

        var json = File.ReadAllText(Path.Combine(root, BackupManifest.FileName));
        Assert.DoesNotContain(sentinel, json);                         // only a pointer and a count, never the value
        using (var doc = JsonDocument.Parse(json))
        {
            var pw = doc.RootElement.GetProperty("passwords")[0];
            Assert.Equal("Chrome", pw.GetProperty("browser").GetString());
            Assert.Equal(1, pw.GetProperty("count").GetInt32());
            Assert.Contains("passwords", doc.RootElement.GetProperty("categories").EnumerateArray().Select(e => e.GetString()));
        }

        var content = BackupReader.Open(root).Content!;
        var read = Assert.Single(content.Passwords);
        Assert.Equal(BrowserKind.Chrome, read.Kind);
        Assert.Equal(1, read.Count);
        Assert.Contains(content.Warnings, w => w.Contains("mots de passe en clair"));

        // Restore staging never launches a browser (launch:false) but makes the file ready to import.
        var item = new PasswordRestoreItem(read.Kind, read.FullPath, read.Count);
        var restore = BrowserPasswordService.PrepareImport(item, t.Dir("Import"), launch: false);
        Assert.True(restore.Prepared);
        Assert.False(restore.Launched);
        Assert.True(File.Exists(restore.TempPath!));
    }

    [Fact]
    public void Reader_refuses_a_manifest_entry_that_is_not_a_password_export()
    {
        using var t = new TempTree();
        var root = RestoreTests.RealBackup(t);
        WriteCsv2(Path.Combine(root, "Passwords", "chrome-passwords.csv"), "date,amount", "2026-01-01,10"); // wrong header

        var manifest = BackupManifestWriter.Build(
            new CopyPlan
            {
                Profile = RestoreTests.Profile(t.Dir(@"Users\Old"), "Old"),
                DestinationBase = Path.GetDirectoryName(root)!,
                BackupFolderName = Path.GetFileName(root),
                Jobs = [],
            },
            new CopyResult { BackupPath = root, StartedAt = DateTime.Now, Outcome = CopyOutcome.Completed },
            DateTime.Now);
        manifest.Passwords = [new ManifestPasswordFile { Browser = "Chrome", RelativePath = @"Passwords\chrome-passwords.csv", Count = 5 }];
        BackupManifestWriter.Write(root, manifest);

        var content = BackupReader.Open(root).Content!;
        Assert.Empty(content.Passwords);
        Assert.Contains(content.SecurityIssues, s => s.Contains("Mots de passe"));
    }
}
