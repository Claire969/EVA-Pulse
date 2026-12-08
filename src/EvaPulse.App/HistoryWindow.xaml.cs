using System.Windows;
using System.Windows.Controls;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App;

/// <summary>
/// AP History: the BSSIDs connected during this session, updated live. Independent window; closing it
/// changes nothing. Renaming here uses the same persistent alias directory as the module.
/// </summary>
public partial class HistoryWindow : Window
{
    private readonly AccessPointModuleViewModel _module;

    public HistoryWindow(AccessPointModuleViewModel module)
    {
        InitializeComponent();
        _module = module;
        DataContext = module;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is AccessPointHistoryRow row)
        {
            AliasBox.Text = row.Name;
        }
    }

    private void OnRename(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is AccessPointHistoryRow row)
        {
            _module.Rename(row.Bssid, AliasBox.Text);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
