using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using HostsManager.Services;
using HostsManager.ViewModels;
using HostsManager.Views;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace HostsManager;

public partial class MainWindow : Window
{
    private void OnBrowserProfiles(object sender, RoutedEventArgs e)
    {
        var dialog = new BrowserProfilesDialog { Owner = this };
        ThemeManager.Track(dialog);
        dialog.ShowDialog();
    }
    private readonly MainViewModel _vm;
    private readonly BrowserPreviewService _browserPreview = new();
    private BrowserPreviewSession? _browserSession;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();

        PrivilegeText.Text = ProcessPrivileges.IsAdministrator
            ? "Administrator · restart normally"
            : "Elevates on save";

        _vm = vm;
        DataContext = vm;
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Find,
            (_, _) => SearchBox.Focus()));

        ThemeManager.Track(this);

        vm.RequestAddEntry = ShowAddEntryDialog;
        vm.RequestEditEntry = entry =>
        {
            var dialog = new AddEntryDialog(entry.Line) { Owner = this };
            ThemeManager.Track(dialog);
            return dialog.ShowDialog() == true ? dialog.Result : null;
        };
        vm.RequestHostsFile = ChooseHostsFile;
        vm.ShowBackups = ShowBackupsDialog;
        vm.ShowGroups = ShowGroupsDialog;
        vm.ShowEnvironments = () => ShowSwitch(false);
        vm.ReviewChanges = doc =>
        {
            var dialog = new ChangeReviewDialog(doc) { Owner = this };
            ThemeManager.Track(dialog);
            return dialog.ShowDialog() == true;
        };
        vm.Confirm = (title, message) =>
            MessageBox.Show(this, message, title, MessageBoxButton.OKCancel, MessageBoxImage.Question)
            == MessageBoxResult.OK;
        vm.ShowError = (title, message) =>
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        vm.RequestOpenIsolatedBrowser = OpenIsolatedBrowser;
        vm.EndBrowserPreview = EndBrowserPreview;

        Loaded += (_, _) => vm.Initialize();
    }

    private void OpenIsolatedBrowser(IReadOnlyList<EntryViewModel> entries)
    {
        try
        {
            var browsers = _browserPreview.FindInstalledBrowsers();
            if (browsers.Count == 0)
            {
                MessageBox.Show(this, "Install Microsoft Edge or Google Chrome to use an isolated preview.",
                    "No supported browser found", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var preferences = BrowserPreviewPreferences.Current;
            var dialog = new BrowserPreviewDialog(
                entries.Select(entry => entry.Line).ToArray(), browsers, preferences.LastUsedFlags)
            {
                Owner = this,
            };
            ThemeManager.Track(dialog);
            if (dialog.ShowDialog() != true) return;

            var flags = dialog.AdditionalFlags;
            var session = _browserPreview.Launch(
                dialog.SelectedBrowser, dialog.Overrides, dialog.SelectedStartUris, flags, dialog.Appearance);
            preferences.RememberFlags(flags);
            _browserSession = session;
            _vm.SetBrowserPreview(session.Description, session.Color);

            session.Ended += () => Dispatcher.InvokeAsync(() =>
            {
                ClearBrowserSession(session);
            });
            if (session.IsEnded) ClearBrowserSession(session);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open isolated browser",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void EndBrowserPreview()
    {
        if (_browserSession is null)
        {
            _vm.ClearBrowserPreview();
            return;
        }

        if (_browserSession.IsEnded)
        {
            ClearBrowserSession(_browserSession);
            return;
        }

        if (!_browserSession.RequestClose())
            MessageBox.Show(this, "Close the isolated browser windows to end the preview.",
                "Preview still running", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ClearBrowserSession(BrowserPreviewSession session)
    {
        if (ReferenceEquals(_browserSession, session))
        {
            _browserSession = null;
            _vm.ClearBrowserPreview();
        }

        session.Dispose();
    }

    private AddEntryRequest? ShowAddEntryDialog()
    {
        var dialog = new AddEntryDialog { Owner = this };
        ThemeManager.Track(dialog);
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private string? ChooseHostsFile(string title)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "Hosts files|hosts;*.hosts;*.txt|All files|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void OnAbout(object sender, RoutedEventArgs e) => ShowAbout();

    /// <summary>
    /// Opens the overflow menu under the button. PlacementTarget has to be set by hand
    /// because a left-click open skips the plumbing ContextMenuService does on right-click.
    /// </summary>
    private void OnResolveDuplicates(object sender, RoutedEventArgs e)
    {
        var dialog = new DuplicateDialog(_vm) { Owner = this };
        ThemeManager.Track(dialog);
        dialog.ShowDialog();
    }

    private void OnEnvironment(object sender, RoutedEventArgs e) => ShowSwitch(false);
    private void OnTemporary(object sender, RoutedEventArgs e) => ShowSwitch(true);
    private async void OnEndTemporary(object sender, RoutedEventArgs e) => await _vm.EndTemporaryAsync();

    private async void ShowSwitch(bool temporary)
    {
        if (!_vm.IsAvailable || _vm.Writer.Document is not { } doc) return;
        if (_vm.IsDirty || _vm.HasExternalChange)
        {
            _vm.ShowError?.Invoke("Review changes first", "Save or revert pending edits and reload any outside changes first.");
            return;
        }
        try
        {
            var dialog = new SwitchDialog(_vm, temporary) { Owner = this };
            ThemeManager.Track(dialog);
            if (dialog.ShowDialog() != true) return;
            if (temporary) await _vm.StartTemporaryAsync(dialog.Plan.Select(c => c.Line).ToArray(), dialog.Until);
            else await _vm.ApplyEnvironmentAsync(dialog.Plan, dialog.TargetName);
        }
        catch (Exception ex) { _vm.ShowError?.Invoke("Could not switch mappings", ex.Message); }
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (MoreButton.ContextMenu is not { } menu) return;

        menu.DataContext = _vm;
        menu.PlacementTarget = MoreButton;
        menu.IsOpen = true;
    }

    /// <summary>Also called from the tray's "About" item, which has no dialog owner of its own.</summary>
    public void ShowAbout()
    {
        var dialog = new AboutDialog(_vm.Writer.Backups.Directory) { Owner = this };
        ThemeManager.Track(dialog);
        dialog.ShowDialog();
    }

    private void ShowBackupsDialog()
    {
        var dialog = new BackupsDialog(_vm) { Owner = this };
        ThemeManager.Track(dialog);
        dialog.ShowDialog();

        _vm.RaiseAll();
    }

    private void ShowGroupsDialog()
    {
        var dialog = new GroupsDialog(_vm, _vm.SelectedEntries) { Owner = this };
        ThemeManager.Track(dialog);
        dialog.ShowDialog();
    }

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var selected = EntryGrid.SelectedItems.OfType<EntryViewModel>().ToHashSet();
        vm.SetSelectedEntries(EntryGrid.Items.OfType<EntryViewModel>().Where(selected.Contains));
    }

    private void OnPreviewStatusUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is TextBlock { IsLoaded: true } status
            && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnEntryGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = ItemsControl.ContainerFromElement(
            EntryGrid, e.OriginalSource as DependencyObject) as DataGridRow;
        if (row is null || row.IsSelected) return;

        EntryGrid.SelectedItems.Clear();
        row.IsSelected = true;
        EntryGrid.SelectedItem = row.Item;
    }

    private void OnEntryGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (EntryGrid.ContextMenu is { } menu) menu.DataContext = _vm;
    }

    /// <summary>Set once so the tray's Exit can close the window for real.</summary>
    public TrayIcon? TrayIcon { get; set; }

    private bool _exiting;
    private bool _hintShown;

    /// <summary>
    /// Asks about unsaved work before a genuine exit. Called by the tray's Exit item,
    /// which is the only path that actually ends the process.
    /// </summary>
    public bool ConfirmExit()
    {
        if (!_vm.IsAvailable) return false;
        // OnClosing keys its hide-to-tray branch off this flag, so it has to be set on
        // every path that goes on to exit — including the clean one that returns early.
        _exiting = true;

        if (!_vm.IsDirty) return true;

        var answer = MessageBox.Show(this,
            $"{_vm.PendingText} will be lost. Exit anyway?",
            "Unsaved changes", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

        if (answer == MessageBoxResult.OK) return true;

        // Backing out of the exit puts the window back to hiding on close.
        _exiting = false;
        return false;
    }

    /// <summary>
    /// Closing hides to the tray rather than quitting. Nothing is lost by hiding, so
    /// unlike a real exit this deliberately doesn't interrogate the user about pending
    /// changes — they are still there when the window comes back.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_exiting)
        {
            _browserPreview.Dispose();
            _vm.Dispose();
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        Hide();

        if (!_hintShown)
        {
            _hintShown = true;
            TrayIcon?.ShowMessage("Still running",
                "Hosts manager is in the notification area. Right-click its icon to toggle a domain or exit.");
        }
    }
}
