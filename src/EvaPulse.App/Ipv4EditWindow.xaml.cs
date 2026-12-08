using System;
using System.ComponentModel;
using System.Windows;
using EvaPulse.Core.Ipv4;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.App;

/// <summary>IPv4 editor dialog. All logic is in <see cref="Ipv4EditViewModel"/>; nothing is written before Review and Apply.</summary>
public partial class Ipv4EditWindow : Window
{
    private readonly Ipv4EditViewModel _viewModel;

    public Ipv4EditWindow(Ipv4EditViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();
        viewModel.FocusLastOctetRequested += (_, _) => Dispatcher.InvokeAsync(SelectLastOctet);
        Loaded += (_, _) =>
        {
            if (viewModel.IsStatic)
            {
                SelectLastOctet();
            }
        };
    }

    /// <summary>After "Use current DHCP configuration": the last octet is selected, the whole address stays editable.</summary>
    private void SelectLastOctet()
    {
        AddressBox.Focus();
        var text = AddressBox.Text ?? string.Empty;
        var start = Ipv4Math.LastOctetStart(text);
        AddressBox.Select(start, Math.Max(0, text.Length - start));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Never closed while the helper is working: the result must be seen.
        if (_viewModel.IsApplying)
        {
            e.Cancel = true;
        }

        base.OnClosing(e);
    }
}
