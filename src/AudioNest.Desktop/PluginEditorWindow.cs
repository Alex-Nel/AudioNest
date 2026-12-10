using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using PluginUI.Host;

namespace AudioNest.Desktop;

/// <summary>Edits a private native session; Apply returns state rather than touching the playing graph.</summary>
public sealed class PluginEditorWindow : Window, IDisposable
{
    private readonly PluginSession _session;
    private readonly DispatcherTimer _idle;
    private readonly TextBlock _status = new() { Name = "PluginEditorStatus", TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button _apply = new() { Content = "Apply" };
    private readonly NativePluginControl? _native;

    /// <summary>Prepare a private plugin instance and choose native or host parameter controls.</summary>
    public PluginEditorWindow(PluginSession session, int sampleRate)
    {
        _session = session;
        var plugin = session.Instance;
        Title = plugin.Name;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 640;
        Height = 500;
        MinWidth = 360;
        MinHeight = 180;
        plugin.Prepare(sampleRate, 1024, realtime: true);
        const double contentPadding = 8;
        var layout = new DockPanel { LastChildFill = true, Margin = new Thickness(contentPadding) };
        _status.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) _status.IsVisible = !string.IsNullOrEmpty(_status.Text);
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => Close();
        _apply.Click += (_, _) =>
        {
            try
            {
                Pump();
                Close(_session.CaptureState());
            }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, _apply }
        };
        var note = new TextBlock
        {
            Name = "PluginEditorNote",
            TextWrapping = TextWrapping.Wrap,
            Inlines = new InlineCollection
            {
                new Run("Note: ") { FontWeight = FontWeight.Bold },
                new Run("Apply prepares the effect audio and saves one undoable change. Cancel discards these settings.")
            }
        };
        var footer = new StackPanel
        {
            Name = "PluginEditorFooter",
            Margin = new Thickness(0, contentPadding, 0, 0),
            Spacing = 4,
            Children =
            {
                note, _status, buttons
            }
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        if (plugin.CreateEditor() is { } editor)
        {
            // Native sizes are physical pixels; Avalonia layout uses logical pixels.
            _native = new NativePluginControl(editor, error =>
            {
                _status.Text = error;
                _apply.IsEnabled = false;
            });
            void ResizeNative(double width, double height)
            {
                _native.Width = width / RenderScaling;
                _native.Height = height / RenderScaling;
                // The host note must wrap to the plugin's width, not widen its side gutters.
                layout.Width = _native.Width;
                MinWidth = Math.Min(360, _native.Width + contentPadding * 2);
                SizeToContent = SizeToContent.WidthAndHeight;
            }
            editor.ResizeRequested = (width, height) =>
            {
                if (width <= 0 || height <= 0) return false;
                ResizeNative(width, height);
                return true;
            };

            CanResize = false;
            Width = double.NaN;
            Height = double.NaN;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeNative(Math.Max(100, editor.Size.Width), Math.Max(80, editor.Size.Height));
            Opened += (_, _) =>
            {
                if (_native.IsReleased) return;
                editor.SetContentScale((float)RenderScaling);
                ResizeNative(Math.Max(100, editor.Size.Width), Math.Max(80, editor.Size.Height));
            };
            layout.Children.Add(_native);
        }
        else
        {
            // Fall back to host controls only for writable, visible plugin parameters.
            var parameters = new StackPanel { Spacing = 8 };
            parameters.Children.Add(new TextBlock { Text = "This plugin has no native editor. Its parameters are shown below.", TextWrapping = TextWrapping.Wrap });
            foreach (var parameter in plugin.Parameters.Where(p => (p.Flags & (ParameterFlags.IsHidden | ParameterFlags.IsReadOnly)) == 0))
            {
                var value = new TextBlock { Text = plugin.FormatParameter(parameter.Id, plugin.GetParameter(parameter.Id)) };
                var slider = new Slider { Minimum = 0, Maximum = 1, Value = plugin.GetParameter(parameter.Id) };
                if (parameter.StepCount > 0)
                {
                    slider.TickFrequency = 1d / parameter.StepCount;
                    slider.IsSnapToTickEnabled = true;
                }
                Avalonia.Automation.AutomationProperties.SetName(slider, parameter.Title);
                slider.ValueChanged += (_, _) =>
                {
                    plugin.SetParameter(parameter.Id, slider.Value);
                    value.Text = plugin.FormatParameter(parameter.Id, slider.Value);
                };
                parameters.Children.Add(new TextBlock { Text = parameter.Title });
                parameters.Children.Add(value);
                parameters.Children.Add(slider);
            }
            layout.Children.Add(new ScrollViewer { Content = parameters });
        }
        Content = layout;
        _idle = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Background, (_, _) =>
        {
            try { Pump(); }
            catch (Exception ex)
            {
                _idle!.Stop();
                _status.Text = ex.Message;
                _apply.IsEnabled = false;
            }
        });
        _idle.Stop();
        Opened += (_, _) => _idle.Start();
        Closed += (_, _) => Dispose();
    }

    /// <summary>Stop idle processing and detach the native editor when the dialog closes.</summary>
    public void Dispose()
    {
        _idle.Stop();
        _native?.ReleaseEditor();
    }

    /// <summary>Flush controller changes through a silent private processor block.</summary>
    private void Pump()
    {
        var plugin = _session.Instance;
        plugin.Idle();
        for (var i = 0; i < plugin.InputChannelCount; i++) plugin.GetInput(i).Clear();
        // Flush controller edits to the processor before capturing a full state.
        // This is a private editor instance, never the playback graph.
        plugin.Process(256);
    }

    // Avalonia and window shutdown may both release the host; detach the editor exactly once.
    private sealed class NativePluginControl(PluginEditor editor, Action<string> error) : NativeControlHost
    {
        private bool _released;
        public bool IsReleased => _released;

        /// <summary>Detach the native editor at most once across all shutdown paths.</summary>
        public void ReleaseEditor()
        {
            if (_released) return;
            _released = true;
            editor.ResizeRequested = null;
            editor.Dispose();
        }

        /// <summary>Attach the plugin's platform-specific editor to Avalonia's child handle.</summary>
        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            var child = base.CreateNativeControlCore(parent);
            try
            {
                var platform = OperatingSystem.IsWindows() ? "HWND" : OperatingSystem.IsMacOS() ? "NSView" : "X11EmbedWindowID";
                if (!editor.IsPlatformSupported(platform) || !editor.Attach(child.Handle, platform))
                    throw new NotSupportedException("The plugin could not attach its editor on this platform.");
            }
            catch (Exception ex) { error(ex.Message); ReleaseEditor(); }
            return child;
        }
        
        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            ReleaseEditor();
            base.DestroyNativeControlCore(control);
        }
    }
}
