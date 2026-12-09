using System.Collections.Immutable;
using System.Text.Json;
using AudioNest.Domain;

namespace AudioNest.Persistence;

public sealed record EffectPackageDocument(int Version, ImmutableArray<EffectPackageDefinition> Packages);

/// <summary>Local, atomically published library. Does not mutate any project.</summary>
public sealed class EffectPackageLibrary
{
    public const int FileVersion = 1;
    public const string FileExtension = ".audiopack";
    public const int MaximumBytes = 16 * 1024 * 1024;
    private readonly string _path;
    private ImmutableArray<EffectPackageDefinition> _packages = [];
    private readonly List<ImmutableArray<EffectPackageDefinition>> _undo = [];
    private readonly Stack<ImmutableArray<EffectPackageDefinition>> _redo = [];

    public EffectPackageLibrary(string directory)
    {
        _path = Path.Combine(directory, "effect-packages.json");
        try { if (File.Exists(_path)) _packages = Read(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { LoadError = $"Cannot read effect package library: {ex.Message}"; }
    }
    public string? LoadError { get; }
    public int Revision { get; private set; }
    public bool CanUndo => _undo.Count > 0 && LoadError is null;
    public bool CanRedo => _redo.Count > 0 && LoadError is null;
    public IReadOnlyList<EffectPackageDefinition> Packages => _packages;
    public event Action? Changed;
    public EffectPackageDefinition? Find(Guid id) => _packages.FirstOrDefault(p => p.Id == id);

    public void Save(EffectPackageDefinition definition)
    {
        definition.Validate();
        definition = definition with { Name = definition.Name.Trim(), Description = definition.Description.Trim() };
        definition.Validate();
        var index = _packages.IndexOf(Find(definition.Id)!);
        Publish(index < 0 ? _packages.Add(definition) : _packages.SetItem(index, definition));
    }
    public void Delete(Guid id) => Publish(_packages.RemoveAll(p => p.Id == id));

    public void MoveBefore(Guid id, Guid? beforeId)
    {
        if (id == beforeId) return;
        var source = _packages.IndexOf(Find(id)!);
        var boundary = beforeId is { } next ? _packages.IndexOf(Find(next)!) : _packages.Length;
        if (source < 0 || boundary < 0) return;
        var destination = boundary > source ? boundary - 1 : boundary;
        if (source == destination) return;
        Publish(_packages.RemoveAt(source).Insert(destination, _packages[source]));
    }
    public EffectPackageDefinition Duplicate(Guid id)
    {
        var source = Find(id) ?? throw new InvalidOperationException("Package no longer exists.");
        var name = source.Name.Length > 113 ? source.Name[..113] : source.Name;
        var copy = source with { Id = Guid.NewGuid(), Name = name + " (copy)", Effects = EffectPackages.Copy(source.Effects) };
        Save(copy);
        return copy;
    }

    public void Import(string path)
    {
        // Imported IDs never overwrite the local library, even if a file was
        // exported here. Replacement is a separate explicit user action.
        var imported = Read(path).Select(p => p with { Id = Guid.NewGuid(), Effects = EffectPackages.Copy(p.Effects) });
        Publish(_packages.AddRange(imported));
    }
    public void Export(Guid id, string path)
    {
        var package = Find(id) ?? throw new InvalidOperationException("Package no longer exists.");
        Write(path, [package]);
    }

    // Disk publication precedes in-memory/history updates, including undo/redo.
    // A failed write must not make the UI report a library state that was never saved.
    private void Publish(ImmutableArray<EffectPackageDefinition> packages)
    {
        if (LoadError is not null) throw new InvalidDataException(LoadError);
        if (_packages.AsSpan().SequenceEqual(packages.AsSpan())) return;
        Write(_path, packages);
        _undo.Add(_packages);
        if (_undo.Count > 100) _undo.RemoveAt(0);
        _redo.Clear();
        _packages = packages;
        Revision++;
        Changed?.Invoke();
    }

    public void Undo()
    {
        if (!CanUndo) return;
        var previous = _undo[^1];
        Write(_path, previous);
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Push(_packages);
        _packages = previous;
        Revision++;
        Changed?.Invoke();
    }

    public void Redo()
    {
        if (!CanRedo) return;
        var next = _redo.Peek();
        Write(_path, next);
        _redo.Pop();
        _undo.Add(_packages);
        _packages = next;
        Revision++;
        Changed?.Invoke();
    }

    private static void Validate(EffectPackageDocument document)
    {
        if (document.Version != FileVersion || document.Packages.IsDefault || document.Packages.Length > 1024)
            throw new InvalidDataException("Unsupported or invalid effect package file.");
        var ids = new HashSet<Guid>();
        foreach (var package in document.Packages)
        {
            if (package is null || !ids.Add(package.Id)) throw new InvalidDataException("Invalid or duplicate package identity.");
            package.Validate();
        }
    }
    public static ImmutableArray<EffectPackageDefinition> Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("Effect package metadata exceeds 16 MB.");
        var document = JsonSerializer.Deserialize(stream, EffectPackageJson.Default.EffectPackageDocument)
            ?? throw new InvalidDataException("Empty effect package file.");
        Validate(document);
        return document.Packages;
    }

    private static void Write(string path, ImmutableArray<EffectPackageDefinition> packages)
    {
        var document = new EffectPackageDocument(FileVersion, packages);
        Validate(document);
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, document, EffectPackageJson.Default.EffectPackageDocument);
                if (stream.Position > MaximumBytes) throw new InvalidDataException("Effect package metadata exceeds 16 MB.");
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
