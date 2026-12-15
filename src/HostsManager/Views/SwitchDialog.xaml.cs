using System.IO;
using System.Windows;
using System.Windows.Controls;
using HostsManager.Core;
using HostsManager.ViewModels;
using CheckBox = System.Windows.Controls.CheckBox;

namespace HostsManager.Views;

public partial class SwitchDialog : Window
{
    private readonly HostsDocument _doc;
    private readonly string _scopeFile;
    private readonly bool _temporary;
    public MappingSwitch[] Plan { get; private set; } = [];
    public DateTimeOffset? Until { get; private set; }
    public string TargetName => (string)Target.SelectedItem;
    private string[] SelectedGroups => Groups.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
        .Select(c => (string)c.Content).ToArray();

    public SwitchDialog(MainViewModel vm, bool temporary)
    {
        InitializeComponent();
        _doc = vm.Writer.Document!;
        _scopeFile = Path.Combine(vm.Writer.Backups.Directory, "environments.txt");
        _temporary = temporary;
        if (temporary)
        {
            Title = "Enable temporarily";
            Guide.Text = "Only disabled, editable selections are shown. Changes save immediately. Editing pauses until the timer ends, you choose End now, or you exit the app. Windows may ask for permission again.";
            Label.Text = "Duration";
            Apply.Content = "Enable and save";
            Scope.Visibility = Visibility.Collapsed;
            Plan = vm.SelectedEntries.Where(e => e.CanToggle && !e.IsEnabled).Select(e => new MappingSwitch(e.Line, true)).ToArray();
            TimeBox.Text = DateTime.Now.AddHours(1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            Target.ItemsSource = new[] { "15 minutes", "1 hour", "Until local time (HH:mm, next occurrence)", "Until app exits" };
            Target.SelectedIndex = 0;
        }
        else
        {
            Guide.Text = "Choose the groups that represent environments. Only the active group will be enabled among them. System DNS disables all checked groups. Other mappings stay unchanged.";
            var saved = File.Exists(_scopeFile) ? File.ReadAllLines(_scopeFile) : [];
            foreach (var name in _doc.Groups)
            {
                var check = new CheckBox { Content = name, IsChecked = saved.Contains(name), Margin = new Thickness(0,4,18,4) };
                check.SetResourceReference(ForegroundProperty, "TextPrimary");
                check.Click += (_, _) => UpdateGroups();
                Groups.Children.Add(check);
            }
            UpdateGroups();
        }
    }

    private void UpdateGroups()
    {
        var previous = Target.SelectedIndex > 0 ? TargetName : null;
        var groups = SelectedGroups;
        Target.ItemsSource = new[] { "System DNS (disable checked groups)" }.Concat(groups).ToArray();
        Target.SelectedIndex = previous != null && groups.Contains(previous) ? Array.IndexOf(groups, previous) + 1 : groups.Length;
        UpdatePreview();
    }

    private void OnTarget(object sender, SelectionChangedEventArgs args)
    {
        if (Target.SelectedIndex >= 0) UpdatePreview();
    }

    private void UpdatePreview()
    {
        TimeBox.Visibility = _temporary && Target.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (!_temporary) Plan = EnvironmentSwitch.Plan(_doc, SelectedGroups, Target.SelectedIndex == 0 ? null : TargetName);
        PreviewGrid.ItemsSource = Plan;
        Apply.IsEnabled = Plan.Length > 0;
        Summary.Text = Plan.Length > 0 ? $"{Plan.Count(c => c.Enable)} to enable · {Plan.Count(c => !c.Enable)} to disable"
            : _temporary ? "Select disabled entries in the main list first."
            : Groups.Children.Count == 0 ? "Create groups with the Groups button first."
            : SelectedGroups.Length == 0 ? "Check groups to include." : "Already active. No changes.";
        if (Plan.Length > 0)
        {
            var disabling = Plan.Where(c => !c.Enable).Select(c => c.Line).ToHashSet();
            var existing = _doc.Entries.Where(l => l.IsEnabled && !disabling.Contains(l))
                .SelectMany(Keys).ToHashSet();
            if (Plan.Where(c => c.Enable).SelectMany(c => Keys(c.Line)).Any(key => !existing.Add(key)))
                Summary.Text += " · Warning — duplicate names will be active.";
        }
    }

    private static IEnumerable<(bool, string)> Keys(HostsLine line) =>
        line.Hostnames.Select(h => (line.Ip!.Contains(':'), h.TrimEnd('.').ToUpperInvariant()));

    private void OnApply(object sender, RoutedEventArgs args)
    {
        if (_temporary)
        {
            var now = DateTimeOffset.Now;
            Until = Target.SelectedIndex switch { 0 => now.AddMinutes(15), 1 => now.AddHours(1), _ => null };
            if (Target.SelectedIndex == 2)
            {
                if (!TimeOnly.TryParseExact(TimeBox.Text.Trim(), "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var time))
                {
                    Summary.Text = "Enter a time such as 17:30.";
                    return;
                }
                var local = now.Date + time.ToTimeSpan();
                if (local <= now.LocalDateTime) local = local.AddDays(1);
                if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
                {
                    Summary.Text = "Choose a time outside the clock change.";
                    return;
                }
                Until = new DateTimeOffset(local);
            }
        }
        else
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_scopeFile)!);
                File.WriteAllLines(_scopeFile, SelectedGroups);
            }
            catch (Exception ex) { Summary.Text = ex.Message; return; }
        }
        DialogResult = true;
    }
}
