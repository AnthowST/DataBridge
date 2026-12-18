using System.Collections.ObjectModel;
using DataBridge.App.Infrastructure;
using DataBridge.Core;
using DataBridge.Core.Detection;

namespace DataBridge.App.ViewModels;

/// <summary>One application pinned to the taskbar, with its checkbox (backup and restore pages).</summary>
public sealed class PinOption(int index, string name, bool isStoreApp, bool isSelected, Action changed) : ObservableObject
{
    private bool _isSelected = isSelected;

    public int Index { get; } = index;
    public string Name { get; } = name;
    public bool IsStoreApp { get; } = isStoreApp;
    public string KindText => IsStoreApp ? "Application du Store" : "Application de bureau";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (Set(ref _isSelected, value)) changed();
        }
    }
}

/// <summary>Shared by the backup and restore pages (one view, <c>TaskbarView</c>).</summary>
public interface ITaskbarPage
{
    string Subtitle { get; }
    ObservableCollection<PinOption> Pins { get; }
    bool HasPins { get; }
    string PinsMessage { get; }
    bool? IncludeAllPins { get; set; }
    bool StartMenuExists { get; }
    bool IncludeStartMenu { get; set; }
    string StartMenuText { get; }
    string Note { get; }
}

// ====================================================================== backup

public sealed class TaskbarViewModel : PageViewModel, ITaskbarPage
{
    public TaskbarViewModel(MainViewModel main) : base(main, 9, "Barre des tâches", "", "Nav_Taskbar")
    {
        var s = Main.Selection;
        if (s.TaskbarPins is { Supported: true } info)
            foreach (var p in info.Pins)
                Pins.Add(new PinOption(p.Index, p.Name, p.IsStoreApp, s.SelectedTaskbarPins.Contains(p.Index), Changed));
        UpdateSidebar();
    }

    public string Subtitle => "Cochez les applications à remettre dans la barre des tâches du nouveau PC, et le menu Démarrer si vous voulez le retrouver à l'identique.";
    public ObservableCollection<PinOption> Pins { get; } = [];
    public bool HasPins => Pins.Count > 0;
    public string PinsMessage => Main.Selection.TaskbarPins?.Message is { Length: > 0 } m ? m : "Aucune application épinglée à la barre des tâches.";

    public bool? IncludeAllPins
    {
        get => Pins.All(p => p.IsSelected) ? true : Pins.Any(p => p.IsSelected) ? null : false;
        set
        {
            foreach (var p in Pins) p.IsSelected = value == true;
        }
    }

    public bool StartMenuExists => Main.Selection.StartMenu?.Exists == true;
    public bool IncludeStartMenu
    {
        get => Main.Selection.IncludeStartMenu && StartMenuExists;
        set
        {
            Main.Selection.IncludeStartMenu = value;
            OnPropertyChanged();
            UpdateSidebar();
            Main.RequestRecalc();
        }
    }
    public string StartMenuText => StartMenuExists
        ? $"Toutes les applications épinglées au menu Démarrer ({Format.Size(Main.Selection.StartMenu!.Size)})"
        : "Menu Démarrer de Windows 11 non trouvé sur ce PC";
    public string Note => "Windows ne donne pas la liste du menu Démarrer : il est repris en entier. À la restauration, les épingles du nouveau PC sont remplacées "
                          + "et la barre des tâches clignote quelques secondes. Les applications doivent être installées sur le nouveau PC pour apparaître.";

    private void Changed()
    {
        var s = Main.Selection.SelectedTaskbarPins;
        s.Clear();
        foreach (var p in Pins.Where(p => p.IsSelected)) s.Add(p.Index);
        OnPropertyChanged(nameof(IncludeAllPins));
        UpdateSidebar();
        Main.RequestRecalc();
    }

    private void UpdateSidebar()
    {
        var n = Pins.Count(p => p.IsSelected);
        var parts = new List<string>();
        if (n > 0) parts.Add(Format.Plural(n, "épingle", "épingles"));
        if (IncludeStartMenu) parts.Add("Démarrer");
        Status = parts.Count > 0 ? string.Join(" · ", parts) : "Non inclus";
        IsDone = parts.Count > 0;
    }
}

// ====================================================================== restore

public sealed class RestoreTaskbarViewModel(RestoreViewModel restore)
    : RestorePageViewModel(restore, 9, "Barre des tâches", "", "R_Nav_Taskbar"), ITaskbarPage
{
    public string Subtitle => "Cochez les applications à remettre dans la barre des tâches de ce PC, et le menu Démarrer de l'ancien PC.";
    public ObservableCollection<PinOption> Pins { get; } = [];
    public bool HasPins => Pins.Count > 0;
    public string PinsMessage => "Pas de barre des tâches dans cette sauvegarde.";

    public bool? IncludeAllPins
    {
        get => Pins.All(p => p.IsSelected) ? true : Pins.Any(p => p.IsSelected) ? null : false;
        set
        {
            foreach (var p in Pins) p.IsSelected = value == true;
        }
    }

    public bool StartMenuExists => Sel?.Backup.StartMenu != null;
    public bool IncludeStartMenu
    {
        get => Sel?.IncludeStartMenu == true && StartMenuExists;
        set
        {
            if (Sel is null) return;
            Sel.IncludeStartMenu = value;
            OnPropertyChanged();
            Update();
        }
    }
    public string StartMenuText => Sel?.Backup.StartMenu is { } sm
        ? $"Menu Démarrer de l'ancien PC ({Format.Size(sm.Size)})" + (SameWindows(sm.WindowsBuild) ? "" : $" · sauvegardé sous Windows build {sm.WindowsBuild}")
        : "Pas de menu Démarrer dans cette sauvegarde";
    public string Note => "Les épingles actuelles de ce PC sont remplacées (une copie est gardée dans le dossier de sécurité). L'Explorateur est relancé à la fin : "
                          + "la barre des tâches et le menu Démarrer clignotent quelques secondes. Les applications absentes de ce PC n'apparaissent pas.";

    private static bool SameWindows(string? build) => string.IsNullOrEmpty(build) || build == ShellPinsService.WindowsBuild();

    public void Load()
    {
        Pins.Clear();
        if (Sel?.Backup.TaskbarPins is { } tp)
            for (var i = 0; i < tp.Pins.Count; i++)
                Pins.Add(new PinOption(i, tp.Pins[i].Name, tp.Pins[i].StoreApp, Sel.SelectedTaskbarPins.Contains(i), Changed));
        IsEnabled = Sel?.Backup.TaskbarPins != null || Sel?.Backup.StartMenu != null;
        OnPropertyChanged(string.Empty);
        Update(notify: false);
    }

    private void Changed()
    {
        if (Sel is null) return;
        Sel.SelectedTaskbarPins.Clear();
        foreach (var p in Pins.Where(p => p.IsSelected)) Sel.SelectedTaskbarPins.Add(p.Index);
        OnPropertyChanged(nameof(IncludeAllPins));
        Update();
    }

    private void Update(bool notify = true)
    {
        var n = Pins.Count(p => p.IsSelected);
        var parts = new List<string>();
        if (n > 0) parts.Add(Format.Plural(n, "épingle", "épingles"));
        if (IncludeStartMenu) parts.Add("Démarrer");
        Status = !IsEnabled ? "Absent" : parts.Count > 0 ? string.Join(" · ", parts) : "Non restauré";
        IsDone = parts.Count > 0;
        if (notify) Restore.SelectionChanged();
    }
}

// ====================================================================== summary and result lines

public static class TaskbarSummary
{
    /// <param name="selected">Names of the checked pins, null when there is no taskbar to save / restore.</param>
    public static SummaryLine Pins(IReadOnlyList<string>? selected, int total, bool restore) =>
        selected is null || total == 0
            ? new SummaryLine(MarkKind.Off, "Barre des tâches", restore ? "absente de la sauvegarde" : "aucune application épinglée")
            : selected.Count == 0
                ? new SummaryLine(MarkKind.Off, "Barre des tâches", "aucune application sélectionnée")
                : new SummaryLine(MarkKind.Ok, Format.Plural(selected.Count, "application épinglée", "applications épinglées"),
                    string.Join(", ", selected) + (restore ? " · remplace les épingles de ce PC" : ""));

    public static SummaryLine StartMenu(bool exists, bool include, bool restore) =>
        !exists ? new SummaryLine(MarkKind.Off, "Menu Démarrer", restore ? "absent de la sauvegarde" : "non trouvé")
        : include ? new SummaryLine(MarkKind.Ok, "Menu Démarrer", restore ? "repris en entier · l'Explorateur sera relancé" : "toutes les épingles")
        : new SummaryLine(MarkKind.Off, "Menu Démarrer", "non inclus");

    public static List<ResultLine> BackupResult(ShellPinsBackupResult? r)
    {
        if (r is null) return [];
        var lines = new List<ResultLine>();
        if (r.TaskbarFile != null) lines.Add(new(MarkKind.Ok, Format.Plural(r.SavedPins.Count, "épingle de la barre des tâches sauvegardée", "épingles de la barre des tâches sauvegardées")));
        if (r.StartMenuFile != null) lines.Add(new(MarkKind.Ok, "Menu Démarrer sauvegardé"));
        if (r.Error != null) lines.Add(new(MarkKind.Error, "Barre des tâches / menu Démarrer : " + r.Error));
        return lines;
    }

    public static List<ResultLine> RestoreResult(ShellPinsRestoreResult? r) =>
        r is null ? [] : [new(r.Ok ? MarkKind.Ok : MarkKind.Error, r.Error is null ? char.ToUpper(r.Message[0]) + r.Message[1..] : r.Message + " " + r.Error)];
}
