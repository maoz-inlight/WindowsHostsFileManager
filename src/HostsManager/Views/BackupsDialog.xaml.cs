using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using HostsManager.Core;
using HostsManager.ViewModels;

namespace HostsManager.Views;

public partial class BackupsDialog : Window
{
    private readonly HostsFileWriter _writer;
    private readonly MainViewModel _viewModel;
    private bool _restoring;

    public BackupsDialog(MainViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _writer = viewModel.Writer;
        LegacyNotice.Text = $"Backups belong to this target only. Earlier unscoped backups remain in {_writer.Backups.RootDirectory}. " +
            "Their target is unknown; inspect them before using Import entries.";
        ManualCommand.Text = $"copy /Y \"{_writer.Backups.OriginalPath}\" \"{_writer.HostsPath}\"";

        Closing += (_, e) => e.Cancel = _restoring;
        Loaded += async (_, _) => await RefreshAsync();
    }

    private sealed record Row(BackupEntry Entry, string When, string Reason, string EntryCount, string Size, string Intact);

    private async Task RefreshAsync()
    {
        try
        {
            BackupGrid.ItemsSource = await Task.Run(() => _writer.Backups.List().Select(b => new Row(
                b,
                b.IsOriginal ? "Original" : b.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                b.Reason,
                b.EntryCount > 0 ? b.EntryCount.ToString() : "—",
                $"{b.Bytes:N0} B",
                !b.HasRecordedHash ? "Unknown" : _writer.Backups.Verify(b) ? "Yes" : "No")).ToList());
        }
        catch (Exception ex)
        {
            if (IsVisible) MessageBox.Show(this, ex.Message, "Could not list backups", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RestoreButton.IsEnabled = BackupGrid.SelectedItem is Row { Intact: "Yes" } row && _writer.Backups.CanRestore(row.Entry);

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.IsAvailable || BackupGrid.SelectedItem is not Row { Intact: "Yes" } row ||
            !_writer.Backups.CanRestore(row.Entry)) return;

        var warning = _viewModel.IsDirty
            ? $"Restoring will discard your unsaved edits ({_viewModel.PendingText}). Cancel to save them first.\n\n"
            : "";
        var answer = MessageBox.Show(this,
            warning + $"Replace the current hosts file with this backup?\n\n{row.When} — {row.Reason}\n\n" +
            "The file currently on disk will be backed up first.",
            "Restore backup", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);

        if (answer != MessageBoxResult.OK) return;

        try
        {
            _restoring = true;
            RestoreButton.Content = "Restoring…";
            ((UIElement)Content).IsEnabled = false;
            var result = await _viewModel.RestoreAsync(row.Entry);
            await RefreshAsync();

            MessageBox.Show(this, result.Message, "Restored", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Restore failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _restoring = false;
            ((UIElement)Content).IsEnabled = true;
            RestoreButton.Content = "Restore selected";
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
        => OpenFolder(_writer.Backups.Directory);

    private void OnOpenLegacyFolder(object sender, RoutedEventArgs e)
        => OpenFolder(_writer.Backups.RootDirectory);

    private void OpenFolder(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open the folder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
