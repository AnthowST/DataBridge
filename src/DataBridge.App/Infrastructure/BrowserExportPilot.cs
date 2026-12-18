using System.Diagnostics;
using System.Windows.Automation;
using DataBridge.Core.Detection;

namespace DataBridge.App.Infrastructure;

/// <summary>What the auto-pilot managed to do, so the UI can tell the user what to expect next.</summary>
public enum ExportPilotResult
{
    /// <summary>The browser's « Export » was clicked; the Windows confirmation should now appear for the user.</summary>
    Triggered,
    /// <summary>The browser opened on its password page, but the auto-click did not take: the user finishes by hand.</summary>
    OpenedManual,
    /// <summary>The browser executable was not found: nothing opened.</summary>
    BrowserNotFound,
}

/// <summary>
/// 2.4 : pilote au mieux l'export des mots de passe de Chrome / Edge avec UI Automation. Il ouvre la page des mots de
/// passe du navigateur et clique « Exporter » jusqu'à faire apparaître la confirmation Windows (Windows Hello / mot de
/// passe de session). Il NE saisit JAMAIS le mot de passe : c'est Windows qui le demande, et c'est voulu. Piloter les
/// écrans internes d'un navigateur est fragile (ça change selon la version) : tout est borné, gardé, et retombe sur le
/// parcours manuel (« J'ai exporté » / « Choisir le fichier… ») au moindre accroc.
/// </summary>
public static class BrowserExportPilot
{
    // Export button labels, FR + EN, both the first « Exporter » and the dialog's confirm button carry one of these.
    private static readonly string[] ExportLabels =
        ["Exporter les mots de passe", "Export passwords", "Exporter", "Export"];

    private const string BrowserWindowClass = "Chrome_WidgetWin_1"; // Chrome and Edge both use it

    /// <summary>Runs on a background thread (UIA is blocking). Never throws.</summary>
    public static ExportPilotResult Run(BrowserKind kind)
    {
        if (kind is not (BrowserKind.Chrome or BrowserKind.Edge)) return ExportPilotResult.BrowserNotFound;
        var exe = BrowserPasswordService.Executable(kind);
        if (exe is null) return ExportPilotResult.BrowserNotFound;

        var url = kind == BrowserKind.Chrome ? "chrome://password-manager/settings" : "edge://settings/passwords";
        try
        {
            Process.Start(new ProcessStartInfo(exe, url) { UseShellExecute = true });
        }
        catch
        {
            return ExportPilotResult.BrowserNotFound;
        }

        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(12);
            // 1) Open the export, 2) confirm it in the dialog that follows; then Windows asks the user to confirm.
            var opened = TryClickExport(deadline);
            if (!opened) return ExportPilotResult.OpenedManual;
            TryClickExport(DateTime.UtcNow + TimeSpan.FromSeconds(5)); // confirm dialog; best effort
            return ExportPilotResult.Triggered;
        }
        catch
        {
            return ExportPilotResult.OpenedManual;
        }
    }

    /// <summary>Polls the open browser windows until an « Exporter » button can be invoked, or the deadline passes.</summary>
    private static bool TryClickExport(DateTime deadline)
    {
        while (DateTime.UtcNow < deadline)
        {
            foreach (var window in BrowserWindows())
            {
                var button = FindExportButton(window);
                if (button is not null && Invoke(button)) return true;
            }
            Thread.Sleep(400);
        }
        return false;
    }

    private static IEnumerable<AutomationElement> BrowserWindows()
    {
        AutomationElementCollection windows;
        try
        {
            windows = AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ClassNameProperty, BrowserWindowClass));
        }
        catch
        {
            yield break;
        }
        foreach (AutomationElement w in windows) yield return w;
    }

    /// <summary>Bounded breadth-first walk for a Button whose name matches an export label. Capped so it never hangs.</summary>
    private static AutomationElement? FindExportButton(AutomationElement root)
    {
        try
        {
            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<AutomationElement>();
            queue.Enqueue(root);
            var budget = 4000; // plenty for a browser WebUI, but bounded against a runaway tree
            while (queue.Count > 0 && budget-- > 0)
            {
                var node = queue.Dequeue();
                string name;
                bool isButton;
                try
                {
                    name = node.Current.Name ?? "";
                    isButton = node.Current.ControlType == ControlType.Button;
                }
                catch
                {
                    continue; // element went away mid-walk
                }
                if (isButton && ExportLabels.Any(l => name.Contains(l, StringComparison.OrdinalIgnoreCase)))
                    return node;
                try
                {
                    for (var child = walker.GetFirstChild(node); child is not null; child = walker.GetNextSibling(child))
                        queue.Enqueue(child);
                }
                catch
                {
                    // unreadable subtree: skip it
                }
            }
        }
        catch
        {
            // any UIA failure: fall back to the manual flow
        }
        return null;
    }

    private static bool Invoke(AutomationElement button)
    {
        try
        {
            if (button.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            {
                ((InvokePattern)pattern).Invoke();
                return true;
            }
        }
        catch
        {
            // not invokable right now
        }
        return false;
    }
}
