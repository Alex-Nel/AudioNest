using System.Text.Json;
using System.Text.Json.Serialization;
using AudioNest.Domain;
using PluginUI.Host;
using PluginUI.Host.Catalog;
using PluginUI.Host.Vst2;

namespace AudioNest.Plugins;

public enum PluginParallelMode { Automatic, Enabled, Disabled }

// Installation paths and scan diagnostics are local catalog data, never embedded in project effects.
public sealed record PluginRegistration(PluginDescription Description, bool Enabled = true)
{
    public PluginParallelMode ParallelMode { get; init; }
    public string? VerifiedBinary { get; init; }

    // Match the actual platform binary, including inside VST3 bundles. A
    // normal scan establishes availability only, never parallel safety.
    internal string? BinaryStamp()
    {
        try
        {
            var file = new FileInfo(PluginScanner.ModuleBinary(Description.Path, Description.Format));
            return file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public bool Verified => VerifiedBinary is not null && VerifiedBinary == BinaryStamp();
    internal bool AllowsParallel => Available && (ParallelMode == PluginParallelMode.Enabled ||
        ParallelMode == PluginParallelMode.Automatic && Verified);

    /// <summary>Project-safe plugin identity without its machine-local installation path.</summary>
    public PluginSpec Specification => new(Description.Format == PluginFormat.Vst2 ? PluginTechnology.Vst2 : PluginTechnology.Vst3,
        Description.ClassId, Description.Name, Description.Vendor);

    // Failed scans may have no class ID; retain their file path as a diagnostic entry key.
    public string Key => string.IsNullOrEmpty(Description.ClassId) ? Description.Path : Specification.Key;
    public bool Supported => Description.Status == PluginStatus.Ok && !Description.IsInstrument &&
        Description.InputChannels is 1 or 2 && Description.OutputChannels is 1 or 2 &&
        !string.IsNullOrWhiteSpace(Description.ClassId);

    public bool Available => Enabled && Supported && (File.Exists(Description.Path) || Directory.Exists(Description.Path));

    public string Status => Description.Status == PluginStatus.Failed ? PluginDiagnostics.Failure(Description.Error) :
        !Supported ? Description.Error ?? (Description.IsInstrument ? "Instrument (effects only)" : "Unsupported channel layout") :
        !Enabled ? "Disabled" : !Available ? "Missing file" : "Enabled";

    public override string ToString() => $"{Description.Name} · {Description.Format} · {Description.Vendor} — " +
        (Description.Status == PluginStatus.Failed ? "Scan failed — select for details" : Status);
}

/// <summary>Explicit registrations, never executable paths supplied by project files.</summary>
public sealed partial class PluginRegistry
{
    private readonly string _path;
    private readonly string _parallelPath;
    private volatile List<PluginRegistration> _entries = [];

    /// <summary>Register VST 2 hosting and load the local catalog, retaining read failures for display.</summary>
    public PluginRegistry(string directory)
    {
        Vst2Hosting.Register();
        _path = Path.Combine(directory, "plugins.json");
        _parallelPath = Path.Combine(directory, "parallel-vst.json");
        try
        {
            if (File.Exists(_path))
                _entries = JsonSerializer.Deserialize(File.ReadAllText(_path), PluginRegistryJson.Default.ListPluginRegistration)
                    ?? throw new InvalidDataException("Empty plugin registry.");
            if (_entries.Any(e => e is null || e.Description is null)) throw new InvalidDataException("Invalid plugin registry.");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            ParallelEnabled = false;
            LoadError = $"Cannot read plugin registry {_path}: {ex.Message}";
            return;
        }
        // A damaged scheduling preference must not prevent catalog repairs.
        try
        {
            if (File.Exists(_parallelPath))
                ParallelEnabled = JsonSerializer.Deserialize(File.ReadAllText(_parallelPath), PluginRegistryJson.Default.Boolean);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            ParallelEnabled = false;
        }
    }

    public string? LoadError { get; }
    public bool ParallelEnabled { get; private set; } = true;
    public int Revision { get; private set; }
    public IReadOnlyList<PluginRegistration> Entries => _entries;
    public IEnumerable<PluginRegistration> EnabledEffects => _entries.Where(e => e.Available).OrderBy(e => e.Description.Name);
    public event Action? Changed;

    /// <summary>Resolve a project identity only against explicitly registered local plugins.</summary>
    public PluginRegistration? Find(PluginSpec spec) => _entries.FirstOrDefault(e => e.Key == spec.Key);

    /// <summary>Describe local availability, or explain how to register a missing plugin.</summary>
    public string Status(PluginSpec spec) => Find(spec)?.Status ?? "Not registered — add this plugin in Tools → Plugin manager";

    /// <summary>Persist an enable choice without permitting unsupported entries to become enabled.</summary>
    public void SetEnabled(PluginRegistration entry, bool enabled) =>
        Publish(_entries.Select(e => e.Key == entry.Key ? e with { Enabled = enabled && e.Supported } : e).ToList());

    // Scheduling changes apply to future work. They do not invalidate cached
    // samples or trigger a project refresh while the manager is open.
    public void SetParallelEnabled(bool enabled)
    {
        Save(_parallelPath, JsonSerializer.Serialize(enabled, PluginRegistryJson.Default.Boolean));
        ParallelEnabled = enabled;
    }

    public void SetParallelMode(PluginRegistration entry, PluginParallelMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        ChangeScheduling(entry, entry with { ParallelMode = mode });
    }

    private void ChangeScheduling(PluginRegistration entry, PluginRegistration replacement)
    {
        if (!_entries.Contains(entry)) throw new InvalidOperationException("Plugin registration changed. Select it again.");
        Publish(_entries.Select(e => e == entry ? replacement : e).ToList(), schedulingOnly: true);
    }

    /// <summary>Unregister a catalog entry without deleting its installed files.</summary>
    public void Remove(PluginRegistration entry) => Publish(_entries.Where(e => e.Key != entry.Key).ToList());

    // One native module may expose several effect classes; replace a module's results as a group.
    /// <summary>Merge completed module scans while preserving plugin identities and user disable choices.</summary>
    public void Merge(IEnumerable<PluginDescription> descriptions)
    {
        var next = _entries.ToList();
        foreach (var group in descriptions.GroupBy(d => d.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            var oldModule = next.Where(e => string.Equals(e.Description.Path, group.Key,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).ToArray();

            next.RemoveAll(e => oldModule.Contains(e));

            if (group.First() is { Status: PluginStatus.Failed, ClassId.Length: 0 } failure && oldModule.Length > 0)
            {
                foreach (var old in oldModule)
                {
                    var description = old.Description;

                    // Retain identity/enable choice through a failed rescan, while
                    // preventing the previous successful entry from being loaded.
                    next.Add(old with
                    {
                        VerifiedBinary = null,
                        Description = new PluginDescription
                        {
                            Path = description.Path,
                            ClassId = description.ClassId,
                            Format = description.Format,
                            Name = description.Name,
                            Vendor = description.Vendor,
                            Category = description.Category,
                            InputChannels = description.InputChannels,
                            OutputChannels = description.OutputChannels,
                            Status = PluginStatus.Failed,
                            Error = failure.Error,
                            Architecture = description.Architecture
                        }
                    });
                }

                continue;
            }

            foreach (var description in group)
            {
                var added = new PluginRegistration(description);
                var previous = _entries.FirstOrDefault(e => e.Key == added.Key);

                // Preserve explicit disable choices across scans and relocated installations.
                next.RemoveAll(e => e.Key == added.Key);
                var sameModule = previous is not null && oldModule.Contains(previous);
                next.Add(added with
                {
                    Enabled = added.Supported && (previous?.Enabled ?? true),
                    ParallelMode = sameModule || previous?.ParallelMode == PluginParallelMode.Disabled
                        ? previous!.ParallelMode : PluginParallelMode.Automatic,
                    VerifiedBinary = sameModule && previous!.Verified && description.Version == previous.Description.Version
                        ? previous.VerifiedBinary : null
                });
            }
        }

        Publish(next);
    }

    // Notify consumers only after the replacement registry has reached disk.
    /// <summary>Replace catalog JSON before publishing its in-memory revision and change event.</summary>
    private void Publish(List<PluginRegistration> entries, bool schedulingOnly = false)
    {
        Save(_path, JsonSerializer.Serialize(entries, PluginRegistryJson.Default.ListPluginRegistration));
        _entries = entries;
        if (schedulingOnly) return;
        Revision++;
        Changed?.Invoke();
    }

    private void Save(string path, string json)
    {
        if (LoadError is not null) throw new InvalidDataException(LoadError);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /// <summary>Create a scanner that loads native modules in a helper process, not the UI process.</summary>
    public static IModuleScanner CreateScanner(string executable, params string[] argumentsPrefix) =>
        new OutOfProcessModuleScanner(executable, argumentsPrefix);

    // Called on a worker; only the helper process loads native code during scans.
    /// <summary>Discover unique modules and collect individual scan failures without stopping the batch.</summary>
    public static IReadOnlyList<PluginDescription> Scan(IEnumerable<string> paths, IModuleScanner scanner, IProgress<string>? progress = null, CancellationToken cancellation = default)
    {
        // A VST 3 module may be a bundle directory; ordinary folders are searched for modules.
        var modules = new Dictionary<string, PluginFormat>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var path in paths.Select(Path.GetFullPath))
        {
            if (path.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase)) modules[path] = PluginFormat.Vst3;
            else if (File.Exists(path)) modules[path] = PluginFormat.Vst2;
            else if (Directory.Exists(path))
                foreach (var module in PluginScanner.FindModules(new HostSettings { Folders = [path] }))
                    modules[module.Path] = module.Format;
        }

        var found = new List<PluginDescription>();
        foreach (var (path, format) in modules)
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Report(path);

            try
            {
                var architecture = ModuleArchitectures.Of(path, format);
                if (!ModuleArchitectures.CanLoad(architecture))
                    throw new NotSupportedException(ModuleArchitectures.IncompatibilityMessage(architecture));
                var plugins = scanner.Scan(path, format, TimeSpan.FromSeconds(30));
                foreach (var plugin in plugins)
                {
                    plugin.Path = path;
                    plugin.Architecture = architecture;
                    found.Add(plugin);
                }
                if (plugins.Count == 0) throw new InvalidDataException("No plugins found in module.");
            }
            
            // Represent an unloadable module as a diagnostic entry so later modules still scan.
            catch (Exception ex)
            {
                found.Add(new PluginDescription
                {
                    Path = path,
                    Format = format,
                    Name = Path.GetFileNameWithoutExtension(path),
                    Status = PluginStatus.Failed,
                    Error = ex.Message
                });
            }
        }

        return found;
    }
}

/// <summary>AOT-safe JSON metadata for local registrations, excluding derived availability properties.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(List<PluginRegistration>))]
[JsonSerializable(typeof(bool))]
internal partial class PluginRegistryJson : JsonSerializerContext;
