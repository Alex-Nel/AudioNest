using System.Security.Cryptography;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AudioNest.Tests;

public sealed class HelpWindowTests
{
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static Window Open(MainWindow owner, string label)
    {
        var help = owner.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Help"));
        help.Items.OfType<MenuItem>().Single(i => Equals(i.Header, label)).Command!.Execute(null); Layout();
        return Assert.Single(owner.OwnedWindows);
    }
    private static void Capture(Window window, string name)
    {
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        using var frame = window.CaptureRenderedFrame();
        frame!.Save(Path.Combine(artifacts, name + ".png"), PngOptions.Default);
    }
    private static void CloseWithEscape(Window window)
    {
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Layout();
        Assert.False(window.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData(false, 520)]
    [InlineData(true, 520)]
    [InlineData(false, 1000)]
    [InlineData(true, 720)]
    public void ShortcutsHaveSeparateRowsAlignedHyphensAndOnlyActualGestures(bool dark, int width)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var project = vm.Project;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        var dialog = Assert.IsType<KeyboardShortcutsWindow>(Open(owner, "Keyboard shortcuts"));
        dialog.Width = width; Layout();
        var table = dialog.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "ShortcutTable");
        var keys = table.Children.OfType<TextBlock>().Where(t => t.Classes.Contains("shortcutGesture")).ToArray();
        var separators = table.Children.OfType<TextBlock>().Where(t => t.Classes.Contains("shortcutSeparator")).ToArray();
        var actions = table.Children.OfType<TextBlock>().Where(t => t.Classes.Contains("shortcutAction")).ToArray();
        Assert.Equal(28, keys.Length);
        Assert.Contains(keys, k => k.Text == "A"); Assert.Contains(keys, k => k.Text == "H");
        Assert.Equal(keys.Length, keys.Select(Grid.GetRow).Distinct().Count());
        Assert.Equal(keys.Length, separators.Length);
        Assert.Equal(keys.Length, actions.Length);
        Assert.Contains(keys, k => k.Text == "V"); Assert.Contains(keys, k => k.Text == "C");
        Assert.Contains(keys, k => k.Text == "Home"); Assert.Contains(keys, k => k.Text == "End");
        var modifier = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";
        foreach (var key in new[] { "C", "X", "V", "N", "O", "S", "Shift+S", "Z", "Shift+Z", "Y", "I" })
            Assert.Contains(keys, k => k.Text == $"{modifier}+{key}");
        Assert.DoesNotContain(keys, k => k.Text?.Contains('/') == true);
        Assert.DoesNotContain(keys, k => k.Text?.Contains("track header", StringComparison.OrdinalIgnoreCase) == true ||
            k.Text?.Contains("track-header", StringComparison.OrdinalIgnoreCase) == true);
        Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), t =>
            t.Text?.Contains("Toolbar magnifiers") == true || t.Text?.Contains("divider to resize") == true ||
            t.Text?.Contains("Selection tool: drag") == true);
        var separatorX = separators[0].Bounds.X;
        foreach (var separator in separators)
        {
            Assert.Equal("-", separator.Text);
            Assert.Equal(separatorX, separator.Bounds.X, 3);
            var row = Grid.GetRow(separator);
            var gesture = keys.Single(k => Grid.GetRow(k) == row);
            var action = actions.Single(a => Grid.GetRow(a) == row);
            Assert.True(gesture.Bounds.Right <= separator.Bounds.Left);
            Assert.True(action.Bounds.Left >= separator.Bounds.Right);
        }
        var scroll = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "ShortcutScroll");
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
        Assert.InRange(scroll.Extent.Width - scroll.Viewport.Width, -1, 1);
        Capture(dialog, $"shortcuts-{dark}-{width}");
        scroll.Offset = new Vector(0, scroll.Extent.Height); Layout();
        Capture(dialog, $"shortcuts-mouse-{dark}-{width}");
        Assert.Same(project, vm.Project);
        CloseWithEscape(dialog);
        owner.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData(false, 320)]
    [InlineData(true, 320)]
    [InlineData(false, 440)]
    [InlineData(true, 440)]
    public void AboutShowsHighResolutionArtworkNameAndTaglineInOrderWithoutTechnicalDetails(bool dark, int width)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        var dialog = Assert.IsType<AboutWindow>(Open(owner, "About AudioNest"));
        dialog.Width = width; Layout();
        var logo = dialog.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "AboutLogo");
        var name = dialog.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "AboutAppName");
        var tagline = dialog.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "AboutTagline");
        var bitmap = Assert.IsType<Bitmap>(logo.Source);
        Assert.True(bitmap.PixelSize.Width >= 512 && bitmap.PixelSize.Height >= 512);
        Assert.Equal(BitmapInterpolationMode.HighQuality, RenderOptions.GetBitmapInterpolationMode(logo));
        Assert.Equal(192, logo.Bounds.Width);
        Assert.Equal("AudioNest", name.Text);
        Assert.Equal("Non-destructive multitrack recording and editing.", tagline.Text);
        Assert.True(name.FontSize > tagline.FontSize);
        Assert.True(name.TranslatePoint(default, dialog)!.Value.Y >= logo.TranslatePoint(new Point(0, logo.Bounds.Height), dialog)!.Value.Y);
        Assert.True(tagline.TranslatePoint(default, dialog)!.Value.Y >= name.TranslatePoint(new Point(0, name.Bounds.Height), dialog)!.Value.Y);
        Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), t =>
            t.Text?.Contains("Built with") == true || t.Text?.Contains("PluginUI") == true || t.Text?.Contains("VST") == true);
        Assert.NotNull(dialog.Icon);
        Capture(dialog, $"about-{dark}-{width}");
        CloseWithEscape(dialog);
        owner.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData("AudioNest Icon.ico", "AudioNest.ico")]
    [InlineData("AudioNest Icon.png", "AudioNest.png")]
    public void SuppliedIconBytesMatchEmbeddedResource(string source, string resource)
    {
        // Read the copied originals instead of assuming how many directories sit above bin/.
        var sourcePath = Path.Combine(AppContext.BaseDirectory, "test-assets", source);
        using var original = File.OpenRead(sourcePath);
        using var embedded = AssetLoader.Open(new Uri("avares://AudioNest.Desktop/Assets/" + resource));
        Assert.Equal(SHA256.HashData(original), SHA256.HashData(embedded));
    }

    [AvaloniaFact]
    public void AppWindowsUseEmbeddedIcons()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        Assert.NotNull(owner.Icon);
        var dialog = new SampleRateWindow(48000); dialog.Show(owner); Layout();
        Assert.NotNull(dialog.Icon);
        dialog.Close(); owner.Close(); Layout();
    }
}
