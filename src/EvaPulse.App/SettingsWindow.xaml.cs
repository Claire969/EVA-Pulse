using System;
using System.Windows;
using EvaPulse.Presentation;

namespace EvaPulse.App;

/// <summary>
/// Settings dialog. Nothing changes until Apply; invalid values are listed and the dialog stays open.
/// Apply validates, saves (asking before overwriting a protected file) and restarts monitoring only when needed.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly MainViewModel _main;
    private readonly SettingsViewModel _editor;

    public SettingsWindow(MainViewModel main, SettingsViewModel editor)
    {
        InitializeComponent();
        _main = main;
        _editor = editor;
        DataContext = editor;
    }

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        ApplyButton.IsEnabled = false;
        try
        {
            if (await _main.ApplyEditedSettingsAsync(_editor).ConfigureAwait(true))
            {
                DialogResult = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The settings could not be applied.\n\n{ex.Message}", "EVA Pulse", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ApplyButton.IsEnabled = true;
        }
    }
}
