using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Minnex.Node.Runtime;

/// <summary>Whether a model can be used. Missing files are a state, not an error.</summary>
public enum ModelInstallState
{
    /// <summary>A file of the model is not in the pack store.</summary>
    NotInstalled,

    /// <summary>Every file is present with its pinned size; the checksums are checked on first load.</summary>
    Installed,

    /// <summary>The checksums are being checked.</summary>
    Verifying,

    /// <summary>Every file matched its pinned checksum.</summary>
    Ready,

    /// <summary>A file has another size or checksum than the pinned one, or could not be read.</summary>
    Failed,
}

public sealed record ModelStatus(
        string Id,
        string DisplayName,
        ModelKind Kind,
        string Licence,
        string Source,
        string? Revision,
        long TotalBytes,
        int? InputSize,
        int? EmbeddingDimension,
        ModelInstallState State,
        string? Reason);

/// <summary>A model that cannot be loaded, with its state and why.</summary>
public sealed class ModelUnavailableException : Exception
{
    public ModelUnavailableException(string modelId, ModelInstallState state, string reason)
            : base(reason)
    {
        ModelId = modelId;
        State = state;
    }

    public string ModelId { get; }

    public ModelInstallState State { get; }
}

/// <summary>A model whose files all matched their pins, with their full paths.</summary>
public sealed class VerifiedModel
{
    internal VerifiedModel(ModelDefinition definition, string directory)
    {
        Definition = definition;
        Directory = directory;
    }

    public ModelDefinition Definition { get; }

    public string Directory { get; }

    public string Id => Definition.Id;

    public string PathOf(ModelFileRole role) => ModelRegistry.FullPath(Directory, Definition.File(role));
}

/// <summary>
/// The local models in one pack store: each in its pack version's folder, <c>&lt;root&gt;/&lt;id&gt;/&lt;version&gt;-&lt;sha8&gt;</c>
/// (packs contract, store layout). A model is loaded only after every one of its files
/// matched the pinned size and SHA-256. A file is hashed once per process for as long as its size
/// and write time stay the same; a model that failed is checked again when a file changes.
/// </summary>
public sealed class ModelRegistry
{
    private const int HashBufferBytes = 1 << 20;

    private readonly IReadOnlyDictionary<string, ModelDefinition> models;
    private readonly ConcurrentDictionary<string, FileCheck> checkedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<ModelFailure?>> verifications = new(StringComparer.Ordinal);

    public ModelRegistry(string root, IReadOnlyList<ModelDefinition>? models = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        this.models = (models ?? ModelCatalog.Models).ToDictionary(model => model.Id, StringComparer.Ordinal);
    }

    public string Root { get; }

    public IReadOnlyList<ModelDefinition> Models => models.Values.OrderBy(model => model.Id, StringComparer.Ordinal).ToArray();

    public ModelDefinition Definition(string modelId) =>
            models.TryGetValue(modelId, out var model)
                    ? model
                    : throw new ArgumentException($"Unknown model '{modelId}'.", nameof(modelId));

    /// <summary>The state of every known model. It reads file sizes only; it never hashes.</summary>
    public IReadOnlyList<ModelStatus> List() => Models.Select(model => Status(model.Id)).ToArray();

    /// <summary>The state of one model. It reads file sizes only; it never hashes.</summary>
    public ModelStatus Status(string modelId)
    {
        var model = Definition(modelId);
        var directory = DirectoryOf(model);
        var (state, reason) = Describe(model, directory);
        return new ModelStatus(
                model.Id,
                model.DisplayName,
                model.Kind,
                model.Licence,
                model.Source,
                model.Revision,
                model.TotalBytes,
                model.InputSize,
                model.EmbeddingDimension,
                state,
                reason);
    }

    /// <summary>
    /// Checks every file of the model against its pin and returns the verified model. Concurrent
    /// callers share one check. Throws <see cref="ModelUnavailableException"/> when a file is
    /// missing, has another size or checksum, or cannot be read.
    /// </summary>
    public VerifiedModel Verify(string modelId, CancellationToken cancellationToken = default)
    {
        var model = Definition(modelId);
        var directory = DirectoryOf(model);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var missing = MissingFiles(model, directory);
            if (missing.Count > 0)
            {
                throw new ModelUnavailableException(model.Id, ModelInstallState.NotInstalled, NotInstalledReason(model, missing));
            }

            var verification = verifications.GetOrAdd(model.Id, _ => new Lazy<ModelFailure?>(() => Check(model, directory), LazyThreadSafetyMode.ExecutionAndPublication));
            ModelFailure? failure;
            try
            {
                failure = verification.Value;
            }
            finally
            {
                // The next caller starts from the per-file results, which are kept.
                verifications.TryRemove(new KeyValuePair<string, Lazy<ModelFailure?>>(model.Id, verification));
            }

            if (failure is null)
            {
                if (AllFilesChecked(model, directory, out _))
                {
                    return new VerifiedModel(model, directory);
                }

                // A file changed while it was checked: check it again.
                continue;
            }

            throw new ModelUnavailableException(model.Id, failure.State, failure.Reason);
        }
    }

    /// <summary>The model and file definition of a file under this root, or nulls for a file the catalog does not know.</summary>
    public (ModelDefinition? Model, ModelFileDefinition? File) FindFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        foreach (var model in models.Values)
        {
            var directory = DirectoryOf(model);
            foreach (var file in model.Files)
            {
                if (string.Equals(FullPath(directory, file), fullPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    return (model, file);
                }
            }
        }

        return (null, null);
    }

    internal static string FullPath(string directory, ModelFileDefinition file) =>
            Path.GetFullPath(Path.Combine(directory, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)));

    private string DirectoryOf(ModelDefinition model) => Path.GetFullPath(Path.Combine(Root, model.Folder.Replace('/', Path.DirectorySeparatorChar)));

    private (ModelInstallState State, string? Reason) Describe(ModelDefinition model, string directory)
    {
        var missing = MissingFiles(model, directory);
        if (missing.Count > 0)
        {
            return (ModelInstallState.NotInstalled, NotInstalledReason(model, missing));
        }

        foreach (var file in model.Files)
        {
            var length = new FileInfo(FullPath(directory, file)).Length;
            if (length != file.ByteSize)
            {
                return (ModelInstallState.Failed, SizeReason(model, file, length));
            }
        }

        if (verifications.TryGetValue(model.Id, out var running) && !running.IsValueCreated)
        {
            return (ModelInstallState.Verifying, null);
        }

        if (AllFilesChecked(model, directory, out var failedFile))
        {
            return (ModelInstallState.Ready, null);
        }

        return failedFile is not null
                ? (ModelInstallState.Failed, ChecksumReason(model, failedFile))
                : (ModelInstallState.Installed, null);
    }

    /// <summary>
    /// True when every file was hashed with its current size and write time and matched. Otherwise
    /// <paramref name="failedFile"/> names a file whose current bytes are known not to match.
    /// </summary>
    private bool AllFilesChecked(ModelDefinition model, string directory, out ModelFileDefinition? failedFile)
    {
        failedFile = null;
        var allGood = true;
        foreach (var file in model.Files)
        {
            var path = FullPath(directory, file);
            if (!checkedFiles.TryGetValue(path, out var check) || !check.Matches(Stamp(path)))
            {
                allGood = false;
                continue;
            }

            if (!check.Good)
            {
                failedFile = file;
                return false;
            }
        }

        return allGood;
    }

    private ModelFailure? Check(ModelDefinition model, string directory)
    {
        var results = new ModelFailure?[model.Files.Count];
        Parallel.For(0, model.Files.Count, index => results[index] = CheckFile(model, model.Files[index], directory));
        return results.FirstOrDefault(result => result is not null);
    }

    private ModelFailure? CheckFile(ModelDefinition model, ModelFileDefinition file, string directory)
    {
        var path = FullPath(directory, file);
        try
        {
            var stamp = Stamp(path);
            if (stamp.Length != file.ByteSize)
            {
                return new ModelFailure(ModelInstallState.Failed, SizeReason(model, file, stamp.Length));
            }

            if (checkedFiles.TryGetValue(path, out var known) && known.Matches(stamp))
            {
                return known.Good ? null : new ModelFailure(ModelInstallState.Failed, ChecksumReason(model, file));
            }

            string sha256;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, HashBufferBytes, FileOptions.SequentialScan))
            {
                sha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
            }

            var good = string.Equals(sha256, file.Sha256, StringComparison.Ordinal);
            checkedFiles[path] = new FileCheck(stamp, good);
            return good ? null : new ModelFailure(ModelInstallState.Failed, ChecksumReason(model, file));
        }
        catch (FileNotFoundException)
        {
            return new ModelFailure(ModelInstallState.NotInstalled, NotInstalledReason(model, new[] { file.RelativePath }));
        }
        catch (DirectoryNotFoundException)
        {
            return new ModelFailure(ModelInstallState.NotInstalled, NotInstalledReason(model, new[] { file.RelativePath }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ModelFailure(ModelInstallState.Failed, $"{model.DisplayName}: {file.RelativePath} could not be read: {ex.Message}");
        }
    }

    private static IReadOnlyList<string> MissingFiles(ModelDefinition model, string directory) =>
            model.Files.Where(file => !File.Exists(FullPath(directory, file))).Select(file => file.RelativePath).ToArray();

    private static FileStamp Stamp(string path)
    {
        var info = new FileInfo(path);
        return new FileStamp(info.Length, info.LastWriteTimeUtc);
    }

    private static string NotInstalledReason(ModelDefinition model, IReadOnlyList<string> missing) =>
            $"{model.DisplayName} is not installed: {string.Join(", ", missing)} missing in {model.Folder}.";

    private static string SizeReason(ModelDefinition model, ModelFileDefinition file, long length) =>
            $"{model.DisplayName}: {file.RelativePath} has {length} bytes; the pinned file has {file.ByteSize}.";

    private static string ChecksumReason(ModelDefinition model, ModelFileDefinition file) =>
            $"{model.DisplayName}: {file.RelativePath} does not match its pinned SHA-256 {file.Sha256}.";

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);

    private sealed record FileCheck(FileStamp Stamp, bool Good)
    {
        public bool Matches(FileStamp current) => Stamp == current;
    }

    private sealed record ModelFailure(ModelInstallState State, string Reason);
}
