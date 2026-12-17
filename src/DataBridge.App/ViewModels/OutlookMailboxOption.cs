using DataBridge.App.Infrastructure;
using DataBridge.Core;
using DataBridge.Core.Outlook;

namespace DataBridge.App.ViewModels;

/// <summary>
/// A mailbox of the Outlook profile on the backup page (2.3): a checkbox, its kind (Microsoft 365, Exchange sur site,
/// IMAP, POP, PST...) and its own content to save (mails, calendrier, contacts, autocomplétion).
/// </summary>
public sealed class OutlookMailboxOption : ObservableObject
{
    private readonly OutlookViewModel _owner;
    private bool _isSelected;
    private OutlookCategories _categories = OutlookCategories.All;
    private StoreContent? _content;
    private bool _isLoading;
    private string _loadError = "";

    public OutlookMailboxOption(StoreEntry entry, OutlookViewModel owner, bool selected)
    {
        Entry = entry;
        _owner = owner;
        _isSelected = selected;
    }

    public StoreEntry Entry { get; }
    public string Label => string.IsNullOrWhiteSpace(Entry.DisplayName) ? Entry.Description : Entry.DisplayName;
    public string Kind => Entry.Kind;
    public bool HasKind => Kind.Length > 0;
    /// <summary>Second line: address (when different from the name), default mailbox, file of a PST.</summary>
    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (Entry.Address.Length > 0 && !string.Equals(Entry.Address, Label, StringComparison.OrdinalIgnoreCase)) parts.Add(Entry.Address);
            if (Entry.IsDefault) parts.Add("boîte par défaut");
            if (Entry.FilePath.EndsWith(".pst", StringComparison.OrdinalIgnoreCase)) parts.Add(Entry.FilePath);
            return string.Join(" · ", parts);
        }
    }
    public bool HasDetail => Detail.Length > 0;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!Set(ref _isSelected, value)) return;
            _owner.ApplyMailbox();
        }
    }

    public OutlookCategories Categories => _categories;
    public bool IncludeMails { get => Has(OutlookCategories.Mails); set => Toggle(OutlookCategories.Mails, value); }
    public bool IncludeCalendar { get => Has(OutlookCategories.Calendar); set => Toggle(OutlookCategories.Calendar, value); }
    public bool IncludeContacts { get => Has(OutlookCategories.Contacts); set => Toggle(OutlookCategories.Contacts, value); }
    public bool IncludeAutocomplete { get => Has(OutlookCategories.Autocomplete); set => Toggle(OutlookCategories.Autocomplete, value); }

    // ------------------------------------------------------------ counts (read once, in the background)

    public StoreContent? Content
    {
        get => _content;
        set
        {
            _content = value;
            NotifyCounts();
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            _isLoading = value;
            NotifyCounts();
        }
    }

    public string LoadError
    {
        get => _loadError;
        set
        {
            _loadError = value;
            NotifyCounts();
        }
    }

    public string MailsText => _content is { } c ? $"{Format.Count(c.AllMails().Count())} mails" : Placeholder;
    public string CalendarText => _content is { } c ? Format.Plural(c.Events.Count, "événement", "événements") : Placeholder;
    public string ContactsText => _content is { } c ? Format.Plural(c.Contacts.Count, "contact", "contacts") : Placeholder;
    public string AutocompleteText => _content is { } c
        ? c.Autocomplete.Found ? (c.Autocomplete.Entries is { } n ? Format.Plural(n, "adresse", "adresses") : "cache trouvé") : "aucun cache"
        : Placeholder;
    private string Placeholder => _isLoading ? "lecture…" : _loadError.Length > 0 ? "illisible" : "";

    private bool Has(OutlookCategories c) => _categories.HasFlag(c);

    private void Toggle(OutlookCategories c, bool value)
    {
        _categories = value ? _categories | c : _categories & ~c;
        OnPropertyChanged(c switch
        {
            OutlookCategories.Mails => nameof(IncludeMails),
            OutlookCategories.Calendar => nameof(IncludeCalendar),
            OutlookCategories.Contacts => nameof(IncludeContacts),
            _ => nameof(IncludeAutocomplete),
        });
        _owner.ApplyMailbox();
    }

    private void NotifyCounts()
    {
        foreach (var n in new[] { nameof(MailsText), nameof(CalendarText), nameof(ContactsText), nameof(AutocompleteText), nameof(IsLoading) })
            OnPropertyChanged(n);
    }
}
