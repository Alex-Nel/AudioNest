using System.Runtime.ExceptionServices;
using AudioNest.Audio;
using AudioNest.Domain;
using PluginUI.Host;
using PluginUI.Host.Vst3;

namespace AudioNest.Plugins;

/// <summary>One group of independent, explicitly permitted offline chains.</summary>
internal sealed class NativeBakeBatch(IReadOnlyDictionary<string, PluginRegistration> registrations,
    Action? prepared = null) : IPluginAudioRenderer
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static volatile int _editorThread;
    private readonly Lock _lifetime = new();
    private readonly Dictionary<string, (Vst3Module Module, Thread Owner)> _modules =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // The editor and serial instances share the same exclusion boundary as
    // a whole batch. A modal editor must never wait on itself during UI reentry.
    internal static void EnterEditor()
    {
        if (!Gate.Wait(0))
            throw new InvalidOperationException("A VST is busy. Finish processing or close the other editor and try again.");
        _editorThread = Environment.CurrentManagedThreadId;
    }

    internal static void EnterRender(CancellationToken token)
    {
        if (_editorThread == Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Close the plugin editor before rendering VST audio.");
        Gate.Wait(token);
    }

    internal static void Exit()
    {
        _editorThread = 0;
        Gate.Release();
    }

    public void Process(PluginSpec specification, IPluginAudioStream audio)
    {
        // Use the same registration that passed the scheduling check, even
        // if another window rescans the catalog while this job is running.
        var entry = registrations[specification.Key];
        PluginSession session;
        lock (_lifetime)
        {
            Vst3Module? module = null;
            if (entry.Description.Format == PluginFormat.Vst3)
            {
                // InitDll/ModuleEntry and the factory host context belong to
                // the module, not to each instance. Load lazily so a restored
                // checkpoint never instantiates a skipped plugin.
                var path = entry.Description.Path;
                if (!_modules.TryGetValue(path, out var loaded))
                {
                    loaded = (Vst3Module.Load(path, "AudioNest"), Thread.CurrentThread);
                    _modules.Add(path, loaded);
                }
                module = loaded.Module;
            }
            session = new PluginSession(entry, specification, module);
        }

        try { PluginAudioRenderer.RenderInstance(session.Instance, specification, audio, prepared); }
        finally { lock (_lifetime) session.Dispose(); }
    }

    internal void Run(int count, Action<int> render, CancellationToken token)
    {
        EnterRender(token);
        try { RunWorkers(count, render, token); }
        finally { Exit(); }
    }

    private void RunWorkers(int count, Action<int> render, CancellationToken token)
    {
        var width = Math.Min(count, OfflineWork.Width);
        var threads = new Thread[width];
        using var finished = new CountdownEvent(width);
        Exception? failure = null;
        var next = -1;

        void Fail(Exception error)
        {
            // A sibling may have observed cancellation before the worker
            // that caused it unwound. Report the original failure.
            lock (_lifetime)
                if (failure is null or OperationCanceledException) Volatile.Write(ref failure, error);
        }

        void Worker()
        {
            try
            {
                while (Volatile.Read(ref failure) is null)
                {
                    token.ThrowIfCancellationRequested();
                    var index = Interlocked.Increment(ref next);
                    if (index >= count) break;
                    OfflineWork.RunWorker(render, index);
                }
            }
            catch (Exception error) { Fail(error); }
            finally
            {
                // No module may exit until all instances have been released.
                // Each module exits on the thread that entered it.
                finished.Signal();
                finished.Wait();
                foreach (var (module, owner) in _modules.Values)
                {
                    if (owner != Thread.CurrentThread) continue;
                    try { lock (_lifetime) module.Dispose(); }
                    catch (Exception error) { Fail(error); }
                }
            }
        }

        var started = 0;
        try
        {
            for (; started < width; started++)
            {
                var thread = new Thread(Worker) { IsBackground = true, Name = "AudioNest VST render" };
                if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
                threads[started] = thread;
                thread.Start();
            }
        }
        catch (Exception error) { Fail(error); }
        finally
        {
            if (started < width) finished.Signal(width - started);
            for (var i = 0; i < started; i++) threads[i].Join();
            _modules.Clear();
        }
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        token.ThrowIfCancellationRequested();
    }
}
