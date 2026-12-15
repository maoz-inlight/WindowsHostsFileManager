using System.IO;
using System.Windows.Threading;
using HostsManager.Core;

namespace HostsManager.ViewModels;

public sealed partial class MainViewModel
{
    public Action? ShowEnvironments { get; set; }
    private TemporarySession? _session;
    private readonly DispatcherTimer _expiry = new() { Interval = TimeSpan.FromSeconds(1) };
    private string Journal => Path.Combine(_writer.Backups.Directory, "temporary.json");
    private void ArchiveConflict()
    {
        try { File.Move(Journal, Journal + "." + Guid.NewGuid().ToString("N") + ".conflict"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public bool TemporaryActive => _session != null;
    public string TemporaryText => _session is { } session
        ? $"{session.Rows.Length} temporary · " + (session.Until is { } until ? $"Ends {until.LocalDateTime:g} or on exit" : "Ends on exit")
        : "";
    public bool CanEnd => _isAvailable && TemporaryActive;

    private void SessionChanged(TemporarySession? session)
    {
        _session = session;
        Raise(nameof(TemporaryActive));
        Raise(nameof(TemporaryText));
        Raise(nameof(IsAvailable));
        Raise(nameof(CanEnd));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void RecoverSession()
    {
        _expiry.Tick += OnExpiry;
        try
        {
            var session = TemporarySession.Read(Journal);
            if (session == null || _writer.Document == null) return;
            if (_writer.LoadedSha256 == session.Before) { File.Delete(Journal); return; }
            if (_writer.LoadedSha256 != session.Active)
            {
                ArchiveConflict();
                throw new InvalidOperationException("The hosts file changed after a temporary override. Check the mappings manually.");
            }
            SessionChanged(session);
            // A previous app lifetime ended unexpectedly. All overrides end on exit.
            _expiry.Start();
            _recovering = true;
        }
        catch (Exception ex) { ShowError?.Invoke("Check temporary overrides", ex.Message); }
    }

    private bool _recovering;
    private async void OnExpiry(object? sender, EventArgs args)
    {
        if (!CanEnd || (!_recovering && !_session!.Due(DateTimeOffset.Now))) return;
        await EndTemporaryAsync();
    }

    public async Task ApplyEnvironmentAsync(MappingSwitch[] changes, string name)
    {
        if (!IsAvailable || IsDirty || _writer.Document is not { } doc || changes.Length == 0) return;
        EnvironmentSwitch.Apply(doc, changes);
        OnDocumentChanged();
        // A failed save stays pending and can be undone as one edit.
        await SaveAsync($"Environment switch to {name}");
    }

    public async Task StartTemporaryAsync(HostsLine[] lines, DateTimeOffset? until)
    {
        if (!IsAvailable || _writer.Document is not { } doc) return;
        if (until <= DateTimeOffset.Now) throw new ArgumentException("Choose a future time.");
        var session = TemporarySession.Start(doc, lines, until);
        bool stored = false;
        try
        {
            session.Store(Journal);
            stored = true;
            await SaveAsync("Enable temporary overrides");
        }
        catch
        {
            if (doc.IsDirty) session.End(doc);
            RefreshRows();
            if (stored && _writer.LoadedSha256 == session.Before) File.Delete(Journal);
            throw;
        }
        SessionChanged(session);
        _recovering = false;
        _expiry.Start();
    }

    public async Task<bool> EndTemporaryAsync()
    {
        if (!CanEnd || _session is not { } session || _writer.Document is not { } doc) return false;
        _expiry.Stop();
        IsAvailable = false;
        Raise(nameof(CanEnd));
        try
        {
            session.End(doc);
            var result = await Task.Run(() => _writer.Save("End temporary overrides"));
            _history = new EditHistory(doc);
            SessionChanged(null);
            StatusMessage = result.Message;
            RefreshRows();
            File.Delete(Journal);
            return true;
        }
        catch (Exception ex)
        {
            if (doc.IsDirty) _history?.RestoreCurrent();
            if (ex is HostsDriftException)
            {
                SessionChanged(null);
                Reload(true);
                ArchiveConflict();
            }
            else RebuildRows(doc);
            ShowError?.Invoke("Check temporary overrides", ex.Message + (TemporaryActive
                ? "\nRetry End now to disable the temporary mappings." : "\nReview the mappings manually."));
            return false;
        }
        finally { IsAvailable = true; Raise(nameof(CanEnd)); }
    }
}
