using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using Kestrel.Core.Text;

namespace Kestrel.App;

/// <summary>Read-only message text. Text can be selected and copied, and http/https links open in the browser.</summary>
public sealed class LinkTextBox : RichTextBox
{
    private static readonly Brush LinkBrush = CreateBrush(0xDD, 0xE8, 0xFF);
    private static readonly Brush SelectionHighlightBrush = CreateBrush(0x3B, 0x5B, 0xC4);

    // RichTextBox wraps text a little before its measured text width. This room keeps short messages on one line.
    private const double WrapAllowance = 12;

    private readonly TextBlock _measureText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly MenuItem _copyMessageItem = new() { Header = "Copy message" };
    private readonly Style? _menuItemStyle;

    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.Register(
        nameof(SourceText), typeof(string), typeof(LinkTextBox),
        new PropertyMetadata("", OnSourceTextChanged));

    public string SourceText
    {
        get => (string)GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public LinkTextBox()
    {
        IsReadOnly = true;
        IsDocumentEnabled = true;
        MinWidth = 0;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Background = Brushes.Transparent;
        SelectionBrush = SelectionHighlightBrush;
        IsInactiveSelectionHighlightEnabled = true;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        CommandBindings.Add(new CommandBinding(
            ApplicationCommands.Copy, CopySelection_Executed, CopySelection_CanExecute));
        PreviewMouseWheel += ForwardMouseWheel;
        _menuItemStyle = Application.Current?.TryFindResource("DarkMenuItem") as Style;
        ContextMenu = BuildContextMenu(Application.Current?.TryFindResource("DarkContextMenu") as Style);
    }

    private void ForwardMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The inner text box scroll viewer takes the wheel event. Pass it to the message list instead.
        if (Parent is not UIElement parent) return;
        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent,
            Source = sender,
        });
    }

    private static Brush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static void OnSourceTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LinkTextBox box) box.Rebuild(e.NewValue as string);
    }

    private ContextMenu BuildContextMenu(Style? menuStyle)
    {
        _copyMessageItem.Click += CopyMessage_Click;
        _copyMessageItem.Style = _menuItemStyle;
        var menu = new ContextMenu { Style = menuStyle };
        menu.Items.Add(CreateMenuItem("Copy", ApplicationCommands.Copy));
        menu.Items.Add(_copyMessageItem);
        menu.Items.Add(CreateMenuItem("Select all", ApplicationCommands.SelectAll));
        menu.Opened += (_, _) =>
        {
            _copyMessageItem.IsEnabled = !string.IsNullOrEmpty(SourceText);
            CommandManager.InvalidateRequerySuggested();
        };
        return menu;
    }

    private MenuItem CreateMenuItem(string header, ICommand command)
    {
        return new MenuItem
        {
            Header = header,
            Command = command,
            CommandTarget = this,
            Style = _menuItemStyle,
        };
    }

    private void CopySelection_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = Selection.Text.TrimEnd('\r', '\n').Length > 0;
        e.Handled = true;
    }

    private void CopySelection_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        // Select all includes the paragraph end. Remove it so copied text matches the message.
        var text = Selection.Text.TrimEnd('\r', '\n');
        if (text.Length > 0) SetClipboardText(text);
        e.Handled = true;
    }

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(SourceText)) SetClipboardText(SourceText);
    }

    private static void SetClipboardText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            MessageBox.Show("Kestrel could not copy the message.", "Kestrel",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Rebuild(string? text)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        foreach (var segment in TextLinks.Split(text))
        {
            if (segment.Url is null)
            {
                paragraph.Inlines.Add(new Run(segment.Text));
                continue;
            }
            var link = new Hyperlink
            {
                NavigateUri = new Uri(segment.Url, UriKind.Absolute),
                Foreground = LinkBrush,
                Cursor = Cursors.Hand,
                Focusable = true,
                TextDecorations = System.Windows.TextDecorations.Underline,
                ToolTip = "Open in your browser",
            };
            link.Inlines.Add(new Run(segment.Text));
            link.RequestNavigate += OnRequestNavigate;
            paragraph.Inlines.Add(link);
        }
        Document = new FlowDocument(paragraph)
        {
            PagePadding = new Thickness(0),
            Background = Brushes.Transparent,
        };
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var text = SourceText ?? "";
        if (text.Length == 0) return new Size(0, 0);

        _measureText.Text = text;
        _measureText.FontFamily = FontFamily;
        _measureText.FontSize = FontSize;
        _measureText.FontStyle = FontStyle;
        _measureText.FontWeight = FontWeight;
        _measureText.FontStretch = FontStretch;
        _measureText.Measure(constraint);
        var width = _measureText.DesiredSize.Width + WrapAllowance;
        if (!double.IsInfinity(constraint.Width)) width = Math.Min(width, constraint.Width);
        var result = base.MeasureOverride(new Size(width, constraint.Height));
        return new Size(width, result.Height);
    }

    private void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (!TextLinks.IsWebUri(e.Uri)) return;
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            MessageBox.Show("Kestrel could not open the link.", "Kestrel",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
