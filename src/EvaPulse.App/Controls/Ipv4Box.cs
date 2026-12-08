using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.App.Controls;

/// <summary>
/// Compact IPv4 address editor: four octet boxes with fixed dots, no heavy frame, monospaced digits.
/// Keyboard: digits; "." or → at the end moves to the next octet; ← at the start / Backspace on an empty octet move back;
/// Tab / Shift+Tab leave the control (one tab stop). Pasting a whole address (or "/24" in a mask field) fills all
/// octets. Nothing is clamped or corrected: an invalid octet stays as typed and is shown in red.
/// The edit logic lives in <see cref="Ipv4Octets"/> (unit-tested).
/// </summary>
public sealed class Ipv4Box : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(Ipv4Box),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnTextChanged)
        {
            DefaultUpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged,
        });

    public static readonly DependencyProperty AllowPrefixProperty = DependencyProperty.Register(
        nameof(AllowPrefix), typeof(bool), typeof(Ipv4Box), new PropertyMetadata(false));

    public static readonly DependencyProperty ErrorTextProperty = DependencyProperty.Register(
        nameof(ErrorText), typeof(string), typeof(Ipv4Box), new PropertyMetadata(null, OnErrorChanged));

    private readonly TextBox[] _octets = new TextBox[4];
    private readonly Border _frame;
    private readonly TextBlock _cue;
    private bool _updating;

    public Ipv4Box()
    {
        Focusable = false;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 4; i++)
        {
            var box = new TextBox
            {
                Style = null,
                Width = 32,
                MaxLength = 3,
                Padding = new Thickness(0, 1, 0, 1),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = (Brush)FindResourceOrDefault("TextBrush", Brushes.White),
                CaretBrush = (Brush)FindResourceOrDefault("CyanBrush", Brushes.Cyan),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 13,
                TextAlignment = TextAlignment.Center,
                Tag = i,
                IsTabStop = i == 0,
            };
            AutomationProperties.SetName(box, $"Octet {i + 1}");
            box.PreviewTextInput += OnPreviewTextInput;
            box.PreviewKeyDown += OnPreviewKeyDown;
            box.TextChanged += OnOctetChanged;
            box.LostKeyboardFocus += (_, _) => MarkOctet(box, judge: true);
            box.GotKeyboardFocus += (_, _) => box.SelectAll();
            DataObject.AddPastingHandler(box, OnPaste);
            _octets[i] = box;
            row.Children.Add(box);
            if (i < 3)
            {
                row.Children.Add(new TextBlock
                {
                    Text = ".",
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Foreground = (Brush)FindResourceOrDefault("TextSecondaryBrush", Brushes.Gray),
                    Margin = new Thickness(0, 0, 0, 2),
                });
            }
        }

        _cue = new TextBlock
        {
            Text = "!",
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(4, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResourceOrDefault("ErrorBrush", Brushes.Red),
            Visibility = Visibility.Collapsed,
        };
        row.Children.Add(_cue);

        // Subtle frame: only a bottom line, cyan while focused, red when the field is invalid.
        _frame = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = (Brush)FindResourceOrDefault("BorderBrush", Brushes.Gray),
            Padding = new Thickness(0),
            Child = row,
        };
        Content = _frame;
        IsKeyboardFocusWithinChanged += (_, _) =>
        {
            UpdateFrame();
            if (!IsKeyboardFocusWithin)
            {
                Left?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    /// <summary>"a.b.c.d" (possibly incomplete), or "" when all octets are empty.</summary>
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>Mask field: pasting "/24" gives "255.255.255.0".</summary>
    public bool AllowPrefix { get => (bool)GetValue(AllowPrefixProperty); set => SetValue(AllowPrefixProperty, value); }

    /// <summary>Field error from the view model (shown with a red line and a "!" cue, also for screen readers).</summary>
    public string? ErrorText { get => (string?)GetValue(ErrorTextProperty); set => SetValue(ErrorTextProperty, value); }

    /// <summary>The keyboard focus left the whole control (the view model then shows this field's errors).</summary>
    public event EventHandler? Left;

    /// <summary>Focus on the last octet and select it (after Load DHCP / Restore).</summary>
    public void SelectLastOctet()
    {
        var last = _octets[3];
        last.Focus();
        last.SelectAll();
    }

    private object FindResourceOrDefault(string key, object fallback) => TryFindResource(key) ?? Application.Current?.TryFindResource(key) ?? fallback;

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((Ipv4Box)d).ShowText((string?)e.NewValue);

    private static void OnErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var box = (Ipv4Box)d;
        var error = e.NewValue as string;
        box._cue.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        box._cue.ToolTip = error; // the row keeps its own descriptive tooltip; the error line below repeats the message
        AutomationProperties.SetHelpText(box, error ?? string.Empty);
        foreach (var octet in box._octets)
        {
            AutomationProperties.SetHelpText(octet, error ?? string.Empty);
        }

        box.UpdateFrame();
    }

    private void UpdateFrame() =>
        _frame.BorderBrush = (Brush)(ErrorText is not null
            ? FindResourceOrDefault("ErrorBrush", Brushes.Red)
            : IsKeyboardFocusWithin ? FindResourceOrDefault("CyanBrush", Brushes.Cyan) : FindResourceOrDefault("BorderBrush", Brushes.Gray));

    private void ShowText(string? text)
    {
        if (_updating)
        {
            return;
        }

        _updating = true;
        try
        {
            var parts = Ipv4Octets.Split(text);
            for (var i = 0; i < 4; i++)
            {
                if (_octets[i].Text != parts[i])
                {
                    _octets[i].Text = parts[i];
                }

                MarkOctet(_octets[i], judge: true);
            }
        }
        finally
        {
            _updating = false;
        }
    }

    private void OnOctetChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        MarkOctet(box, judge: box.Text.Length >= 3);
        if (_updating)
        {
            return;
        }

        _updating = true;
        try
        {
            SetCurrentValue(TextProperty, Ipv4Octets.Join([_octets[0].Text, _octets[1].Text, _octets[2].Text, _octets[3].Text]));
        }
        finally
        {
            _updating = false;
        }

        // Auto-advance after three valid digits typed at the end of the octet.
        var index = (int)box.Tag;
        if (box.IsKeyboardFocused && box.Text.Length == 3 && box.CaretIndex == 3 && Ipv4Octets.IsValidOctet(box.Text) && index < 3)
        {
            _octets[index + 1].Focus();
        }
    }

    /// <summary>Red text for an invalid octet once it is judged (left, three characters, or set from the model).</summary>
    private void MarkOctet(TextBox box, bool judge)
    {
        var invalid = judge && Ipv4Octets.IsInvalidOctet(box.Text);
        box.Foreground = (Brush)FindResourceOrDefault(invalid ? "ErrorBrush" : "TextBrush", invalid ? Brushes.Red : Brushes.White);
        box.TextDecorations = invalid ? TextDecorations.Underline : null; // non-colour cue
    }

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        var box = (TextBox)sender;
        var index = (int)box.Tag;
        if (e.Text == "." || e.Text == ",")
        {
            if (index < 3 && box.Text.Length > 0)
            {
                _octets[index + 1].Focus();
            }

            e.Handled = true;
            return;
        }

        // Typing: digits only (pasting is handled separately and keeps whatever was pasted).
        e.Handled = !e.Text.All(char.IsAsciiDigit);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var box = (TextBox)sender;
        var index = (int)box.Tag;
        switch (e.Key)
        {
            case Key.Left when box.CaretIndex == 0 && box.SelectionLength == 0 && index > 0:
                MoveTo(index - 1, atEnd: true);
                e.Handled = true;
                break;
            case Key.Right when box.CaretIndex == box.Text.Length && box.SelectionLength == 0 && index < 3:
                MoveTo(index + 1, atEnd: false);
                e.Handled = true;
                break;
            case Key.Back when box.CaretIndex == 0 && box.SelectionLength == 0 && index > 0:
                var previous = _octets[index - 1];
                MoveTo(index - 1, atEnd: true);
                if (previous.Text.Length > 0)
                {
                    previous.Text = previous.Text[..^1];
                    previous.CaretIndex = previous.Text.Length;
                }

                e.Handled = true;
                break;
            // Tab / Shift+Tab: the control is a single tab stop (KeyboardNavigationMode.Once), so they leave the field.
        }
    }

    private void MoveTo(int index, bool atEnd)
    {
        var target = _octets[index];
        target.Focus();
        target.SelectionLength = 0;
        target.CaretIndex = atEnd ? target.Text.Length : 0;
    }

    /// <summary>A whole address (or a mask prefix) fills all octets; a single number stays in the current octet.</summary>
    private void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.SourceDataObject.GetData(DataFormats.UnicodeText) is not string pasted)
        {
            e.CancelCommand();
            return;
        }

        var text = Ipv4Octets.NormalizePaste(pasted, AllowPrefix);
        if (text.Contains('.', StringComparison.Ordinal) || text.Length > 3 || !text.All(char.IsAsciiDigit))
        {
            SetCurrentValue(TextProperty, text);
            ShowText(text);
            e.CancelCommand();
        }
    }
}
