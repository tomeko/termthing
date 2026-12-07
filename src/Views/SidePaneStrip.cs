using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Material.Icons;
using Material.Icons.Avalonia;

namespace TermThing.Views;

/// <summary>
/// The thin strip left in place of a collapsed side pane: an expand chevron, plus one
/// icon per tab of the pane that expands straight to it. Always visible while the pane
/// is collapsed, so there is a way back without knowing the shortcut.
/// </summary>
public sealed class SidePaneStrip : Border
{
    /// <summary>Gesture text for tooltips; Cmd on macOS.</summary>
    public static string ShortcutText => OperatingSystem.IsMacOS() ? "Cmd+Shift+B" : "Ctrl+Shift+B";

    /// <summary>
    /// Raised (bubbling) by a side-pane header's hide button (Sessions or SFTP): collapse
    /// the pane for the tab on show. Whichever window hosts the pane handles it — the main
    /// window, or a floating one for its SFTP pane.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> HideRequestedEvent =
        RoutedEvent.Register<SidePaneStrip, RoutedEventArgs>(nameof(HideRequestedEvent), RoutingStrategies.Bubble);

    /// <summary>Raised with the pane tab to show (an index into <c>tabs</c>), or null to expand as it was.</summary>
    public event Action<int?>? ExpandRequested;

    /// <param name="tabs">Icon and name of each tab of the pane, in order.</param>
    public SidePaneStrip(IReadOnlyList<(MaterialIconKind Icon, string Name)> tabs)
    {
        Width = 52;
        Background = new SolidColorBrush(Color.Parse("#252526"));
        BorderBrush = new SolidColorBrush(Color.Parse("#444"));
        BorderThickness = new Thickness(0, 0, 1, 0);

        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6) };
        panel.Children.Add(MakeButton(MaterialIconKind.ChevronDoubleRight, $"Show side pane ({ShortcutText})", null));
        for (int i = 0; i < tabs.Count; i++)
            panel.Children.Add(MakeButton(tabs[i].Icon, $"Show {tabs[i].Name}", i));
        Child = panel;
    }

    private Button MakeButton(MaterialIconKind icon, string tip, int? tab)
    {
        var button = new Button
        {
            Width = 44,
            Height = 44,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new MaterialIcon { Kind = icon, Width = 26, Height = 26, Foreground = Brushes.LightGray },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => ExpandRequested?.Invoke(tab);
        return button;
    }

    /// <summary>True for the side-pane toggle: Ctrl+Shift+B (Cmd+Shift+B on macOS).</summary>
    public static bool IsToggleGesture(Avalonia.Input.KeyEventArgs e)
    {
        var command = OperatingSystem.IsMacOS() ? Avalonia.Input.KeyModifiers.Meta : Avalonia.Input.KeyModifiers.Control;
        return e.Key == Avalonia.Input.Key.B && e.KeyModifiers == (command | Avalonia.Input.KeyModifiers.Shift);
    }
}
