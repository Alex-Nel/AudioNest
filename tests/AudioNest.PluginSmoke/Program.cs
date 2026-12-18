using AudioNest.Desktop;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PluginUI.Host;
using PluginUI.Host.Catalog;

namespace AudioNest.PluginSmoke;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => AppBuilder.Configure<SmokeApplication>().UsePlatformDetect()
        .StartWithClassicDesktopLifetime(args);
}

// Real desktop/native windows complement headless tests and catch trimming/AOT integration failures.
public sealed class SmokeApplication : Avalonia.Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            var shell = new Window { Title = "AudioNest native plugin smoke", Width = 360, Height = 180 };
            lifetime.MainWindow = shell;
            shell.Opened += async (_, _) =>
            {
                var directory = Path.Combine(lifetime.Args![0], "smoke-registry-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var registry = new PluginRegistry(directory);
                    // Exercise Cancel and Apply separately, then load the saved state into a fresh instance.
                    foreach (var (module, format) in new[]
                    {
                        ("vst2/TestVst2.dll", PluginFormat.Vst2),
                        ("vst3/TestGain.vst3", PluginFormat.Vst3)
                    })
                    {
                        registry.Merge(new InProcessModuleScanner().Scan(Path.Combine(lifetime.Args[0], module), format, TimeSpan.FromSeconds(30)));
                        var registration = registry.EnabledEffects.Single(p => p.Description.Format == format);
                        var saved = registration.Specification;
                        var cycles = int.TryParse(Environment.GetEnvironmentVariable("AUDIONEST_EDITOR_CYCLES"), out var requested)
                            ? Math.Clamp(requested, 1, 100) : 1;
                        var instances = new List<WeakReference>();
                        for (var iteration = 0; iteration < cycles * 2; iteration++)
                        {
                            var apply = iteration % 2 == 1;
                            using var session = PluginSession.OpenForEditing(registration, saved);
                            instances.Add(new WeakReference(session.Instance));
                            using var editor = new PluginEditorWindow(session, 48000);
                            var result = editor.ShowDialog<string?>(shell);
                            await Task.Delay(400);
                            if (editor.TryGetPlatformHandle()?.Handle is not { } handle || handle == 0)
                                throw new InvalidOperationException("Editor has no native window.");
                            var note = editor.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PluginEditorNote");
                            if (note.Inlines?.FirstOrDefault() is not Run { Text: "Note: ", FontWeight: var weight } || weight != Avalonia.Media.FontWeight.Bold)
                                throw new InvalidOperationException("Plugin host note is not clearly labeled.");
                            var footer = editor.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "PluginEditorFooter");
                            var status = editor.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PluginEditorStatus");
                            var cancel = editor.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Cancel"));
                            var gap = cancel.TranslatePoint(default, footer)!.Value.Y - note.TranslatePoint(new Point(0, note.Bounds.Height), footer)!.Value.Y;
                            if (status.IsVisible || Math.Abs(gap - 4) > 1)
                                throw new InvalidOperationException("Plugin footer still reserves excess empty space.");
                            if (editor.GetVisualDescendants().OfType<NativeControlHost>().FirstOrDefault() is { } native)
                            {
                                if (!native.TryUpdateNativeControlPosition()) throw new InvalidOperationException("Native editor did not attach.");
                                var origin = native.TranslatePoint(default, editor)!.Value;
                                var right = editor.ClientSize.Width - origin.X - native.Bounds.Width;
                                if (Math.Abs(origin.X - 8) > 1 || Math.Abs(origin.Y - 8) > 1 || Math.Abs(right - 8) > 1)
                                    throw new InvalidOperationException($"Native editor padding is uneven: {origin.X}, {origin.Y}, {right}.");
                            }
                            else
                            {
                                var slider = editor.GetVisualDescendants().OfType<Slider>().First();
                                slider.Value = 0.625;
                            }
                            var parameter = session.Instance.FindParameter("Gain")!;
                            session.Instance.SetParameter(parameter.Id, 0.625);
                            var button = editor.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, apply ? "Apply" : "Cancel"));
                            if (!button.IsEnabled) throw new InvalidOperationException("Plugin editor reported an error.");
                            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var state = await result;
                            if (apply)
                            {
                                if (string.IsNullOrEmpty(state)) throw new InvalidOperationException("Apply did not capture plugin state.");
                                saved = saved with { State = state };
                            }
                            else if (state is not null) throw new InvalidOperationException("Cancel returned modified state.");
                        }

                        // The final instance can remain rooted in the async state machine.
                        // Prior iterations should not accumulate as windows are reopened.
                        if (cycles > 1)
                        {
                            await Task.Delay(100);
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
                            GC.Collect();
                            var retained = instances.Take(instances.Count - 1).Count(reference => reference.IsAlive);
                            Console.WriteLine($"{format}: {instances.Count} editor opens, {retained} earlier instances retained.");
                            if (retained != 0) throw new InvalidOperationException("Plugin instances survived editor disposal.");
                        }

                        using (var restored = new PluginSession(registration, saved))
                            if (Math.Abs(restored.Instance.GetParameter(restored.Instance.FindParameter("Gain")!.Id) - 0.625) > 0.0001)
                                throw new InvalidOperationException("Editor state did not restore.");
                        var output = new PluginAudioRenderer(registry).Render(saved, Enumerable.Repeat(0.1f, 4096).ToArray(), 48000);
                        if (output.Any(s => !float.IsFinite(s)) || output.Max() <= 0.1f)
                            throw new InvalidOperationException("Native processing did not apply the edited gain.");
                        var storage = new AudioStorage(directory, 0);
                        using var input = storage.Create(new(48000, 2));
                        input.Append(Enumerable.Repeat(0.1f, output.Length).ToArray());
                        using var source = input.Complete();
                        var asset = new AudioAsset(Guid.NewGuid(), "smoke.wav", source.FrameCount);
                        var clip = new AudioClip { AssetId = asset.Id, Length = asset.FrameCount, Effects = [new(EffectKind.Plugin, 0, Plugin: saved)] };
                        var project = new AudioProject { Assets = [asset], Tracks = [new AudioTrack { Clips = [clip] }] };
                        using var cache = new PluginRenderCache(new PluginAudioRenderer(registry), registry);
                        using var worker = cache.Fork(storage);
                        using var plan = await worker.PrepareAsync(project, _ => source, null, default);
                        var baked = new float[output.Length];
                        plan.Render(0, baked);
                        if (!baked.AsSpan().SequenceEqual(output))
                            throw new InvalidOperationException("Disk bake differs from native in-memory processing.");
                        if (PluginRegistry.ParallelSupported)
                        {
                            registry.SetParallelMode(registration, PluginParallelMode.Enabled);
                            var next = clip with { Id = Guid.NewGuid(), Start = clip.Length };
                            var pair = project with { Tracks = [new AudioTrack { Clips = [clip, next] }] };
                            using var parallel = cache.Fork(storage);
                            using var prepared = await parallel.PrepareAsync(pair, _ => source, null, default);
                            var actual = new float[output.Length * 2];
                            prepared.Render(0, actual);
                            if (!actual.AsSpan(0, output.Length).SequenceEqual(output) || !actual.AsSpan(output.Length).SequenceEqual(output))
                                throw new InvalidOperationException("Native parallel disk renders differ from serial processing.");
                            registry.SetParallelMode(registry.Find(saved)!, PluginParallelMode.Automatic);
                            Console.WriteLine($"{format}: Native AOT parallel disk renders matched serial audio.");
                        }
                        Console.WriteLine($"{format}: native window, {(format == PluginFormat.Vst2 ? "attached editor" : "generic editor")}, Cancel/Apply, state restore, processing, disposal passed.");
                    }
                    // Verify native-created UI surfaces before running project/package integration checks.
                    var manager = new PluginManagerWindow(registry);
                    manager.Show(shell);
                    await Task.Delay(150);
                    var rows = manager.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("pluginListRow")).ToArray();
                    var managerNote = manager.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PluginManagerNote");
                    if (rows.Length != registry.Entries.Count || rows.Any(r => r.BorderThickness.Bottom != 1 ||
                            r.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Classes.Contains("pluginStatus")) != 1) ||
                        managerNote.Text?.Contains("Scans run in separate processes", StringComparison.Ordinal) == true)
                        throw new InvalidOperationException("Native plugin-manager rows/status/footer failed.");
                    var managerFrame = manager.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PluginListBox");
                    var managerDetails = manager.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PluginManagerDetails");
                    var managerList = manager.GetVisualDescendants().OfType<ListBox>().Single();
                    var selectedPlugin = managerList.Items.OfType<PluginRegistration>().First(p => p.Available);
                    managerList.SelectedItem = selectedPlugin;
                    if (managerFrame.BorderThickness.Left != 1 || managerDetails.MinHeight != 36 ||
                        !managerDetails.IsVisible || managerDetails.Text != selectedPlugin.Description.Path)
                        throw new InvalidOperationException("Native plugin-manager frame/location reservation failed.");
                    managerList.SelectedItem = null;
                    if (!managerDetails.IsVisible || managerDetails.Text != "")
                        throw new InvalidOperationException("Native plugin-manager cleared location reservation failed.");
                    manager.Close();
                    var shortcuts = new KeyboardShortcutsWindow();
                    shortcuts.Show(shell);
                    await Task.Delay(150);
                    if (shortcuts.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Classes.Contains("shortcutSeparator") && t.Text == "-") != 28)
                        throw new InvalidOperationException("Native shortcuts columns did not render.");
                    shortcuts.Close();
                    var about = new AboutWindow();
                    about.Show(shell);
                    await Task.Delay(150);
                    if (about.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "AboutLogo").Source is not
                        Avalonia.Media.Imaging.Bitmap { PixelSize.Width: >= 512, PixelSize.Height: >= 512 })
                        throw new InvalidOperationException("Native About artwork did not load at high resolution.");
                    about.Close();
                    await PackageSmoke.RunAsync(shell, directory, registry);
                    lifetime.Shutdown(0);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); Dispatcher.UIThread.Post(() => lifetime.Shutdown(1)); }
                finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
