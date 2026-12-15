using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using HostsManager.Core;
using HostsManager.Services;

namespace HostsManager.ViewModels;

public sealed record AddEntryRequest(string Ip, IReadOnlyList<string> Hostnames, string? Comment);

public sealed record GroupSummary(string Name, int EntryCount, int EnabledCount)
{
    public string CountText => EntryCount == 1 ? "1 entry" : $"{EntryCount} entries";
    public string StatusText => EnabledCount switch
    {
        0 => "Disabled",
        _ when EnabledCount == EntryCount => "Enabled",
        _ => $"Mixed · {EnabledCount} enabled",
    };
}

public enum EntryFilter { All, Loopback, Problems }

public sealed partial class MainViewModel : Observable, IDisposable
{
    public const string AllGroupsLabel = "All groups";
    public const string UngroupedLabel = "Ungrouped";

    private readonly HostsFileWriter _writer;
    private EditHistory? _history;
    private FileSystemWatcher? _watcher;

    private string _search = "";
    private EntryFilter _filter = EntryFilter.All;
    private string _statusMessage = "";
    private bool _hasExternalChange;

    public MainViewModel(HostsFileWriter writer)
    {
        _writer = writer;

        Entries = new ObservableCollection<EntryViewModel>();
        GroupOptions = new ObservableCollection<string> { AllGroupsLabel, UngroupedLabel };
        EntriesView = CollectionViewSource.GetDefaultView(Entries);
        EntriesView.Filter = o => Matches((EntryViewModel)o);

        AddCommand = new RelayCommand(Add, () => IsAvailable);
        EditCommand = new RelayCommand(Edit, () => IsAvailable && SelectedEntry is { CanToggle: true });
        DeleteCommand = new RelayCommand(Delete, () => IsAvailable &&
            (SelectedEntries.Count + _invalidSelectionCount > 1
                ? SelectedEntries.Any(e => e.CanToggle)
                : SelectedEntry is { IsReadOnly: false }));
        ReloadCommand = new RelayCommand(ReloadWithConfirmation, () => IsAvailable);
        SaveCommand = new RelayCommand(Save, () => IsAvailable && IsDirty);
        UndoCommand = new RelayCommand(() => NavigateHistory(false), () => IsAvailable && _history?.CanUndo == true);
        RedoCommand = new RelayCommand(() => NavigateHistory(true), () => IsAvailable && _history?.CanRedo == true);
        EnableSelectedCommand = new RelayCommand(() => SetSelection(true), () => IsAvailable && SelectedEntries.Any(e => e.CanToggle && !e.IsEnabled));
        DisableSelectedCommand = new RelayCommand(() => SetSelection(false), () => IsAvailable && SelectedEntries.Any(e => e.CanToggle && e.IsEnabled));
        RevertCommand = new RelayCommand(RevertWithConfirmation, () => IsAvailable && IsDirty);
        FlushDnsCommand = new RelayCommand(FlushDns, () => IsAvailable);
        BackupsCommand = new RelayCommand(() => ShowBackups?.Invoke());
        ImportCommand = new RelayCommand(ImportEntries);
        MergeCommand = new RelayCommand(MergeEntries);
        GroupsCommand = new RelayCommand(() => ShowGroups?.Invoke());
        ToggleCommand = new RelayCommand(ToggleSelected, () => IsAvailable && SelectedEntry is { CanToggle: true });
        ShowProblemsCommand = new RelayCommand(ShowProblems);
        DeleteRowCommand = new RelayCommand(o => DeleteEntry(o as EntryViewModel));
        OpenIsolatedBrowserCommand = new RelayCommand(OpenIsolatedBrowser, () => IsAvailable && CanOpenIsolatedBrowser());
        EndBrowserPreviewCommand = new RelayCommand(() => EndBrowserPreview?.Invoke(),
            () => IsBrowserPreviewActive);
    }

    // ---- host-supplied dialogs -------------------------------------------

    public Func<AddEntryRequest?>? RequestAddEntry { get; set; }
    public Func<EntryViewModel, AddEntryRequest?>? RequestEditEntry { get; set; }
    public Func<string, string?>? RequestHostsFile { get; set; }
    public Action? ShowBackups { get; set; }
    public Action? ShowGroups { get; set; }
    public Func<HostsDocument, bool>? ReviewChanges { get; set; }
    public Func<string, string, bool>? Confirm { get; set; }
    public Action<string, string>? ShowError { get; set; }
    public Action<IReadOnlyList<EntryViewModel>>? RequestOpenIsolatedBrowser { get; set; }
    public Action? EndBrowserPreview { get; set; }

    // ---- state ------------------------------------------------------------

    public ObservableCollection<EntryViewModel> Entries { get; }
    public ObservableCollection<string> GroupOptions { get; }
    public ICollectionView EntriesView { get; }

    public HostsFileWriter Writer => _writer;

    public RelayCommand AddCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ReloadCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand RedoCommand { get; }
    public RelayCommand EnableSelectedCommand { get; }
    public RelayCommand DisableSelectedCommand { get; }
    public RelayCommand RevertCommand { get; }
    public RelayCommand FlushDnsCommand { get; }
    public RelayCommand BackupsCommand { get; }
    public RelayCommand ImportCommand { get; }
    public RelayCommand MergeCommand { get; }
    public RelayCommand GroupsCommand { get; }
    public RelayCommand ToggleCommand { get; }
    public RelayCommand ShowProblemsCommand { get; }
    public RelayCommand OpenIsolatedBrowserCommand { get; }
    public RelayCommand EndBrowserPreviewCommand { get; }

    /// <summary>
    /// Deletes a specific row directly, without requiring it to be selected first. The
    /// warning icon on an unparseable row uses this, so a flagged line is one click from
    /// being removed rather than select-then-find-the-toolbar-button.
    /// </summary>
    public RelayCommand DeleteRowCommand { get; }

    private EntryViewModel? _selectedEntry;
    public EntryViewModel? SelectedEntry
    {
        get => _selectedEntry;
        set => Set(ref _selectedEntry, value);
    }

    private IReadOnlyList<EntryViewModel> _selectedEntries = Array.Empty<EntryViewModel>();
    private int _invalidSelectionCount;
    public IReadOnlyList<EntryViewModel> SelectedEntries => _selectedEntries;

    public string OpenIsolatedBrowserText => SelectedEntries.Count switch
    {
        > 1 => $"Open {SelectedEntries.Count} entries in isolation…",
        _ => "Open selected in isolation…",
    };

    public void SetSelectedEntries(IEnumerable<EntryViewModel> entries)
    {
        var previousStatus = PreviewToolbarStatus;
        var selection = entries.Distinct().ToArray();
        _selectedEntries = selection.Where(entry => entry.Line.IsEntry).ToArray();
        _invalidSelectionCount = selection.Length - _selectedEntries.Count;
        Raise(nameof(SelectedEntries));
        Raise(nameof(OpenIsolatedBrowserText));
        if (PreviewToolbarStatus != previousStatus) Raise(nameof(PreviewToolbarStatus));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public string PreviewToolbarStatus
    {
        get
        {
            if (IsBrowserPreviewActive) return "Preview running";
            if (SelectedEntries.Count == 0)
                return _invalidSelectionCount == 0 ? "Select entries to preview" : "Select a valid entry to preview";

            var selected = SelectedEntries.Count == 1 ? "1 entry selected" : $"{SelectedEntries.Count} entries selected";
            return _invalidSelectionCount == 0 ? selected : $"{selected} · {_invalidSelectionCount} invalid skipped";
        }
    }

    private bool _isBrowserPreviewActive;
    public bool IsBrowserPreviewActive
    {
        get => _isBrowserPreviewActive;
        private set
        {
            if (!Set(ref _isBrowserPreviewActive, value)) return;
            Raise(nameof(PreviewToolbarStatus));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _browserPreviewText = "";
    private string _browserPreviewColor = "#808080";
    public string BrowserPreviewColor
    {
        get => _browserPreviewColor;
        private set => Set(ref _browserPreviewColor, value);
    }
    private string _browserPreviewColorLabel = "Browser default";
    public string BrowserPreviewColorLabel
    {
        get => _browserPreviewColorLabel;
        private set => Set(ref _browserPreviewColorLabel, value);
    }
    public string BrowserPreviewText
    {
        get => _browserPreviewText;
        private set => Set(ref _browserPreviewText, value);
    }

    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) EntriesView.Refresh(); }
    }

    public EntryFilter Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) EntriesView.Refresh(); }
    }

    private void ShowProblems()
    {
        Search = "";
        SelectedGroup = AllGroupsLabel;
        Filter = EntryFilter.Problems;
    }

    private string _selectedGroup = AllGroupsLabel;
    public string SelectedGroup
    {
        get => _selectedGroup;
        set { if (Set(ref _selectedGroup, value ?? AllGroupsLabel)) EntriesView.Refresh(); }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => Set(ref _statusMessage, value);
    }

    public bool HasExternalChange
    {
        get => _hasExternalChange;
        private set => Set(ref _hasExternalChange, value);
    }

    public bool IsDirty => _writer.Document?.IsDirty ?? false;

    public int PendingCount => _writer.Document?.ModifiedCount ?? 0;

    public string PendingText => PendingCount switch
    {
        0 => "No unsaved changes",
        1 => "1 unsaved change",
        _ => $"{PendingCount} unsaved changes",
    };

    public int UnparseableCount => _writer.Document?.UnparseableLines.Count() ?? 0;

    public int ShadowedCount => _writer.Document?.FindShadowedEntries().Count ?? 0;

    public bool HasProblems => UnparseableCount > 0 || ShadowedCount > 0;
    public bool HasDuplicates => ShadowedCount > 0;

    public string ProblemText
    {
        get
        {
            var parts = new List<string>();
            if (UnparseableCount > 0)
                parts.Add(UnparseableCount == 1 ? "1 unparseable line" : $"{UnparseableCount} unparseable lines");
            if (ShadowedCount > 0)
                parts.Add(ShadowedCount == 1 ? "1 row with duplicate names" : $"{ShadowedCount} rows with duplicate names");
            return string.Join(" · ", parts);
        }
    }

    public string HostsPath => _writer.HostsPath;

    public string FormatText => _writer.Document?.Format.Describe() ?? "";

    public string CountsText
    {
        get
        {
            var doc = _writer.Document;
            if (doc is null) return "";

            var active = doc.Entries.Count(e => e.IsEnabled);
            var disabled = doc.Entries.Count(e => !e.IsEnabled);
            return $"{active} active · {disabled} disabled";
        }
    }

    public string BackupText
    {
        get
        {
            var latest = _writer.Backups.List().FirstOrDefault();
            return latest is null ? "No backups yet" : $"Last backup {latest.Timestamp:HH:mm}";
        }
    }

    // ---- operations -------------------------------------------------------

    private bool CanOpenIsolatedBrowser() => !IsBrowserPreviewActive && SelectedEntries.Count > 0;

    private void OpenIsolatedBrowser()
    {
        if (CanOpenIsolatedBrowser())
            RequestOpenIsolatedBrowser?.Invoke(SelectedEntries);
    }

    public void SetBrowserPreview(string description, string? color = null)
    {
        var appearance = new BrowserPreviewAppearance(null, color).Normalize();
        BrowserPreviewColor = appearance.Color ?? "#808080";
        BrowserPreviewColorLabel = appearance.ColorLabel;
        BrowserPreviewText = description;
        IsBrowserPreviewActive = true;
    }

    public void ClearBrowserPreview()
    {
        IsBrowserPreviewActive = false;
        BrowserPreviewText = "";
        BrowserPreviewColor = "#808080";
        BrowserPreviewColorLabel = "Browser default";
    }

    public void Initialize()
    {
        Reload(discardChanges: true);

        if (_writer.BackupWarning is not null)
            ShowError?.Invoke("Backups unavailable", _writer.BackupWarning + "\n\nSaving is disabled until this is fixed.");

        StartWatching();
        RecoverSession();
    }

    /// <summary>
    /// Reload re-reads the file and throws away anything pending. Every other
    /// destructive action here takes a backup or asks first, so this one asks too.
    /// </summary>
    private void ReloadWithConfirmation()
    {
        if (IsDirty && Confirm?.Invoke("Discard changes?",
                $"{PendingText} will be lost. Reload from the file on disk anyway?") != true) return;

        Reload(discardChanges: true);
    }

    private void RevertWithConfirmation()
    {
        if (IsDirty && Confirm?.Invoke("Revert changes?",
                $"{PendingText} will be discarded. Revert to the file on disk?") != true) return;

        Reload(discardChanges: true);
    }

    public void Reload(bool discardChanges)
    {
        if (!discardChanges && IsDirty) return;

        try
        {
            var doc = _writer.Load();
            _history = new EditHistory(doc);
            RebuildRows(doc);

            HasExternalChange = false;
            StatusMessage = "";
            RaiseAll();
        }
        catch (Exception ex)
        {
            ShowError?.Invoke("Could not read the hosts file", ex.Message);
        }
    }

    private void ImportEntries()
    {
        var path = RequestHostsFile?.Invoke("Import hosts entries");
        if (path is null) return;

        var doc = _writer.Document;
        if (doc is null) return;

        try
        {
            var import = HostsImportReader.Read(path);
            if (import.Entries.Count == 0)
            {
                ShowError?.Invoke("Nothing to import",
                    $"{Path.GetFileName(path)} does not contain any valid editable hosts entries.");
                return;
            }

            var currentCount = doc.Entries.Count(line => !line.IsReadOnly);
            var ignored = DescribeIgnored(import);
            var message =
                $"Replace {Count(currentCount, "editable entry", "editable entries")} with " +
                $"{Count(import.Entries.Count, "entry", "entries")} from {Path.GetFileName(path)}?\n\n" +
                "Comments, unparseable text, and Docker/Tailscale blocks in the current file are preserved. " +
                "The imported changes remain pending until you click Save." + ignored;

            if (Confirm?.Invoke("Import entries", message) != true) return;

            doc.ReplaceUserEntries(import.Entries);
            _history?.Record();
            RebuildRows(doc);
            StatusMessage = $"Imported {Count(import.Entries.Count, "entry", "entries")}.";
            RaiseAll();
        }
        catch (Exception ex)
        {
            ShowError?.Invoke("Could not import that file", ex.Message);
        }
    }

    private void MergeEntries()
    {
        var path = RequestHostsFile?.Invoke("Merge hosts entries");
        if (path is null) return;

        var doc = _writer.Document;
        if (doc is null) return;

        try
        {
            var import = HostsImportReader.Read(path);
            if (import.Entries.Count == 0)
            {
                ShowError?.Invoke("Nothing to merge",
                    $"{Path.GetFileName(path)} does not contain any valid editable hosts entries.");
                return;
            }

            var ignored = DescribeIgnored(import);
            var message =
                $"Merge {Count(import.Entries.Count, "entry", "entries")} from {Path.GetFileName(path)}?\n\n" +
                "Hostnames already present in the current file are skipped, including disabled entries. " +
                "New mappings remain pending until you click Save." + ignored;

            if (Confirm?.Invoke("Merge entries", message) != true) return;

            var result = doc.MergeEntries(import.Entries);
            _history?.Record();
            RebuildRows(doc);
            StatusMessage = result.AddedHostnames == 0
                ? $"Nothing merged; {Count(result.SkippedDuplicateHostnames, "hostname was", "hostnames were")} already present."
                : $"Merged {Count(result.AddedHostnames, "hostname", "hostnames")}; " +
                  $"skipped {Count(result.SkippedDuplicateHostnames, "duplicate", "duplicates")}.";
            RaiseAll();
        }
        catch (Exception ex)
        {
            ShowError?.Invoke("Could not merge that file", ex.Message);
        }
    }

    private static string DescribeIgnored(HostsImportFile import)
    {
        var ignored = new List<string>();
        if (import.UnparseableLineCount > 0)
            ignored.Add(Count(import.UnparseableLineCount, "unparseable line", "unparseable lines"));
        if (import.ManagedEntryCount > 0)
            ignored.Add(Count(import.ManagedEntryCount, "tool-managed entry", "tool-managed entries"));

        return ignored.Count == 0
            ? ""
            : $"\n\nThe source file's {string.Join(" and ", ignored)} will be ignored.";
    }

    private static string Count(int value, string singular, string plural) =>
        $"{value} {(value == 1 ? singular : plural)}";

    private void Add()
    {
        var request = RequestAddEntry?.Invoke();
        if (request is null) return;

        var doc = _writer.Document;
        if (doc is null) return;

        try
        {
            var line = doc.AddEntry(request.Ip, request.Hostnames, request.Comment);
            var vm = new EntryViewModel(line, doc, OnDocumentChanged);

            var index = doc.Lines.Take(doc.Lines.ToList().IndexOf(line)).Count(l => l.IsEntry || l.Kind == LineKind.Unparseable);
            Entries.Insert(Math.Clamp(index, 0, Entries.Count), vm);

            SelectedEntry = vm;
            OnDocumentChanged();
        }
        catch (ArgumentException ex)
        {
            ShowError?.Invoke("Could not add that entry", ex.Message);
        }
    }

    private void Edit()
    {
        var entry = SelectedEntry;
        var doc = _writer.Document;
        if (entry is not { CanToggle: true } || doc is null) return;
        var request = RequestEditEntry?.Invoke(entry);
        if (request is null) return;
        try
        {
            doc.EditEntry(entry.Line, request.Ip, request.Hostnames, request.Comment);
            OnDocumentChanged();
        }
        catch (ArgumentException ex)
        {
            ShowError?.Invoke("Could not edit that entry", ex.Message);
        }
    }

    private void NavigateHistory(bool redo)
    {
        if (!IsAvailable || _history == null || _writer.Document is not { } doc) return;
        if (redo) _history.Redo();
        else _history.Undo();
        RebuildRows(doc);
        StatusMessage = redo ? "Change redone." : "Change undone.";
        RaiseAll();
    }

    private void SetSelection(bool enabled)
    {
        if (!IsAvailable || _writer.Document is not { } doc) return;
        var changed = doc.SetEntriesEnabled(SelectedEntries.Where(e => e.CanToggle).Select(e => e.Line), enabled);
        StatusMessage = $"{(enabled ? "Enabled" : "Disabled")} {Count(changed, "entry", "entries")}.";
        OnDocumentChanged();
    }

    public void ResolveDuplicate(DuplicateMapping duplicate, HostsLine keep)
    {
        if (!IsAvailable || _writer.Document is not { } doc) return;
        doc.ResolveDuplicate(duplicate, keep);
        StatusMessage = $"Kept {duplicate.Host} on {keep.Ip}.";
        OnDocumentChanged();
        if (!HasProblems && Filter == EntryFilter.Problems) Filter = EntryFilter.All;
    }

    private void Delete()
    {
        if (SelectedEntries.Count + _invalidSelectionCount <= 1)
        {
            DeleteEntry(SelectedEntry);
            return;
        }
        var targets = SelectedEntries.Where(e => e.CanToggle).Select(e => e.Line).ToArray();
        if (targets.Length == 0 || _writer.Document is not { } doc) return;
        if (Confirm?.Invoke("Delete selected entries",
            $"Delete {Count(targets.Length, "editable entry", "editable entries")}? Managed and invalid lines will be left alone.") != true) return;
        doc.RemoveEntries(targets);
        _history?.Record();
        RebuildRows(doc);
        StatusMessage = $"Deleted {Count(targets.Length, "entry", "entries")}.";
        RaiseAll();
    }

    private void DeleteEntry(EntryViewModel? entry)
    {
        var doc = _writer.Document;
        if (entry is null || doc is null || entry.IsReadOnly) return;

        var what = entry.IsUnparseable
            ? $"Delete the unparseable text on line {entry.Line.LineNumber}?"
            : $"Delete {entry.Domain}?";

        if (Confirm?.Invoke("Delete entry", what + "\n\nA backup is taken before the file is saved.") != true) return;

        doc.Remove(entry.Line);
        Entries.Remove(entry);
        OnDocumentChanged();
    }

    private void ToggleSelected()
    {
        if (SelectedEntry is { CanToggle: true } entry) entry.IsEnabled = !entry.IsEnabled;
    }

    private bool _isAvailable = true;
    private bool _pendingFileCheck;
    public bool IsAvailable
    {
        get => _isAvailable && _session == null;
        private set
        {
            if (!Set(ref _isAvailable, value)) return;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            if (value && _pendingFileCheck) CheckFileChange();
        }
    }

    public async Task<SaveResult> SaveAsync(string reason)
    {
        if (!IsAvailable) throw new InvalidOperationException("A file operation is already running.");
        IsAvailable = false;
        StatusMessage = "Saving…";
        try
        {
            var result = await Task.Run(() => _writer.Save(reason));
            _history = new EditHistory(_writer.Document!);
            HasExternalChange = false;
            RefreshRows();
            StatusMessage = result.Message;
            return result;
        }
        catch
        {
            StatusMessage = "";
            throw;
        }
        finally { IsAvailable = true; }
    }

    public async Task<SaveResult> RestoreAsync(BackupEntry backup)
    {
        if (!IsAvailable) throw new InvalidOperationException("A file operation is already running.");
        IsAvailable = false;
        try
        {
            var result = await Task.Run(() => _writer.Restore(backup));
            _history = new EditHistory(_writer.Document!);
            RebuildRows(_writer.Document!);
            HasExternalChange = false;
            StatusMessage = result.Message;
            RaiseAll();
            return result;
        }
        finally { IsAvailable = true; }
    }

    private async void Save()
    {
        try
        {
            if (_writer.Document is not { IsDirty: true } doc || ReviewChanges?.Invoke(doc) != true) return;
            var reason = PendingCount == 1 ? "1 change" : $"{PendingCount} changes";
            await SaveAsync(reason);
        }
        catch (HostsDriftException ex)
        {
            HasExternalChange = true;
            ShowError?.Invoke("The file changed on disk", ex.Message);
        }
        catch (HostsVerificationException ex)
        {
            ShowError?.Invoke("Save cancelled by the safety check",
                "The file was not modified.\n\n" + ex.Message);
        }
        catch (Exception ex)
        {
            ShowError?.Invoke("Could not save the hosts file", ex.Message);
        }
    }

    private async void FlushDns()
    {
        var (success, message) = await DnsFlusher.FlushAsync();
        StatusMessage = message;
        if (!success) ShowError?.Invoke("Could not flush DNS", message);
    }

    private void OnDocumentChanged()
    {
        _history?.Record();
        var shadowed = _writer.Document?.FindShadowedEntries().ToHashSet() ?? new HashSet<HostsLine>();
        foreach (var entry in Entries)
        {
            entry.IsShadowed = shadowed.Contains(entry.Line);
            entry.Refresh();
        }
        RefreshGroupOptions();
        RaiseAll();
        EntriesView.Refresh();
    }

    public IReadOnlyList<GroupSummary> GetGroupSummaries()
    {
        var doc = _writer.Document;
        if (doc is null) return Array.Empty<GroupSummary>();

        return doc.Entries
            .Where(line => !line.IsReadOnly && line.GroupName is not null)
            .GroupBy(line => line.GroupName!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new GroupSummary(group.First().GroupName!, group.Count(), group.Count(line => line.IsEnabled)))
            .OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void AssignEntriesToGroup(IEnumerable<EntryViewModel> entries, string groupName)
    {
        var doc = _writer.Document ?? throw new InvalidOperationException("No hosts file is loaded.");
        doc.AssignGroup(entries.Where(entry => entry.CanToggle).Select(entry => entry.Line), groupName);
        StatusMessage = $"Assigned selected entries to {HostsGroups.NormalizeName(groupName)}.";
        OnDocumentChanged();
    }

    public void RemoveEntriesFromGroups(IEnumerable<EntryViewModel> entries)
    {
        var doc = _writer.Document ?? throw new InvalidOperationException("No hosts file is loaded.");
        doc.AssignGroup(entries.Where(entry => entry.CanToggle).Select(entry => entry.Line), null);
        StatusMessage = "Removed selected entries from their groups.";
        OnDocumentChanged();
    }

    public void SetGroupEnabled(string groupName, bool enabled)
    {
        var doc = _writer.Document ?? throw new InvalidOperationException("No hosts file is loaded.");
        var changed = doc.SetGroupEnabled(groupName, enabled);
        StatusMessage = changed == 0
            ? $"{groupName} was already {(enabled ? "enabled" : "disabled")}."
            : $"{(enabled ? "Enabled" : "Disabled")} {Count(changed, "entry", "entries")} in {groupName}.";
        OnDocumentChanged();
    }

    public void RenameGroup(string currentName, string newName)
    {
        var doc = _writer.Document ?? throw new InvalidOperationException("No hosts file is loaded.");
        doc.RenameGroup(currentName, newName);
        StatusMessage = $"Renamed {currentName} to {HostsGroups.NormalizeName(newName)}.";
        OnDocumentChanged();
    }

    public void DeleteGroup(string groupName)
    {
        var doc = _writer.Document ?? throw new InvalidOperationException("No hosts file is loaded.");
        doc.DeleteGroup(groupName);
        StatusMessage = $"Deleted {groupName}; its entries are now ungrouped.";
        OnDocumentChanged();
    }

    /// <summary>Re-reads row state from the model without rebuilding the list.</summary>
    public void RefreshRows()
    {
        var shadowed = _writer.Document?.FindShadowedEntries().ToHashSet() ?? new HashSet<HostsLine>();

        foreach (var entry in Entries)
        {
            entry.IsShadowed = shadowed.Contains(entry.Line);
            entry.Refresh();
        }

        RaiseAll();
        EntriesView.Refresh();
    }

    private void RebuildRows(HostsDocument doc)
    {
        SetSelectedEntries(Array.Empty<EntryViewModel>());
        SelectedEntry = null;
        Entries.Clear();

        var shadowed = doc.FindShadowedEntries().ToHashSet();
        foreach (var line in doc.Lines.Where(line => line.IsEntry || line.Kind == LineKind.Unparseable))
        {
            Entries.Add(new EntryViewModel(line, doc, OnDocumentChanged)
            {
                IsShadowed = shadowed.Contains(line),
            });
        }

        RefreshGroupOptions();
        EntriesView.Refresh();
    }

    private void RefreshGroupOptions()
    {
        var previous = SelectedGroup;
        var groups = _writer.Document?.Groups ?? Array.Empty<string>();

        GroupOptions.Clear();
        GroupOptions.Add(AllGroupsLabel);
        GroupOptions.Add(UngroupedLabel);
        foreach (var group in groups) GroupOptions.Add(group);

        SelectedGroup = GroupOptions.FirstOrDefault(option =>
            string.Equals(option, previous, StringComparison.OrdinalIgnoreCase)) ?? AllGroupsLabel;
    }

    public void RaiseAll()
    {
        Raise(nameof(IsDirty));
        Raise(nameof(PendingCount));
        Raise(nameof(PendingText));
        Raise(nameof(UnparseableCount));
        Raise(nameof(ShadowedCount));
        Raise(nameof(HasProblems));
        Raise(nameof(HasDuplicates));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        Raise(nameof(ProblemText));
        Raise(nameof(FormatText));
        Raise(nameof(CountsText));
        Raise(nameof(BackupText));
    }

    private bool Matches(EntryViewModel entry)
    {
        if (_filter == EntryFilter.Loopback && !IsLoopback(entry.Line.Ip)) return false;
        if (_filter == EntryFilter.Problems && !entry.IsUnparseable && !entry.IsShadowed) return false;

        if (!string.Equals(_selectedGroup, AllGroupsLabel, StringComparison.Ordinal))
        {
            if (string.Equals(_selectedGroup, UngroupedLabel, StringComparison.Ordinal))
            {
                // Managed and invalid rows cannot be assigned, so they are not part of
                // the user's "Ungrouped" bucket even though they have no group metadata.
                if (entry.GroupName is not null || !entry.CanToggle) return false;
            }
            else if (!string.Equals(entry.GroupName, _selectedGroup, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(_search)) return true;

        var searchable = string.Join('\n', new[]
        {
            entry.Domain,
            entry.MapsTo,
            entry.Comment ?? "",
            entry.Source,
            entry.Group,
            entry.StatusText,
            entry.Line.Render(),
        });

        return _search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(term => searchable.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Covers ::1 and the whole 127.0.0.0/8 range, not just the literal 127.0.0.1.</summary>
    private static bool IsLoopback(string? ip) =>
        System.Net.IPAddress.TryParse(ip, out var parsed) && System.Net.IPAddress.IsLoopback(parsed);

    // ---- external change detection ---------------------------------------

    private void StartWatching()
    {
        var directory = Path.GetDirectoryName(_writer.HostsPath);
        if (directory is null || !Directory.Exists(directory)) return;

        try
        {
            _watcher = new FileSystemWatcher(directory, Path.GetFileName(_writer.HostsPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };

            _watcher.Changed += OnFileChanged;
            _watcher.Created += OnFileChanged;
            _watcher.Renamed += OnFileChanged;
        }
        catch (Exception)
        {
            // Watching is a convenience; the drift check at save time is the real guard.
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        // Our own atomic replace fires this too, so compare hashes rather than trust the event.
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(CheckFileChange);
    }

    private void CheckFileChange()
    {
        // Wait until the worker has committed the new hash before comparing it.
        _pendingFileCheck = !IsAvailable;
        if (_pendingFileCheck) return;
        try
        {
            if (_writer.HasExternalChange()) HasExternalChange = true;
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        _expiry.Stop();
        _watcher?.Dispose();
        _watcher = null;
    }
}
