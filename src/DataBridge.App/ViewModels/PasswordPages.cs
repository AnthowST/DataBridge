using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using DataBridge.App.Infrastructure;
using DataBridge.Core;
using DataBridge.Core.Detection;
using DataBridge.Core.Restore;

namespace DataBridge.App.ViewModels;

/// <summary>
/// 2.4 : « Mots de passe des navigateurs ». DataBridge ne lit et ne déchiffre jamais les mots de passe : c'est le
/// navigateur lui-même qui les exporte en CSV après que l'utilisateur a confirmé avec Windows. DataBridge ne fait que
/// déplacer le fichier. Une seule vue (<c>PasswordsView</c>) sert la page de sauvegarde et celle de restauration.
/// </summary>
public sealed class PasswordBrowserOption : ObservableObject
{
    private int? _count;
    private bool _isSelected;
    private string _status = "";

    public PasswordBrowserOption(BrowserKind kind, bool isRestore)
    {
        Kind = kind;
        DisplayName = BrowserProcessService.DisplayName(kind);
        IsRestore = isRestore;
    }

    public BrowserKind Kind { get; }
    public string DisplayName { get; }
    public bool IsRestore { get; }
    public bool IsFirefox => Kind == BrowserKind.Firefox;

    /// <summary>Backup: Chrome / Edge whose executable was found, so the export can be opened.</summary>
    public bool CanExport { get; init; }

    /// <summary>Backup: a card that offers the export buttons (Chrome / Edge, not Firefox).</summary>
    public bool ShowExportActions => !IsRestore && !IsFirefox;

    /// <summary>Number of passwords captured (backup) or stored (restore). Null = nothing yet.</summary>
    public int? Count { get => _count; set { if (Set(ref _count, value)) { OnPropertyChanged(nameof(HasCount)); OnPropertyChanged(nameof(CanDeleteOriginal)); } } }
    public bool HasCount => _count.HasValue;

    public string? StagedPath { get; set; }

    private string? _originalPath;
    public string? OriginalPath { get => _originalPath; set { if (Set(ref _originalPath, value)) OnPropertyChanged(nameof(CanDeleteOriginal)); } }
    public bool CanDeleteOriginal => HasCount && OriginalPath != null && !IsRestore;

    /// <summary>Restore: include this browser's CSV when the restore runs (the import page opens at the end).</summary>
    public bool IsSelected { get => _isSelected; set { if (Set(ref _isSelected, value)) SelectedChanged?.Invoke(); } }
    public Action? SelectedChanged { get; set; }

    public string StatusText { get => _status; set => Set(ref _status, value); }

    private bool _isBusy;
    /// <summary>Backup: an export is in progress (navigateur ouvert, capture en cours). Disables the primary button.</summary>
    public bool IsBusy { get => _isBusy; set => Set(ref _isBusy, value); }

    public ICommand? SaveCommand { get; set; }
    public ICommand? IHaveExportedCommand { get; set; }
    public ICommand? ChooseFileCommand { get; set; }
    public ICommand? ClearCommand { get; set; }
    public ICommand? DeleteOriginalCommand { get; set; }
}

/// <summary>What <c>PasswordsView</c> binds to, shared by the backup and restore pages.</summary>
public interface IPasswordsPage
{
    string Subtitle { get; }
    string Warning { get; }
    bool IsRestore { get; }
    ObservableCollection<PasswordBrowserOption> Browsers { get; }
    string Note { get; }
}

// ====================================================================== backup

public sealed class PasswordsViewModel : PageViewModel, IPasswordsPage
{
    private readonly Dictionary<BrowserKind, DateTime> _since = [];
    private readonly string _stagingRoot = Path.Combine(Path.GetTempPath(), "DataBridge-PasswordStaging");
    private DispatcherTimer? _poll;
    private PasswordBrowserOption? _watching;
    private DateTime _pollDeadline;

    public PasswordsViewModel(MainViewModel main) : base(main, 5, "Mots de passe", "", "Nav_Passwords")
    {
        // Firefox first (nothing to do), then the Chromium browsers that can export.
        Browsers.Add(new PasswordBrowserOption(BrowserKind.Firefox, isRestore: false)
        {
            StatusText = "Inclus avec le profil Firefox (étape Navigateurs). Rien à faire ici.",
        });
        foreach (var b in BrowserPasswordService.Detect())
        {
            var opt = new PasswordBrowserOption(b.Kind, isRestore: false) { CanExport = b.CanExport };
            opt.SaveCommand = new RelayCommand(() => Save(opt), () => opt.CanExport && !opt.IsBusy);
            opt.IHaveExportedCommand = new RelayCommand(() => Pickup(opt), () => opt.CanExport);
            opt.ChooseFileCommand = new RelayCommand(() => ChooseFile(opt), () => opt.CanExport);
            opt.ClearCommand = new RelayCommand(() => Clear(opt));
            opt.DeleteOriginalCommand = new RelayCommand(() => DeleteOriginal(opt));
            opt.StatusText = b.CanExport
                ? "Cliquez sur « Enregistrer les mots de passe » : le navigateur s'ouvre, vous confirmez avec Windows, DataBridge récupère le fichier."
                : "Non détecté sur ce PC — rien à exporter.";
            Browsers.Add(opt);
        }
        UpdateSidebar();
    }

    public string Subtitle => "Les mots de passe de Chrome et Edge sont exportés par le navigateur lui-même : il vous demande votre identité Windows, DataBridge ne la voit jamais. Ceux de Firefox sont déjà repris avec le profil.";
    public string Warning => "⚠ Le fichier exporté contient les mots de passe EN CLAIR. Conservez la sauvegarde en lieu sûr et effacez l'export d'origine une fois la migration terminée.";
    public bool IsRestore => false;
    public ObservableCollection<PasswordBrowserOption> Browsers { get; } = [];
    public string Note => "DataBridge ne lit, ni ne déchiffre les mots de passe : c'est le navigateur qui les exporte à votre demande. À la restauration, DataBridge ouvrira la page d'import du navigateur avec le fichier.";

    private IReadOnlyList<string> WatchFolders() =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
    ];

    /// <summary>
    /// Bouton unique. Ouvre le navigateur, tente de déclencher l'export tout seul (le seul geste de l'utilisateur est de
    /// taper son mot de passe Windows quand la fenêtre apparaît), puis surveille les Téléchargements et récupère le CSV
    /// dès qu'il est là. Au moindre accroc de l'auto-pilotage, les boutons de secours prennent le relais.
    /// </summary>
    private void Save(PasswordBrowserOption opt)
    {
        _since[opt.Kind] = DateTime.Now;
        opt.IsBusy = true;
        opt.StatusText = "Ouverture du navigateur…";
        StartPolling(opt);

        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        Task.Run(() => BrowserExportPilot.Run(opt.Kind)).ContinueWith(t =>
        {
            if (!opt.IsBusy) return; // already captured or cleared
            opt.StatusText = t.IsCompletedSuccessfully ? t.Result switch
            {
                ExportPilotResult.Triggered => "Confirmez l'export avec Windows (Windows Hello ou mot de passe de session). DataBridge récupère ensuite le fichier.",
                ExportPilotResult.BrowserNotFound => "Impossible d'ouvrir le navigateur. Exportez à la main puis « Choisir le fichier… ».",
                _ => "Dans le navigateur : Exporter, confirmez avec Windows. DataBridge surveille les Téléchargements.",
            } : "Dans le navigateur : Exporter, confirmez avec Windows. DataBridge surveille les Téléchargements.";
        }, ui);
    }

    private void StartPolling(PasswordBrowserOption opt)
    {
        _watching = opt;
        _pollDeadline = DateTime.Now.AddSeconds(120);
        _poll ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _poll.Tick -= OnPollTick;
        _poll.Tick += OnPollTick;
        _poll.Start();
    }

    private void StopPolling()
    {
        _poll?.Stop();
        if (_poll is not null) _poll.Tick -= OnPollTick;
        _watching = null;
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (_watching is not { } opt) { StopPolling(); return; }
        var since = _since.TryGetValue(opt.Kind, out var t) ? t : DateTime.Now.AddMinutes(-15);
        var found = BrowserPasswordService.FindExportedCsv(since, WatchFolders());
        if (found is not null)
        {
            Capture(opt, found);
            opt.IsBusy = false;
            StopPolling();
        }
        else if (DateTime.Now > _pollDeadline)
        {
            opt.IsBusy = false;
            opt.StatusText = "Pas encore trouvé. Si vous avez exporté, cliquez « J'ai exporté » ou « Choisir le fichier… ».";
            StopPolling();
        }
    }

    private void Pickup(PasswordBrowserOption opt)
    {
        var since = _since.TryGetValue(opt.Kind, out var t) ? t : DateTime.Now.AddMinutes(-15);
        var found = BrowserPasswordService.FindExportedCsv(since, WatchFolders());
        if (found is null)
            opt.StatusText = "Aucun export trouvé dans les Téléchargements. Utilisez « Choisir le fichier… ».";
        else
        {
            Capture(opt, found);
            opt.IsBusy = false;
        }
    }

    private void ChooseFile(PasswordBrowserOption opt)
    {
        var dialog = new OpenFileDialog
        {
            Title = $"Choisir l'export de mots de passe de {opt.DisplayName}",
            Filter = "Export de mots de passe (*.csv)|*.csv|Tous les fichiers|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true) return;
        if (!BrowserPasswordService.LooksLikePasswordCsv(dialog.FileName))
        {
            opt.StatusText = "Ce fichier n'est pas un export de mots de passe (colonnes url / username / password attendues).";
            return;
        }
        Capture(opt, dialog.FileName);
    }

    private void Capture(PasswordBrowserOption opt, string csvPath)
    {
        try
        {
            var capture = BrowserPasswordService.Stage(opt.Kind, csvPath, _stagingRoot);
            opt.StagedPath = capture.StagedPath;
            opt.OriginalPath = csvPath;
            opt.Count = capture.Count;
            Main.Selection.PasswordCaptures.RemoveAll(c => c.Kind == opt.Kind);
            Main.Selection.PasswordCaptures.Add(capture with { OriginalPath = csvPath });
            opt.StatusText = $"{Format.Plural(capture.Count, "mot de passe récupéré", "mots de passe récupérés")}. Pensez à effacer l'export d'origine.";
            OnChanged(opt);
        }
        catch (Exception ex)
        {
            opt.StatusText = "Fichier illisible : " + ex.Message;
        }
    }

    private void Clear(PasswordBrowserOption opt)
    {
        if (ReferenceEquals(_watching, opt)) StopPolling();
        opt.IsBusy = false;
        Main.Selection.PasswordCaptures.RemoveAll(c => c.Kind == opt.Kind);
        opt.Count = null;
        opt.StagedPath = null;
        opt.OriginalPath = null;
        opt.StatusText = opt.CanExport ? "Retiré. Vous pouvez exporter à nouveau." : "Non détecté sur ce PC.";
        OnChanged(opt);
    }

    private void DeleteOriginal(PasswordBrowserOption opt)
    {
        if (opt.OriginalPath is not { } path) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
            opt.OriginalPath = null;
            opt.StatusText = $"{Format.Plural(opt.Count ?? 0, "mot de passe récupéré", "mots de passe récupérés")}. Export d'origine effacé.";
        }
        catch (Exception ex)
        {
            opt.StatusText = "Impossible d'effacer l'export d'origine : " + ex.Message;
        }
    }

    private void OnChanged(PasswordBrowserOption opt)
    {
        UpdateSidebar();
        Main.RequestRecalc();
    }

    private void UpdateSidebar()
    {
        var captures = Main.Selection.PasswordCaptures;
        var total = captures.Sum(c => c.Count);
        Status = captures.Count == 0 ? "Non inclus" : Format.Plural(total, "mot de passe", "mots de passe");
        IsDone = captures.Count > 0;
    }
}

// ====================================================================== restore

public sealed class RestorePasswordsViewModel(RestoreViewModel restore)
    : RestorePageViewModel(restore, 5, "Mots de passe", "", "R_Nav_Passwords"), IPasswordsPage
{
    public string Subtitle => "Cochez les navigateurs dont vous voulez remettre les mots de passe. À la fin de la restauration, la page d'import du navigateur s'ouvrira avec le fichier.";
    public string Warning => "Ces mots de passe ont été sauvegardés en clair. Après l'import dans le navigateur, effacez le fichier temporaire que DataBridge aura préparé.";
    public bool IsRestore => true;
    public ObservableCollection<PasswordBrowserOption> Browsers { get; } = [];
    public string Note => "DataBridge n'importe pas tout seul : le navigateur demande une confirmation pour l'import, exactement comme pour l'export.";

    public void Load()
    {
        Browsers.Clear();
        foreach (var p in Sel?.Backup.Passwords ?? [])
        {
            var opt = new PasswordBrowserOption(p.Kind, isRestore: true)
            {
                Count = p.Count,
                IsSelected = Sel!.SelectedPasswords.Contains(p.Kind),
                StatusText = Format.Plural(p.Count, "mot de passe dans la sauvegarde", "mots de passe dans la sauvegarde"),
            };
            opt.SelectedChanged = () => Changed(opt);
            Browsers.Add(opt);
        }
        IsEnabled = Browsers.Count > 0;
        OnPropertyChanged(string.Empty);
        Update(notify: false);
    }

    private void Changed(PasswordBrowserOption opt)
    {
        if (Sel is null) return;
        if (opt.IsSelected) Sel.SelectedPasswords.Add(opt.Kind);
        else Sel.SelectedPasswords.Remove(opt.Kind);
        Update();
    }

    private void Update(bool notify = true)
    {
        var n = Browsers.Count(b => b.IsSelected);
        Status = !IsEnabled ? "Absent" : n == 0 ? "Non restauré" : Format.Plural(n, "navigateur", "navigateurs");
        IsDone = n > 0;
        if (notify) Restore.SelectionChanged();
    }
}

// ====================================================================== summary and result lines

public static class PasswordsSummary
{
    public static SummaryLine Backup(IReadOnlyList<PasswordCapture> captures) =>
        captures.Count == 0
            ? new SummaryLine(MarkKind.Off, "Mots de passe des navigateurs", "aucun export")
            : new SummaryLine(MarkKind.Warn, Format.Plural(captures.Sum(c => c.Count), "mot de passe", "mots de passe"),
                string.Join(", ", captures.Select(c => $"{BrowserProcessService.DisplayName(c.Kind)} ({c.Count})")) + " · en clair");

    public static SummaryLine Restore(RestoreSelection s)
    {
        if (s.Backup.Passwords.Count == 0) return new SummaryLine(MarkKind.Off, "Mots de passe des navigateurs", "absent de la sauvegarde");
        var selected = s.Backup.Passwords.Where(p => s.SelectedPasswords.Contains(p.Kind)).ToList();
        return selected.Count == 0
            ? new SummaryLine(MarkKind.Off, "Mots de passe des navigateurs", "aucun sélectionné")
            : new SummaryLine(MarkKind.Warn, Format.Plural(selected.Sum(p => p.Count), "mot de passe", "mots de passe"),
                string.Join(", ", selected.Select(p => $"{BrowserProcessService.DisplayName(p.Kind)} ({p.Count})")) + " · import à ouvrir");
    }

    public static List<ResultLine> BackupResult(PasswordsBackupResult? r)
    {
        if (r is null) return [];
        var lines = new List<ResultLine>();
        foreach (var (kind, _, count) in r.Saved)
            lines.Add(new ResultLine(MarkKind.Ok, $"{BrowserProcessService.DisplayName(kind)} : {Format.Plural(count, "mot de passe exporté", "mots de passe exportés")} (en clair)"));
        if (r.Error != null) lines.Add(new ResultLine(MarkKind.Error, "Mots de passe des navigateurs : " + r.Error));
        return lines;
    }

    public static List<ResultLine> RestoreResult(IReadOnlyList<PasswordRestoreResult> results) =>
        results.Select(r => new ResultLine(r.Ok ? MarkKind.Ok : MarkKind.Error, $"{BrowserProcessService.DisplayName(r.Kind)} : {r.Message}")).ToList();
}
