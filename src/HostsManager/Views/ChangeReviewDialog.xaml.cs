using System.Windows;
using HostsManager.Core;

namespace HostsManager.Views;

public partial class ChangeReviewDialog : Window
{
    public ChangeReviewDialog(HostsDocument document)
    {
        InitializeComponent();
        var changes = ChangeReview.Compare(document);
        Changes.ItemsSource = changes;
        var added = changes.Count(c => c.Added);
        Summary.Text = $"File changes   ·   +{added} added   ·   −{changes.Count - added} removed";
    }

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;
}
