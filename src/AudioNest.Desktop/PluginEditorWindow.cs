using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using PluginUI.Host;

namespace AudioNest.Desktop;

public sealed class PluginEditorWindow : Window, IDisposable
{
    private readonly PluginSession _session;
    private readonly DispatcherTimer _idle;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _apply = new() { Content = "Apply" };
    private readonly NativePluginControl? _native;
    public PluginEditorWindow(PluginSession session, int sampleRate)
    {
        _session = session;
        var plugin = session.Instance;
        Title = plugin.Name;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 640; Height = 500; MinWidth = 360; MinHeight = 180;
        plugin.Prepare(sampleRate, 1024, realtime: true);
        var layout = new DockPanel { LastChildFill = true };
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
        var footer = new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Apply prepares the effect audio and saves one undoable change. Cancel discards these settings.", TextWrapping = TextWrapping.Wrap },
                _status, buttons
            }
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        if (plugin.CreateEditor() is { } editor)
        {
            _native = new NativePluginControl(editor, error =>
            {
                _status.Text = error;
                _apply.IsEnabled = false;
            });
            editor.ResizeRequested = (width, height) =>
            {
                if (width <= 0 || height <= 0) return false;
                _native.Width = width / RenderScaling;
                _native.Height = height / RenderScaling;
                SizeToContent = SizeToContent.WidthAndHeight;
                return true;
            };
            CanResize = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            _native.Width = Math.Max(100, editor.Size.Width);
            _native.Height = Math.Max(80, editor.Size.Height);
            Opened += (_, _) =>
            {
                if (_native.IsReleased) return;
                editor.SetContentScale((float)RenderScaling);
                _native.Width = Math.Max(100, editor.Size.Width) / RenderScaling;
                _native.Height = Math.Max(80, editor.Size.Height) / RenderScaling;
            };
            layout.Children.Add(_native);
        }
        else
        {
            var parameters = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
            parameters.Children.Add(new TextBlock { Text = "This plugin has no native editor. Its parameters are shown below.", TextWrapping = TextWrapping.Wrap });
            foreach (var parameter in plugin.Parameters.Where(p => (p.Flags & (ParameterFlags.IsHidden | ParameterFlags.IsReadOnly)) == 0))
            {
                var value = new TextBlock { Text = plugin.FormatParameter(parameter.Id, plugin.GetParameter(parameter.Id)) };
                var slider = new Slider { Minimum = 0, Maximum = 1, Value = plugin.GetParameter(parameter.Id) };
                if (parameter.StepCount > 0) { slider.TickFrequency = 1d / parameter.StepCount; slider.IsSnapToTickEnabled = true; }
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
            catch (Exception ex) { _idle!.Stop(); _status.Text = ex.Message; _apply.IsEnabled = false; }
        });
        _idle.Stop();
        Opened += (_, _) => _idle.Start();
        Closed += (_, _) => Dispose();
    }
    public void Dispose() { _idle.Stop(); _native?.ReleaseEditor(); }
    private void Pump()
    {
        var plugin = _session.Instance;
        plugin.Idle();
        for (var i = 0; i < plugin.InputChannelCount; i++) plugin.GetInput(i).Clear();
        // Flush controller edits to the processor before capturing a full state.
        // This is a private editor instance, never the playback graph.
        plugin.Process(256);
    }

    private sealed class NativePluginControl(PluginEditor editor, Action<string> error) : NativeControlHost
    {
        private bool _released;
        public bool IsReleased => _released;
        public void ReleaseEditor()
        {
            if (_released) return;
            _released = true;
            editor.ResizeRequested = null;
            editor.Dispose();
        }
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
