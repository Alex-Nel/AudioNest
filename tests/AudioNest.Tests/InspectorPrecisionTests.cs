using System.Collections.Immutable;
using System.Globalization;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AudioNest.Tests;

public sealed class InspectorPrecisionTests
{
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static async Task Setup(MainViewModel vm, TempDirectory directory, bool track)
    {
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
    }
    private static void Enter(Window window) { window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Layout(); }
    private static void Escape(Window window) { window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Layout(); }
    private static void Close(MainViewModel vm, Window window) { vm.New(); window.Close(); Layout(); }
    public static IEnumerable<object[]> BuiltIns() =>
        BuiltInEffects.Available.Append(EffectKind.HardLimiter).SelectMany(k => new[] { new object[] { k, false }, [k, true] });

    [AvaloniaTheory]
    [MemberData(nameof(BuiltIns))]
    public async Task EveryBuiltInParameterAcceptsExactNumbersWithoutSliderTickQuantization(EffectKind kind, bool packaged)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 4800 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, packaged);
        if (packaged)
        {
            var definition = new EffectPackageDefinition(Guid.NewGuid(), "Exact package", "Keep this package description.",
                ImmutableArray.Create(BuiltInEffects.Create(kind)));
            vm.Packages.Save(definition); vm.AddPackage(definition);
        }
        else vm.AddEffect(kind);
        var effect = packaged ? ((PackageEffectEditorViewModel)vm.Inspector.Effects.Single()).Effects.Single() : vm.Inspector.Effects.Single();
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1200 };
        window.Show(); Layout();
        var fields = window.GetVisualDescendants().OfType<EffectParameterValue>().ToArray();
        Assert.Equal(effect.Parameters.Count + (effect is SingleParameterEffectEditorViewModel ? 1 : 0), fields.Length);
        foreach (var field in fields)
        {
            var parameter = Assert.IsAssignableFrom<IEffectNumericParameter>(field.DataContext);
            var value = parameter.EditMinimum + (parameter.EditMaximum - parameter.EditMinimum) * 0.37123;
            var before = vm.Project;
            field.Focus(); Layout();
            field.Text = value.ToString("0.########", CultureInfo.InvariantCulture);
            Assert.Same(before, vm.Project);
            Enter(window);
            Assert.InRange(Math.Abs(parameter.EditValue - value), 0, 0.001);
            Assert.DoesNotContain("invalid", field.Classes);
            var committed = vm.Project;
            Assert.NotSame(before, committed);
            // Focus loss after Enter is not a second edit.
            window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
            Assert.Same(committed, vm.Project);
            vm.Undo(); Assert.Same(before, vm.Project);
            vm.Redo(); Assert.Same(committed, vm.Project);
            vm.Undo();
        }
        Close(vm, window);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GainSliderUsesDecibelsWithSeparateSilenceAndDoubleClickUnity(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        vm.AddEffect(EffectKind.Gain);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var slider = window.GetVisualDescendants().OfType<EffectParameterSlider>().Single();
        var gain = Assert.IsType<GainEffectEditorViewModel>(slider.DataContext);
        Assert.Equal(0, slider.Value);
        Assert.Contains(0d, slider.Ticks!);
        slider.Value = slider.Minimum;
        Assert.Equal(0, vm.FocusedEffects.Single().Value);
        Assert.Equal("−∞ dB", gain.ValueText);
        slider.Value = -60;
        Assert.Equal(0.001f, vm.FocusedEffects.Single().Value);
        slider.Value = slider.Maximum;
        Assert.Equal(16, vm.FocusedEffects.Single().Value);
        slider.Value = -6.04;
        Assert.Equal(Math.Pow(10, -6d / 20), vm.FocusedEffects.Single().Value, 6);
        Layout();
        var thumb = slider.GetVisualDescendants().OfType<Thumb>().Single();
        var point = thumb.TranslatePoint(new Rect(thumb.Bounds.Size).Center, window)!.Value;
        for (var i = 0; i < 2; i++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Layout();
        }
        Assert.Equal(1, vm.FocusedEffects.Single().Value);
        Assert.Equal(0, slider.Value);
        vm.Undo();
        Assert.Equal(-6, gain.EditValue, 4);
        Close(vm, window);
    }

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1,234.5")]
    public async Task InvalidExactEntryNeverChangesMetadataAndEscapeOrBlurDiscardsIt(string text)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false); vm.AddEffect(EffectKind.Gain);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal }; window.Show(); Layout();
        var field = window.GetVisualDescendants().OfType<EffectParameterValue>().Single();
        var before = vm.Project;
        field.Focus(); Layout(); field.Text = text; Enter(window);
        Assert.Contains("invalid", field.Classes);
        Assert.Same(before, vm.Project);
        Escape(window);
        Assert.DoesNotContain("invalid", field.Classes);
        Assert.Equal(((GainEffectEditorViewModel)field.DataContext!).ValueText, field.Text);
        window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
        field.Focus(); Layout(); field.Text = text;
        window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
        Assert.Same(before, vm.Project);
        Assert.DoesNotContain("invalid", field.Classes);
        Close(vm, window);
    }

    [AvaloniaTheory]
    [InlineData("en-US", "1.234")]
    [InlineData("fr-FR", "1,234")]
    [InlineData("fr-FR", "1.234")]
    public async Task ClickingNumberAndTypingUsesCurrentOrInvariantCultureAndCommitsOnBlur(string culture, string text)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            using var directory = new TempDirectory();
            using var backend = new FakeBackend();
            using var vm = Create(backend, directory);
            await Setup(vm, directory, false); vm.AddEffect(EffectKind.Gain);
            var window = new MainWindow(vm) { WindowState = WindowState.Normal }; window.Show(); Layout();
            var field = window.GetVisualDescendants().OfType<EffectParameterValue>().Single();
            var point = field.TranslatePoint(new Point(field.Bounds.Width / 2, field.Bounds.Height / 2), window)!.Value;
            var before = vm.Project;
            window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
            window.KeyTextInput(text);
            Assert.Same(before, vm.Project);
            window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
            Assert.Equal(1.234, ((GainEffectEditorViewModel)field.DataContext!).EditValue, 3);
            vm.Undo(); Assert.Same(before, vm.Project);
            Close(vm, window);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [AvaloniaFact]
    public async Task StaleOrCancelledTypedEditsDoNotOverwriteOtherChanges()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false); vm.AddEffect(EffectKind.Gain);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal }; window.Show(); Layout();
        var field = window.GetVisualDescendants().OfType<EffectParameterValue>().Single();
        var gain = (GainEffectEditorViewModel)field.DataContext!;
        field.Focus(); Layout(); field.Text = "1.234";
        gain.Value = 3;
        var changed = vm.Project;
        Enter(window); Assert.Same(changed, vm.Project);
        window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
        field.Focus(); Layout(); field.Text = "2.345"; Escape(window);
        Assert.Same(changed, vm.Project);
        field.Focus(); Layout();
        field.Text = "4.567";
        vm.Select(vm.Project.Tracks[0].Id, null); Layout();
        Assert.Same(changed, vm.Project);
        Assert.False(gain.CanEdit);
        Close(vm, window);
    }

    [AvaloniaFact]
    public async Task SimplyFocusingAPreciseValueIsNotAnEditAndRepeatedClickTypingReplacesIt()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false); vm.AddEffect(EffectKind.Gain);
        var gain = (GainEffectEditorViewModel)vm.Inspector.Effects.Single();
        gain.SetExactValue(1.2345678);
        var before = vm.Project;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal }; window.Show(); Layout();
        var field = window.GetVisualDescendants().OfType<EffectParameterValue>().Single();
        field.Focus(); Layout();
        window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
        Assert.Same(before, vm.Project);
        field.Focus(); Layout(); field.Text = "1.234"; Enter(window);
        Assert.Equal("+1.234 dB", field.Text);
        var point = field.TranslatePoint(new Point(field.Bounds.Width / 2, field.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
        window.KeyTextInput("2.345"); Enter(window);
        Assert.Equal(2.345, gain.EditValue, 3);
        Assert.Equal("+2.345 dB", field.Text);
        Close(vm, window);
    }

    [Theory]
    [InlineData("dBFS")]
    [InlineData("percent")]
    [InlineData("ratio")]
    [InlineData("dB")]
    public async Task ExactEntryUsesDisplayedUnitsAndRejectsNonFiniteAndOutOfRangeValues(string unit)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        vm.AddEffect(unit switch
        {
            "dBFS" => EffectKind.Limiter,
            "percent" => EffectKind.Echo,
            "ratio" => EffectKind.Compressor,
            _ => EffectKind.Gain
        });
        var editor = vm.Inspector.Effects.Single();
        IEffectNumericParameter parameter = unit switch
        {
            "percent" => editor.Parameters.Single(p => p.Name == "Wet mix"),
            "ratio" => editor.Parameters.Single(p => p.Name == "Ratio"),
            _ => (SingleParameterEffectEditorViewModel)editor
        };
        var before = vm.Project;
        foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, parameter.EditMinimum - 1, parameter.EditMaximum + 1 })
            parameter.SetExactValue(invalid);
        Assert.Same(before, vm.Project);
        var number = unit switch { "dBFS" => -6.123, "percent" => 33.333, "ratio" => 2.345, _ => 1.234 };
        parameter.SetExactValue(number);
        var spec = vm.FocusedEffects.Single();
        var actual = unit switch { "percent" => spec.Mix, "ratio" => spec.Ratio, _ => spec.Value };
        Assert.Equal(unit switch { "dBFS" or "dB" => Math.Pow(10, number / 20), "percent" => number / 100, _ => number }, actual, 5);
        vm.Undo(); Assert.Same(before, vm.Project);
    }

    [AvaloniaTheory]
    [InlineData(false, 200)]
    [InlineData(true, 310)]
    [InlineData(false, 520)]
    public async Task PackageDividersReachInnerEdgesAndHeaderControlsHaveGaps(bool dark, int width)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false); vm.IsDarkMode = dark;
        var definition = new EffectPackageDefinition(Guid.NewGuid(), "Package", "Keep the package description.",
            BuiltInEffects.Available.Select(BuiltInEffects.Create).ToImmutableArray());
        vm.Packages.Save(definition); vm.AddPackage(definition);
        var group = (PackageEffectEditorViewModel)vm.Inspector.Effects.Single();
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1000 }; window.Show(); Layout();
        window.FindControl<Grid>("EditorBody")!.ColumnDefinitions[2].Width = new GridLength(width); Layout();
        var container = window.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("effectContainer") && b.DataContext == group);
        var dividers = container.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("inspectorDivider")).ToArray();
        Assert.Equal(group.Effects.Count + 1, dividers.Length);
        Assert.All(dividers, divider =>
        {
            var left = divider.TranslatePoint(default, container)!.Value.X;
            Assert.Equal(container.BorderThickness.Left, left, 3);
            Assert.Equal(container.Bounds.Width - container.BorderThickness.Left - container.BorderThickness.Right, divider.Bounds.Width, 3);
        });
        foreach (var header in container.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("effectHeader")))
        {
            var arrow = header.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("effectExpand"));
            var enabled = header.GetVisualDescendants().OfType<CheckBox>().Single();
            Assert.InRange(enabled.TranslatePoint(default, header)!.Value.X -
                arrow.TranslatePoint(new Point(arrow.Bounds.Width, 0), header)!.Value.X, 4, 8);
        }
        var actions = container.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "⋯") && b.DataContext == group);
        var remove = container.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("removeEffect") && b.DataContext == group);
        Assert.InRange(remove.TranslatePoint(default, container)!.Value.X -
            actions.TranslatePoint(new Point(actions.Bounds.Width, 0), container)!.Value.X, 6, 10);
        var text = container.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        Assert.Contains("Keep the package description.", text);
        Assert.DoesNotContain(text, t => t.Contains("0 silences") || t.Contains("LUFS") || t.Contains("suppression below") ||
            t.Contains("Boosts or attenuates") || t.Contains("Algorithmic room") || t.Contains("Repeating delay") || t.Contains("Soft saturation"));
        Assert.All(container.GetVisualDescendants().OfType<EffectParameterValue>(), field => Assert.Equal(26, field.Bounds.Height));
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        using (var frame = window.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, $"inspector-precision-{dark}-{width}.png"), PngOptions.Default);
        Close(vm, window);
    }

    [AvaloniaTheory]
    [MemberData(nameof(BuiltIns))]
    public async Task TypedValuesClampToEachParametersDisplayedBoundsWithOneUndoStep(EffectKind kind, bool packaged)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 4800 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, packaged);
        if (packaged)
        {
            var definition = new EffectPackageDefinition(Guid.NewGuid(), "Bounds", "",
                ImmutableArray.Create(BuiltInEffects.Create(kind)));
            vm.Packages.Save(definition); vm.AddPackage(definition);
        }
        else vm.AddEffect(kind);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1200 };
        window.Show(); Layout();
        foreach (var field in window.GetVisualDescendants().OfType<EffectParameterValue>().ToArray())
        {
            var parameter = Assert.IsAssignableFrom<IEffectNumericParameter>(field.DataContext);
            foreach (var lower in new[] { true, false })
            {
                var before = vm.Project;
                var boundary = lower ? parameter.EditMinimum : parameter.EditMaximum;
                window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
                field.Focus(); Layout();
                field.Text = (boundary + (lower ? -1000 : 1000)).ToString(CultureInfo.InvariantCulture);
                Enter(window);
                Assert.InRange(Math.Abs(parameter.EditValue - boundary), 0, 0.001);
                Assert.DoesNotContain("invalid", field.Classes);
                Assert.Equal(parameter.ValueText, field.Text);
                var after = vm.Project;
                window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout();
                Assert.Same(after, vm.Project);
                if (!ReferenceEquals(before, after))
                {
                    vm.Undo(); Assert.Same(before, vm.Project);
                    vm.Redo(); Assert.Same(after, vm.Project);
                    vm.Undo();
                }
            }
        }
        Close(vm, window);
    }

    [AvaloniaTheory]
    [InlineData("escape")]
    [InlineData("blur")]
    [InlineData("enter")]
    public async Task ExtremeFiniteEntryClampsOnlyWhenCommitted(string action)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false); vm.AddEffect(EffectKind.Gain);
        var before = vm.Project;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal }; window.Show(); Layout();
        var field = window.GetVisualDescendants().OfType<EffectParameterValue>().Single();
        field.Focus(); Layout(); field.Text = "1e300";
        Assert.Same(before, vm.Project);
        if (action == "escape") Escape(window);
        else if (action == "enter") Enter(window);
        else { window.FindControl<GridSplitter>("InspectorSplitter")!.Focus(); Layout(); }
        Assert.DoesNotContain("invalid", field.Classes);
        if (action == "escape") Assert.Same(before, vm.Project);
        else
        {
            Assert.Equal(16, ((GainEffectEditorViewModel)field.DataContext!).Value);
            Assert.Equal("+24.0824 dB", field.Text);
            vm.Undo(); Assert.Same(before, vm.Project);
        }
        Close(vm, window);
    }
}
