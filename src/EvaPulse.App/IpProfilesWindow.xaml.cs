using System;
using System.Windows;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.App;

/// <summary>IP profiles window. Logic in <see cref="IpProfilesViewModel"/>; applying always goes through the editor.</summary>
public partial class IpProfilesWindow : Window
{
    public IpProfilesWindow(IpProfilesViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
