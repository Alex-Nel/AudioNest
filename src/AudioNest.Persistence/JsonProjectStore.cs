using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioNest.Application;
using AudioNest.Domain;

namespace AudioNest.Persistence;

/// <summary>
/// Versioned JSON plus a sibling content-addressed media directory. Media is copied
/// before atomically publishing JSON, so an interrupted save preserves the old project.
/// No media garbage collection: history and other projects may still reference it.
/// </summary>
public sealed class JsonProjectStore : IProjectStore
{
    /// <summary>Copy referenced media into a portable sibling directory, then publish project JSON.</summary>
    public async Task SaveAsync(AudioProject project, string path, CancellationToken cancellationToken = default)
    {
        project.Validate();

        // Normalize the destination before deriving its project-owned media directory.
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var mediaDirectory = Path.Combine(directory, Path.GetFileName(path) + ".media");
        Directory.CreateDirectory(mediaDirectory);

        var assets = ImmutableArray.CreateBuilder<AudioAsset>();

        // Content hashes let split clips and repeated saves reuse media without rewriting originals.
        foreach (var asset in project.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var source = File.OpenRead(asset.Path);

            var hash = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken)).ToLowerInvariant();
            var extension = Path.GetExtension(asset.Path).ToLowerInvariant();
            var destination = Path.Combine(mediaDirectory, hash + extension);

            if (!File.Exists(destination))
            {
                Hardware.AudioDiskSpace.Require(mediaDirectory, source.Length, "project media");
                // Copy to a unique temporary path so cancelled/failed writes cannot
                // leave a partially written file under its content-addressed name.
                var copying = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    source.Position = 0;
                    await using (var target = new FileStream(copying, FileMode.CreateNew, FileAccess.Write))
                    {
                        await source.CopyToAsync(target, cancellationToken);
                        await target.FlushAsync(cancellationToken);
                        target.Flush(true);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(copying, destination, false);
                }
                finally { if (File.Exists(copying)) File.Delete(copying); }
            }

            // Store portable relative paths; the in-memory project retains its original paths.
            assets.Add(asset with { Path = Path.GetRelativePath(directory, destination).Replace('\\', '/') });
        }

        var portable = project with { Assets = assets.ToImmutable() };

        // Publish JSON last: the previous project remains valid even if media copy/serialization fails.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                await JsonSerializer.SerializeAsync(stream, portable, ProjectJsonContext.Default.AudioProject, cancellationToken);
                if (stream.Position > 16 * 1024 * 1024)
                    throw new InvalidDataException("Project metadata exceeds 16 MB. Reduce embedded plugin state.");
                await stream.FlushAsync(cancellationToken);
                stream.Flush(true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /// <summary>Read and validate a project, migrating metadata and resolving safe media paths.</summary>
    public async Task<AudioProject> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        await using var stream = File.OpenRead(path);

        // Avoid accidentally deserializing arbitrary-size files as project metadata.
        if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("Project metadata exceeds 16 MB.");
        var project = await JsonSerializer.DeserializeAsync(stream, ProjectJsonContext.Default.AudioProject, cancellationToken) ?? throw new InvalidDataException("Empty project.");

        // V2 added track layout; V3 clip mix; V4 track volume/dynamics;
        // V5 adds noise reduction/amplifier; V6 creative effects; V7 plugin state;
        // V8 embeds applied effect packages. Older sources
        // retain their sound via defaults, and remain unchanged on disk until Save.
        if (project.Version is >= 1 and <= 7) project = project with { Version = AudioProject.CurrentVersion };
        project.Validate();

        var directory = Path.GetDirectoryName(path)!;
        var assets = ImmutableArray.CreateBuilder<AudioAsset>();

        // Resolve only paths within this project's directory; JSON must not redirect arbitrary I/O.
        foreach (var asset in project.Assets)
        {
            if (Path.IsPathRooted(asset.Path))
                throw new InvalidDataException("Project media paths must be relative.");

            var resolved = Path.GetFullPath(Path.Combine(directory, asset.Path));
            var relative = Path.GetRelativePath(directory, resolved);

            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Project media path escapes the project directory.");

            if (!File.Exists(resolved))
                throw new FileNotFoundException($"Missing project audio: {asset.Path}", resolved);

            assets.Add(asset with { Path = resolved });
        }

        return project with { Assets = assets.ToImmutable() };
    }
}

// Explicit serialization metadata keeps persistence compatible with trimming and Native AOT.
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AudioProject))]
internal partial class ProjectJsonContext : JsonSerializerContext;
