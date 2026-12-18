using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AudioNest.Desktop;

/// <summary>Scrollable reference of keyboard and pointer gestures.</summary>
public sealed class KeyboardShortcutsWindow : Window
{
    /// <summary>Build a two-column shortcut table with platform-specific modifier labels.</summary>
    public KeyboardShortcutsWindow()
    {
        Title = "Keyboard shortcuts";
        Width = 720; Height = 680; MinWidth = 520; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var modifier = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";
        var table = new Grid
        {
            Name = "ShortcutTable",
            ColumnDefinitions = new ColumnDefinitions("Auto,24,*"),
            RowSpacing = 8
        };

        void Heading(string text)
        {
            var row = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 4) };
            Grid.SetRow(label, row); Grid.SetColumnSpan(label, 3); table.Children.Add(label);
        }

        void Shortcut(string keys, string action)
        {
            var row = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var gesture = new TextBlock { Text = keys, MaxWidth = 240, TextWrapping = TextWrapping.Wrap };
            var dash = new TextBlock { Text = "-", HorizontalAlignment = HorizontalAlignment.Center };
            var description = new TextBlock { Text = action, TextWrapping = TextWrapping.Wrap };
            gesture.Classes.Add("shortcutGesture");
            dash.Classes.Add("shortcutSeparator");
            description.Classes.Add("shortcutAction");
            Grid.SetRow(gesture, row); Grid.SetRow(dash, row); Grid.SetRow(description, row);
            Grid.SetColumn(dash, 1); Grid.SetColumn(description, 2);
            table.Children.Add(gesture); table.Children.Add(dash); table.Children.Add(description);
        }

        Heading("Keyboard");
        Shortcut("Space", "Play / pause");
        Shortcut("Home", "Go to the start");
        Shortcut("End", "Go to the end");
        Shortcut("V", "Selection tool");
        Shortcut("A", "Track select forward: select a clip and later clips on its track");
        Shortcut("C", "Razor tool");
        Shortcut("H", "Hand tool: left-drag to pan, right-drag to zoom");
        Shortcut("S", "Split the selected clip at the playhead");
        Shortcut("Delete", "Delete the selected clips");
        Shortcut("Backspace", "Delete the selected clips");
        Shortcut($"{modifier}+C", "Copy the selected clips");
        Shortcut($"{modifier}+X", "Cut the selected clips");
        Shortcut($"{modifier}+V", "Paste clips");
        Shortcut($"{modifier}+Z", "Undo");
        Shortcut($"{modifier}+Shift+Z", "Redo");
        Shortcut($"{modifier}+Y", "Redo");
        Shortcut($"{modifier}+N", "New project");
        Shortcut($"{modifier}+O", "Open project");
        Shortcut($"{modifier}+S", "Save project");
        Shortcut($"{modifier}+Shift+S", "Save project as");
        Shortcut($"{modifier}+I", "Import audio");
        Heading("Mouse");
        Shortcut("Left Alt + wheel", "Zoom at the mouse pointer");
        Shortcut("Shift + wheel", "Scroll the timeline horizontally");
        Shortcut("Left Shift + ruler drag", "Seek, snapping to clip boundaries");
        Shortcut("Left Shift + click a clip", "Add or remove a clip from the selection");
        Shortcut("Left Shift + drag a clip", "Temporarily invert Snap while moving or trimming");
        Shortcut("Alt + drag a clip", "Bypass Snap while moving or trimming");
        Shortcut("Right-click a clip", "Open the clip menu");

        var close = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        var layout = new Grid { Margin = new Thickness(20), RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12 };
        layout.Children.Add(new TextBlock { Text = "Keyboard and mouse shortcuts", FontSize = 20, FontWeight = FontWeight.SemiBold });
        var scroll = new ScrollViewer { Name = "ShortcutScroll", Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); layout.Children.Add(scroll);
        Grid.SetRow(close, 2); layout.Children.Add(close);
        Content = layout;
    }
}

/// <summary>Application identity dialog with embedded high-resolution artwork.</summary>
public sealed class AboutWindow : Window
{
    /// <summary>Load the logo and release its bitmap when the dialog closes.</summary>
    public AboutWindow()
    {
        Title = "About AudioNest";
        Width = 440; Height = 440; MinWidth = 320; MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        using var stream = AssetLoader.Open(new Uri("avares://AudioNest.Desktop/Assets/AudioNest.png"));
        var bitmap = new Bitmap(stream);
        var logo = new Image { Name = "AboutLogo", Source = bitmap, Width = 192, Height = 192, Stretch = Stretch.Uniform };
        AutomationProperties.SetName(logo, "AudioNest logo");
        RenderOptions.SetBitmapInterpolationMode(logo, BitmapInterpolationMode.HighQuality);
        var identity = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                logo,
                new TextBlock
                {
                    Name = "AboutAppName",
                    Text = "AudioNest",
                    FontSize = 30,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                },
                new TextBlock
                {
                    Name = "AboutTagline",
                    Text = "Non-destructive multitrack recording and editing.",
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    MaxWidth = 360
                }
            }
        };
        
        var close = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        var layout = new Grid { Margin = new Thickness(24), RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 18 };
        layout.Children.Add(new ScrollViewer { Content = identity, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Grid.SetRow(close, 1); layout.Children.Add(close);
        Content = layout;
        Closed += (_, _) => bitmap.Dispose();
    }
}
