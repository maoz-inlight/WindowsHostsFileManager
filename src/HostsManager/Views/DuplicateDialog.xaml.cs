using System.Windows;
using System.Windows.Controls;
using HostsManager.Core;
using HostsManager.ViewModels;

namespace HostsManager.Views;

public partial class DuplicateDialog : Window
{
    private readonly MainViewModel _vm;
    private sealed record Row(int Number, HostsLine Line)
    {
        public string Source => Line.ManagedBy ?? "You";
        public string Mapping => Line.Render();
    }

    public DuplicateDialog(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        RefreshDomains();
    }

    private void RefreshDomains()
    {
        var domains = _vm.Writer.Document!.Duplicates();
        if (domains.Count == 0) { Close(); return; }
        Domains.ItemsSource = domains;
        Domains.SelectedIndex = 0;
    }

    private void OnDomainChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Domains.SelectedItem is not DuplicateMapping duplicate) return;
        var lines = duplicate.Lines.ToHashSet();
        var rows = _vm.Writer.Document!.Lines.Select((line, i) => new Row(i + 1, line))
            .Where(row => lines.Contains(row.Line)).ToArray();
        Mappings.ItemsSource = rows;
        Mappings.SelectedItem = rows.FirstOrDefault(row => row.Line.IsReadOnly) ?? rows[0];
        UpdateHint();
    }

    private void OnMappingChanged(object sender, SelectionChangedEventArgs e) => UpdateHint();

    private void UpdateHint()
    {
        if (Mappings.SelectedItem is not Row row || Domains.SelectedItem is not DuplicateMapping duplicate) return;
        var blocked = duplicate.Lines.Any(line => line.IsReadOnly && (line != row.Line ||
            line.Hostnames.Count(h => h.TrimEnd('.').Equals(duplicate.Host, StringComparison.OrdinalIgnoreCase)) > 1));
        Apply.IsEnabled = !blocked;
        Hint.Text = blocked ? "A managed mapping would change. Keep it or edit it in its owning app."
            : $"Keep {row.Line.Ip} on line {row.Number}. Changes stay pending until saved.";
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (Mappings.SelectedItem is not Row row || Domains.SelectedItem is not DuplicateMapping duplicate) return;
        try
        {
            _vm.ResolveDuplicate(duplicate, row.Line);
            RefreshDomains();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            MessageBox.Show(this, ex.Message, "Could not resolve duplicate", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
