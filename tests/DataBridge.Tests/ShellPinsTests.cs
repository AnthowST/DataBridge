using System.Text;
using System.Text.Json;
using DataBridge.Core.Detection;
using DataBridge.Core.Restore;
using Microsoft.Win32;

namespace DataBridge.Tests;

/// <summary>2.3: taskbar pins and Start menu, saved and restored. Never the real taskbar: a test registry key, no Explorer restart.</summary>
public class ShellPinsTests
{
    private static byte[] Entry(string text) => Encoding.Unicode.GetBytes("\0\0" + text + "\0\0");

    /// <summary>Two desktop apps and one Store app, in the format of HKCU\...\Explorer\Taskband.</summary>
    private static (byte[] Favorites, byte[] Resolve) Blobs()
    {
        var fav = new[]
        {
            Entry(@"TaskBar\Word.lnk"),
            Entry("Microsoft.WindowsNotepad_8wekyb3d8bbwe!App\0NotepadAppList.png\0Bloc-notes\0UserPinned"),
            Entry(@"TaskBar\Google Chrome.lnk"),
        };
        var res = new[] { Entry("Word.lnk WINWORD.EXE"), Entry("Notepad"), Entry("Google Chrome.lnk chrome.exe") };
        return (ShellPinsService.JoinFavorites(fav), ShellPinsService.JoinResolve(res));
    }

    private static string[] Shortcuts(TempTree t) =>
    [
        t.File(@"Users\Old\AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\Word.lnk", 40),
        t.File(@"Users\Old\AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\Google Chrome.lnk", 50),
    ];

    [Fact]
    public void Taskbar_blobs_are_split_into_named_pins_and_joined_back_identically()
    {
        using var t = new TempTree();
        var (fav, res) = Blobs();
        var info = ShellPinsService.Parse(fav, res, Shortcuts(t));

        Assert.True(info.Supported);
        Assert.Equal(["Word", "Bloc-notes", "Google Chrome"], info.Pins.Select(p => p.Name));
        Assert.Equal([false, true, false], info.Pins.Select(p => p.IsStoreApp));
        Assert.EndsWith("Word.lnk", info.Pins[0].ShortcutPath);
        Assert.Null(info.Pins[1].ShortcutPath);
        Assert.Equal(fav, ShellPinsService.JoinFavorites(info.Pins.Select(p => p.Favorite)));
        Assert.Equal(res, ShellPinsService.JoinResolve(info.Pins.Select(p => p.Resolve)));
    }

    [Fact]
    public void Unknown_taskbar_format_is_never_offered()
    {
        var (fav, res) = Blobs();
        Assert.False(ShellPinsService.Parse(fav[..^1], res, []).Supported);                      // no 0xFF terminator
        Assert.False(ShellPinsService.Parse(fav, res[..^3], []).Supported);                      // truncated entry
        Assert.False(ShellPinsService.Parse(fav, ShellPinsService.JoinResolve([[1, 2]]), []).Supported); // counts differ
    }

    [Fact]
    public void Chosen_pins_and_start_menu_go_through_backup_and_restore()
    {
        using var t = new TempTree();
        Registry.CurrentUser.DeleteSubKeyTree(ShellPinsService.TestTaskbandKeyPath, throwOnMissingSubKey: false);
        try
        {
            var (fav, res) = Blobs();
            var startBin = t.File(@"Users\Old\AppData\Local\Packages\StartMenu\start2.bin", 300);
            var root = RestoreTests.RealBackup(t, select: s =>
            {
                s.TaskbarPins = ShellPinsService.Parse(fav, res, Shortcuts(t));
                s.SelectedTaskbarPins.UnionWith([0, 1, 2]);
                s.SelectedTaskbarPins.Remove(2);                                  // Chrome not kept
                s.StartMenu = new StartMenuInfo(Path.GetDirectoryName(startBin)!, startBin, 300);
            });

            Assert.True(File.Exists(Path.Combine(root, ShellPinsService.TaskbarRelative, "Word.lnk")));
            Assert.False(File.Exists(Path.Combine(root, ShellPinsService.TaskbarRelative, "Google Chrome.lnk")));
            var content = BackupReader.Open(root).Content!;
            Assert.Equal(["Word", "Bloc-notes"], content.TaskbarPins!.Pins.Select(p => p.Name));
            Assert.NotNull(content.StartMenu);
            Assert.Empty(content.SecurityIssues);

            var target = RestoreTests.Target(t);
            var selection = RestoreSelection.Create(content, target);
            Assert.Equal([0, 1], selection.SelectedTaskbarPins.Order());
            Assert.True(selection.IncludeStartMenu);
            selection.SelectedTaskbarPins.Remove(0);                               // Word not restored

            var plan = RestorePlanner.BuildPlan(selection);
            var result = new RestoreEngine(plan, new RestoreProgress()).Run(CancellationToken.None);

            Assert.True(result.ShellPins is { Ok: true, StartMenuRestored: true, ExplorerRestarted: false });
            Assert.Equal(["Bloc-notes"], result.ShellPins!.RestoredPins);
            using var key = Registry.CurrentUser.OpenSubKey(ShellPinsService.TestTaskbandKeyPath)!;
            Assert.Equal(ShellPinsService.JoinFavorites([ShellPinsService.Parse(fav, res, []).Pins[1].Favorite]), key.GetValue("Favorites"));
            Assert.True(File.Exists(Path.Combine(ShellPinsService.StartMenuFolder(target.LocalAppData), "start2.bin")));
            Assert.False(File.Exists(Path.Combine(ShellPinsService.ShortcutFolder(target.RoamingAppData), "Word.lnk")));
            Assert.Contains(plan.NotSelected, n => n.Contains("Word"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\DataBridge.Tests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Shortcut_names_of_the_backup_cannot_leave_its_folder()
    {
        using var t = new TempTree();
        var (fav, res) = Blobs();
        var root = RestoreTests.RealBackup(t, select: s =>
        {
            s.TaskbarPins = ShellPinsService.Parse(fav, res, Shortcuts(t));
            s.SelectedTaskbarPins.Add(0);
        });
        var json = Path.Combine(root, ShellPinsService.TaskbarRelative, ShellPinsService.TaskbarFileName);
        var file = JsonSerializer.Deserialize<TaskbarPinsFile>(File.ReadAllText(json))!;
        file.Pins[0].Shortcut = @"..\..\evil.lnk";
        File.WriteAllText(json, JsonSerializer.Serialize(file));

        var content = BackupReader.Open(root).Content!;
        Assert.Null(content.TaskbarPins);
        Assert.Contains(content.SecurityIssues, s => s.Contains("Barre des tâches"));
    }
}
