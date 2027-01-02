using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Minnex.Node.Runtime;
using Tjalve.Minnex.Storage;

namespace Minnex.Node.Host.Packs;

/// <summary>
/// The pack store of Minnex Node (minnex.core contracts/packs.md): one store for each user on each machine, outside
/// ~/Minnex, that every app reads. It knows the packs of the Node catalog, installs them from their pinned upstream
/// URLs with resumable downloads and SHA-256 checks, activates a version atomically, keeps license acceptances in the
/// data folder of Node, and moves the store to another folder. Node and the <c>minnex-node packs</c> CLI both use it;
/// a change of the store happens under <c>.lock</c>, and a download under a lock of its staging folder.
/// </summary>
public sealed class PackStore
{
    public const string IndexFileName = "packs.json";
    public const string IndexFormat = "minnex.packs/1";
    public const string ManifestFileName = "minnex.pack.json";
    public const string StagingFolderName = ".staging";
    public const string DownloadLockName = ".download.lock";
    static readonly TimeSpan StagingMaxAge = TimeSpan.FromDays(7);

    readonly IReadOnlyList<PackManifest> _catalog;
    readonly PackDownloader _downloader;
    readonly HttpClient _http;
    readonly Func<string, string?> _env;
    readonly TimeProvider _time;
    readonly IdleTracker? _idle;
    readonly Action<string> _markPacksFolder;
    readonly ConcurrentDictionary<string, InstallProgress> _installs = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, CancellationTokenSource> _installTokens = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, SemaphoreSlim> _stagingGates = new(StringComparer.Ordinal);
    readonly Lock _moveGate = new();
    MoveProgress? _move;

    public PackStore(
        string nodeDataFolder,
        IReadOnlyList<PackManifest> catalog,
        HttpClient http,
        Func<string, string?>? env = null,
        TimeProvider? time = null,
        IdleTracker? idle = null,
        Action<string>? markPacksFolder = null)
    {
        _catalog = catalog;
        _http = http;
        _downloader = new PackDownloader(http);
        _env = env ?? Environment.GetEnvironmentVariable;
        _time = time ?? TimeProvider.System;
        _idle = idle;
        _markPacksFolder = markPacksFolder ?? (folder => MinnexStorage.MarkPacksFolder(folder));
        Acceptances = new Acceptances(nodeDataFolder);
    }

    public Acceptances Acceptances { get; }

    /// <summary>Receives a line for each download that continues with a range request.</summary>
    public Action<string>? DownloadLog
    {
        get => _downloader.Log;
        set => _downloader.Log = value;
    }

    /// <summary>The store folder now, and where it comes from (<c>variable</c>, <c>locations</c> or <c>default</c>).</summary>
    public PackStoreFolder Folder => PackStoreRoot.Describe(_env);

    public string Root => Folder.Path;

    /// <summary>Raised with the full pack whenever an install changes it.</summary>
    public event Action<PackView>? Changed;

    /// <summary>Optional provider returning currently installed/registered apps and their referenced packs.</summary>
    public Func<PackUsageContext>? UsageProvider { get; set; }

    // ---------------------------------------------------------------- the catalog and the state of each pack

    /// <summary>True when <paramref name="id"/> is one of the verified manifests in the Node catalog.</summary>
    public bool IsCatalogPack(string id) =>
        !string.IsNullOrWhiteSpace(id) && _catalog.Any(m => string.Equals(m.Id, id, StringComparison.Ordinal));

    /// <summary>The packs of the Node catalog and of the store, by id.</summary>
    public IReadOnlyList<PackView> List()
    {
        var known = Known();
        var index = ReadIndex(Root);
        return known.Keys.Order(StringComparer.Ordinal).Select(id => View(id, known[id], index)).ToArray();
    }

    public PackView Get(string id)
    {
        var known = Known();
        if (!known.TryGetValue(id, out var versions)) throw NotFound(id);
        return View(id, versions, ReadIndex(Root));
    }

    /// <summary>The manifest of a version, or of the version that an install would choose.</summary>
    public PackManifest Manifest(string id, string? version = null)
    {
        var known = Known();
        if (!known.TryGetValue(id, out var versions)) throw NotFound(id);
        return Choose(id, versions, version, ReadIndex(Root));
    }

    /// <summary>
    /// The manifests by id and version: the Node catalog, the installed versions in the store, and the versions whose
    /// install has started (their manifest is in the staging folder).
    /// </summary>
    Dictionary<string, Dictionary<string, PackManifest>> Known()
    {
        var known = new Dictionary<string, Dictionary<string, PackManifest>>(StringComparer.Ordinal);
        void Add(PackManifest manifest)
        {
            if (!known.TryGetValue(manifest.Id, out var versions)) known[manifest.Id] = versions = new(StringComparer.Ordinal);
            versions.TryAdd(manifest.Version, manifest);
        }

        foreach (var manifest in _catalog) Add(manifest);
        var root = Root;
        foreach (var manifest in ManifestsUnder(root, depth: 2, skip: StagingFolderName)) Add(manifest);
        foreach (var manifest in ManifestsUnder(Path.Combine(root, StagingFolderName), depth: 2, skip: null)) Add(manifest);
        return known;
    }

    static IEnumerable<PackManifest> ManifestsUnder(string root, int depth, string? skip)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var idFolder in Directory.EnumerateDirectories(root))
        {
            if (Path.GetFileName(idFolder) == skip || Path.GetFileName(idFolder).StartsWith('.')) continue;
            foreach (var versionFolder in Directory.EnumerateDirectories(idFolder))
            {
                var file = Path.Combine(versionFolder, ManifestFileName);
                if (!File.Exists(file)) continue;
                PackManifest manifest;
                try
                {
                    manifest = PackManifest.Read(File.ReadAllBytes(file));
                }
                catch (Exception e) when (e is InvalidDataException or IOException)
                {
                    continue;
                }
                if (Path.GetRelativePath(root, versionFolder).Replace('\\', '/') == manifest.Folder) yield return manifest;
            }
        }
    }

    PackManifest Choose(string id, Dictionary<string, PackManifest> versions, string? version, IReadOnlyDictionary<string, IndexEntry> index)
    {
        if (version is not null)
        {
            return versions.TryGetValue(version, out var chosen)
                ? chosen
                : throw new PackException(404, "not_found", $"The pack {id} has no version {version}.",
                    $"Known versions: {string.Join(", ", versions.Keys.Order(StringComparer.Ordinal))}.");
        }
        // The catalog version, else the active one, else the newest name.
        var catalog = _catalog.FirstOrDefault(m => m.Id == id);
        if (catalog is not null) return catalog;
        if (index.TryGetValue(id, out var active) && versions.TryGetValue(active.Version, out var activeManifest)) return activeManifest;
        return versions.Values.OrderByDescending(m => m.Version, StringComparer.Ordinal).First();
    }

    PackView View(string id, Dictionary<string, PackManifest> versions, IReadOnlyDictionary<string, IndexEntry> index)
    {
        var root = Root;
        var catalog = _catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal));
        var manifest = Choose(id, versions, null, index);
        var installed = versions.Values
            .Select(m => new PackVersion(m.Version, m.Digest, m.TotalBytes, File.Exists(Path.Combine(root, m.Folder, ManifestFileName))))
            .OrderBy(v => v.Version, StringComparer.Ordinal).ToArray();
        index.TryGetValue(id, out var active);
        if (active is not null && !Directory.Exists(Path.Combine(root, active.Folder))) active = null;
        var isCurrentActive = active is not null && IsCatalogVersionSatisfied(catalog, active);
        if (isCurrentActive && versions.TryGetValue(active!.Version, out var activeManifest)) manifest = activeManifest;
        _installs.TryGetValue(id, out var install);

        var needsAcceptance = NeedsAcceptance(manifest);
        string state;
        if (install is { Phase: "downloading" or "verifying" or "activating" }) state = "installing";
        else if (isCurrentActive) state = "installed";
        else if (LicenseUnknown(manifest)) state = "refused";
        else if (needsAcceptance) state = "needs-acceptance";
        else state = "not-installed";

        return new PackView(
            id,
            manifest.Title,
            manifest.Kind,
            state,
            active?.Version,
            installed,
            manifest.License,
            new PackAcceptance(needsAcceptance, manifest.License.Acceptance == "required" && manifest.License.File is not null ? LicenseFile(manifest).Sha256 : null),
            install,
            active is null ? null : Path.GetFullPath(Path.Combine(root, active.Folder)),
            [])
        { Manifest = manifest };
    }

    static bool IsCatalogVersionSatisfied(PackManifest? catalog, IndexEntry active) =>
        catalog is null
        || catalog.Recipe is not null
        || (string.Equals(active.Version, catalog.Version, StringComparison.Ordinal)
            && string.Equals(active.Digest, catalog.Digest, StringComparison.Ordinal)
            && string.Equals(NormalizeFolder(active.Folder), NormalizeFolder(catalog.Folder), StringComparison.OrdinalIgnoreCase));

    static bool LicenseUnknown(PackManifest m) =>
        m.License.Spdx.Equals("unknown", StringComparison.OrdinalIgnoreCase) || m.License.Commercial == "unknown";

    bool NeedsAcceptance(PackManifest m) =>
        m.License.Acceptance == "required" && !Acceptances.IsAccepted(m.Id, LicenseFile(m).Sha256);

    static PackFile LicenseFile(PackManifest m) =>
        m.Files.FirstOrDefault(f => f.Path == m.License.File)
        ?? throw new PackException(409, "no_license_file", $"The manifest of {m.Id} names no license file.");

    /// <summary>
    /// The full path of a file of a pack in <paramref name="folder"/>. The manifest check refuses a path that leaves
    /// the folder; this is the second guard, at the place where the store writes.
    /// </summary>
    public static string FileTarget(string folder, PackFile file)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, file.Path));
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        // A '\' or ':' (a drive letter or an alternate data stream on Windows) is refused on every OS, as the manifest
        // check does, so a pack that installs on one OS installs the same way on the others.
        if (Path.IsPathRooted(file.Path) || file.Path.IndexOfAny(['\\', ':']) >= 0 || !full.StartsWith(root, cmp) || full.Length == root.Length)
        {
            throw new PackException(400, "invalid_manifest",
                $"The pack file path '{file.Path}' is not inside the pack folder, so Minnex Node does not write it.");
        }
        return full;
    }

    static PackException NotFound(string id) =>
        new(404, "not_found", $"No pack {id} in the Node catalog or the store.", "minnex-node packs list shows the packs.");

    // ---------------------------------------------------------------- licenses

    /// <summary>
    /// The license text of a pack: from its installed folder, or downloaded from its pinned URL into the staging folder
    /// and checked against its SHA-256.
    /// </summary>
    public async Task<(byte[] Text, string Sha256, PackManifest Manifest)> LicenseText(string id, string? version, CancellationToken ct, PackManifest? manifest = null)
    {
        manifest ??= Manifest(id, version);
        var file = manifest.License.File is null
            ? throw new PackException(404, "not_found", $"The manifest of {id} names no license file.", $"The license is at {manifest.License.Url}.")
            : LicenseFile(manifest);
        var root = Root;
        var installed = FileTarget(Path.Combine(root, manifest.Folder), file);
        if (File.Exists(installed) && await PackDownloader.Check(file, installed, ct) is null)
            return (await File.ReadAllBytesAsync(installed, ct), file.Sha256, manifest);

        var staging = Path.Combine(root, StagingFolderName, manifest.Folder);
        using (await EnterStaging(root, staging, wait: true, ct))
        {
            WriteManifest(staging, manifest);
            var target = FileTarget(staging, file);
            await _downloader.EnsureFile(file, target, (_, _, _) => { }, ct);
            return (await File.ReadAllBytesAsync(target, ct), file.Sha256, manifest);
        }
    }

    /// <summary>Records that the user accepted the license text with this hash, in <paramref name="app"/>.</summary>
    public Acceptances.Entry Accept(string id, string app, string? version, string textSha256, PackManifest? manifest = null)
    {
        manifest ??= Manifest(id, version);
        if (manifest.License.Acceptance != "required" || manifest.License.File is null)
            throw new PackException(409, "acceptance_not_needed", $"The license of {id} {manifest.Version} needs no acceptance.");
        var file = LicenseFile(manifest);
        if (!string.Equals(textSha256, file.Sha256, StringComparison.Ordinal))
            throw new PackException(409, "license_changed",
                $"The accepted text has the SHA-256 {textSha256}, but the license of {id} {manifest.Version} has {file.Sha256}.",
                $"Show the text of GET /v1/packs/{id}/license again and accept that.");
        var entry = Acceptances.Add(id, manifest.Version, textSha256, app, _time.GetUtcNow().UtcDateTime);
        Changed?.Invoke(Get(id));
        return entry;
    }

    // ---------------------------------------------------------------- install

    /// <summary>
    /// Checks that an install may start (packs contract, Install, steps 1 and 2). A license marked <c>unknown</c> is
    /// refused (<c>license_unknown</c>); a license that needs acceptance without an acceptance of its text hash stops
    /// with <c>acceptance_required</c>.
    /// </summary>
    public PackManifest CheckInstall(string id, string? version, PackManifest? manifest = null)
    {
        manifest ??= Manifest(id, version);
        if (LicenseUnknown(manifest))
        {
            throw new PackException(409, "license_unknown",
                $"Minnex Node does not install {id} {manifest.Version}: its license is unknown (spdx {manifest.License.Spdx}, commercial use {manifest.License.Commercial}).",
                $"The publisher states the license at {manifest.License.Url}. A manifest with a known license is needed.");
        }
        if (NeedsAcceptance(manifest))
        {
            throw new PackException(409, "acceptance_required",
                $"The license of {id} {manifest.Version} ({manifest.License.Spdx}) must be accepted before the install.",
                $"Show the text of GET /v1/packs/{id}/license, or run minnex-node packs accept {id}.");
        }
        return manifest;
    }

    /// <summary>Starts an install in the background and returns the pack in the state <c>installing</c>.</summary>
    public PackView StartInstall(string id, string? version, PackManifest? manifest = null)
    {
        manifest = CheckInstall(id, version, manifest);
        CancellationTokenSource cts;
        lock (_moveGate)
        {
            // Two requests at the same time start one install; the second gets the pack in its state now.
            if (_installs.TryGetValue(id, out var running) && running.Phase is "downloading" or "verifying" or "activating")
                return Get(id);
            if (_move is { Phase: "copying" or "checking" or "removing" })
                throw new PackException(409, "store_busy", "The pack store is moving now. Install when the move is done.");
            cts = new CancellationTokenSource();
            if (_installTokens.TryRemove(id, out var old)) old.Dispose();
            _installTokens[id] = cts;
            Report(manifest, new InstallProgress(manifest.Version, "downloading", null, 0, manifest.TotalBytes, 0, _time.GetUtcNow().UtcDateTime, null));
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Install(id, version, null, cts.Token, manifest, reportedStart: true);
            }
            catch (Exception)
            {
                // Install reported the failure in the progress of the pack.
            }
            finally
            {
                if (_installTokens.TryRemove(new KeyValuePair<string, CancellationTokenSource>(id, cts)))
                    cts.Dispose();
            }
        });
        return Get(id);
    }

    /// <summary>Cancels an in-flight background install for <paramref name="id"/>, keeping partial files for resumable retry.</summary>
    public PackView CancelInstall(string id)
    {
        var manifest = Manifest(id);
        CancellationTokenSource? cts = null;
        lock (_moveGate)
        {
            _installTokens.TryGetValue(id, out cts);
            if (_installs.TryGetValue(id, out var running) && running.Phase is "downloading" or "verifying" or "activating")
            {
                Report(manifest, new InstallProgress(
                    running.Version,
                    "failed",
                    null,
                    running.BytesDone,
                    running.BytesTotal,
                    running.ResumedAt,
                    running.StartedAt,
                    new PackError("cancelled", "The install was stopped. The next install continues where this one stopped.")));
            }
        }
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return Get(id);
    }

    /// <summary>
    /// Installs a pack (packs contract, Install): download into <c>.staging/&lt;id&gt;/&lt;version&gt;-&lt;sha8&gt;/</c>, check
    /// each file, write <c>minnex.pack.json</c>, then under <c>.lock</c> rename the staging folder to
    /// <c>&lt;id&gt;/&lt;version&gt;-&lt;sha8&gt;/</c> and replace <c>packs.json</c> whole. An installed version folder never changes.
    /// </summary>
    const string MadeFolderName = "made";

    /// <summary>How long Node looks back for a dated build of a publisher.</summary>
    const int RecipeDays = 14;

    /// <summary>
    /// Makes the file of a recipe in <c>.staging/&lt;id&gt;/made/</c> and returns the ordinary manifest of what it made. The
    /// file stays until the install takes it, and a broken map continues in its part file.
    /// </summary>
    async Task<(PackManifest? Manifest, string Folder)> MakeFromRecipe(PackManifest catalog, Action<long, long> progress, CancellationToken ct)
    {
        var recipe = catalog.Recipe!;
        var (url, build) = await ResolveBuild(recipe, ct);
        var root = Root;
        var folder = Path.Combine(root, StagingFolderName, catalog.Id, MadeFolderName);
        // This build is here already: there is nothing to make.
        if (build is not null && ReadIndex(root).TryGetValue(catalog.Id, out var active) && active.Version == build) return (null, folder);
        using var hold = await EnterStaging(root, folder, wait: false, ct);
        var file = catalog.Files[0];
        var target = Path.Combine(folder, Path.GetFileName(file.Path));
        if (recipe.Bbox is { } box)
            await new PmtilesExtractor(_http).Extract(url, box[0], box[1], box[2], box[3], recipe.MaxZoom!.Value, target, progress, ct);
        else
            await Fetch(url, target, file.Bytes, progress, ct);
        await using var made = File.OpenRead(target);
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(made, ct));
        // A file without a date gets its version from its bytes, so the same file is one version.
        var version = build ?? sha[..12];
        return (catalog with { Version = version, Recipe = null, Source = catalog.Source with { Revision = version }, Files = [file with { Bytes = made.Length, Sha256 = sha, Url = url }] }, folder);
    }

    /// <summary>The url of the newest build, and its version: the date of the build, or null when the publisher gives none.</summary>
    async Task<(string Url, string? Build)> ResolveBuild(PackRecipe recipe, CancellationToken ct)
    {
        if (!recipe.From.Contains(PackRecipe.DatePlaceholder, StringComparison.Ordinal))
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, recipe.From);
            using var answer = await _http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!answer.IsSuccessStatusCode) throw new PackException(502, "download_failed", $"{recipe.From} answered {(int)answer.StatusCode}.", "Try again later.");
            return (recipe.From, answer.Content.Headers.LastModified?.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        var day = _time.GetUtcNow().UtcDateTime;
        for (var back = 0; back < RecipeDays; back++, day = day.AddDays(-1))
        {
            var build = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var url = recipe.From.Replace(PackRecipe.DatePlaceholder, build, StringComparison.Ordinal);
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var answer = await _http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
            if (answer.IsSuccessStatusCode) return (url, build);
        }
        throw new PackException(502, "download_failed", $"The publisher has no build of the last {RecipeDays} days at {recipe.From}.", "Try again later.");
    }

    async Task Fetch(string url, string target, long expected, Action<long, long> progress, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new PackException(502, "download_failed", $"{url} answered {(int)response.StatusCode}.");
        var total = response.Content.Headers.ContentLength ?? expected;
        var part = target + ".part";
        await using (var input = await response.Content.ReadAsStreamAsync(ct))
        await using (var output = File.Create(part))
        {
            var buffer = new byte[1 << 20];
            long done = 0;
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            for (int read; ;)
            {
                stall.CancelAfter(TimeSpan.FromSeconds(60));
                if ((read = await input.ReadAsync(buffer, stall.Token)) == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                progress(done += read, total);
            }
        }
        File.Move(part, target, overwrite: true);
    }

    /// <summary>Takes a file of a pack from a local folder. A file that is missing or differs stops the install: it never downloads.</summary>
    static async Task CopyLocal(PackFile file, string source, string target, bool move, CancellationToken ct)
    {
        if (File.Exists(target)) return;
        if (!File.Exists(source)) throw new PackException(400, "local_file_missing", $"{source} is not there.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // A file that the store made itself stays in the store: it moves, and the download check reads it.
        if (move)
        {
            File.Move(source, target);
            return;
        }
        var part = target + ".part";
        await using (var input = File.OpenRead(source))
        await using (var output = File.Create(part))
            await input.CopyToAsync(output, ct);
        using (var sha = SHA256.Create())
        await using (var written = File.OpenRead(part))
        {
            var hash = Convert.ToHexStringLower(await sha.ComputeHashAsync(written, ct));
            if (written.Length != file.Bytes || hash != file.Sha256)
                throw new PackException(400, "local_file_mismatch", $"{source} is not the file that the pack pins (SHA-256 {hash}, {written.Length} bytes).");
        }
        File.Move(part, target, overwrite: true);
    }

    /// <param name="from">A local folder with the files of the pack, for a pack that is not hosted yet. They are checked like downloads.</param>
    public async Task<PackView> Install(string id, string? version, Action<InstallProgress>? progress, CancellationToken ct,
        PackManifest? manifest = null, bool reportedStart = false, string? from = null, bool moveFrom = false)
    {
        manifest = CheckInstall(id, version, manifest);
        using var hold = _idle?.Hold();
        if (manifest.Recipe is not null)
        {
            if (from is not null) throw new PackException(400, "local_file_refused", $"{id} is made from what its publisher offers now; it takes no files from a folder.");
            var catalog = manifest;
            var began = _time.GetUtcNow().UtcDateTime;
            void Making(long done, long whole)
            {
                var step = new InstallProgress(catalog.Version, "downloading", catalog.Files[0].Path, done, whole, 0, began, null);
                Report(catalog, step);
                progress?.Invoke(step);
            }

            try
            {
                var (made, folder) = await MakeFromRecipe(catalog, Making, ct);
                if (made is null)
                {
                    var same = new InstallProgress(catalog.Version, "done", null, 0, 0, 0, began, null);
                    Report(catalog, same);
                    progress?.Invoke(same);
                    return Get(id);
                }
                var view = await Install(id, made.Version, progress, ct, made, reportedStart: true, from: folder, moveFrom: true);
                TryDelete(folder, recursive: true);
                TryDelete(Path.Combine(Root, StagingFolderName, id));
                TryDelete(Path.Combine(Root, StagingFolderName));
                return view;
            }
            catch (Exception e)
            {
                // Whatever fails, the pack does not stay in an active phase. The part file stays for the next run.
                var failure = new InstallProgress(catalog.Version, "failed", null, 0, 0, 0, began, new PackError(e is PackException refused ? refused.Code : "download_failed", e.Message));
                Report(catalog, failure);
                progress?.Invoke(failure);
                if (e is PackException or OperationCanceledException) throw;
                throw new PackException(502, "download_failed", e.Message);
            }
        }
        var started = _time.GetUtcNow().UtcDateTime;
        var total = manifest.TotalBytes;
        var root = Root;
        var target = Path.Combine(root, manifest.Folder);
        void Update(string phase, string? file, long done, long resumedAt, PackError? error = null)
        {
            var p = new InstallProgress(manifest.Version, phase, file, done, total, resumedAt, started, error);
            Report(manifest, p);
            progress?.Invoke(p);
        }

        try
        {
            CleanStaging(root);
            if (File.Exists(Path.Combine(target, ManifestFileName)))
            {
                // This version is installed already: only activate it.
                Update("activating", null, total, 0);
                Activate(root, manifest, staging: null);
                Update("done", null, total, 0);
                return Get(id);
            }

            var staging = Path.Combine(root, StagingFolderName, manifest.Folder);
            // Every file goes inside the staging folder; a manifest that names a place outside it is refused before
            // any folder is made or any file is touched.
            foreach (var file in manifest.Files) FileTarget(staging, file);
            using (var stagingHold = await EnterStaging(root, staging, wait: false, ct))
            {
                WriteManifest(staging, manifest);
                long before = 0;
                long resumed = 0;
                // What is on disk from an earlier, interrupted run counts as done from the start.
                foreach (var file in manifest.Files)
                {
                    var path = FileTarget(staging, file);
                    resumed += File.Exists(path) ? Math.Min(new FileInfo(path).Length, file.Bytes)
                        : File.Exists(path + ".part") ? Math.Min(new FileInfo(path + ".part").Length, file.Bytes) : 0;
                }
                if (!reportedStart || resumed > 0) Update("downloading", null, resumed, resumed);
                foreach (var file in manifest.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
                {
                    var path = FileTarget(staging, file);
                    if (from is not null) await CopyLocal(file, Path.Combine(from, file.Path), path, moveFrom, ct);
                    var last = DateTime.MinValue;
                    await _downloader.EnsureFile(file, path, (f, onDisk, _) =>
                    {
                        var now = DateTime.UtcNow;
                        if (now - last < TimeSpan.FromMilliseconds(200) && onDisk < f.Bytes) return;
                        last = now;
                        Update("downloading", f.Path, before + onDisk, resumed);
                    }, ct);
                    before += file.Bytes;
                    Update("verifying", file.Path, before, resumed);
                }

                Update("activating", null, total, resumed);
                // The folder is renamed with the download lock closed; the gate of this process stays held.
                stagingHold.CloseLock();
                Activate(root, manifest, staging);
            }
            TryDelete(Path.GetDirectoryName(Path.Combine(root, StagingFolderName, manifest.Folder))!);
            TryDelete(Path.Combine(root, StagingFolderName));
            Update("done", null, total, 0);
            return Get(id);
        }
        catch (PackException e)
        {
            Update("failed", null, 0, 0, new PackError(e.Code, e.Message));
            throw;
        }
        catch (OperationCanceledException)
        {
            Update("failed", null, 0, 0, new PackError("cancelled", "The install was stopped. The next install continues where this one stopped."));
            throw;
        }
        catch (Exception e)
        {
            // Whatever else fails, the install does not stay in an active phase.
            Update("failed", null, 0, 0, new PackError("store_failed", e.Message));
            throw new PackException(500, "store_failed", $"The pack store cannot be written: {e.Message}");
        }
    }

    void Report(PackManifest manifest, InstallProgress progress)
    {
        _installs[manifest.Id] = progress;
        var changed = Changed;
        if (changed is null) return;
        PackView view;
        try { view = Get(manifest.Id); }
        catch (PackException) { return; }
        changed(view);
    }

    /// <summary>Steps 5 to 7: under <c>.lock</c>, the staging folder becomes the version folder and packs.json names it.</summary>
    void Activate(string root, PackManifest manifest, string? staging)
    {
        using var storeLock = StoreLock.Acquire(root, TimeSpan.FromSeconds(30), markPacksFolder: _markPacksFolder);
        var target = Path.Combine(root, manifest.Folder);
        if (staging is not null)
        {
            if (Directory.Exists(target))
            {
                // Another program installed the same bytes first. Its folder never changes; this copy goes.
                if (!File.Exists(Path.Combine(target, ManifestFileName))) Directory.Delete(target, recursive: true);
            }
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                MoveStagingFolder(staging, target);
            }
            else
            {
                TryDelete(staging, recursive: true);
            }
        }

        var index = ReadIndexNode(root);
        var packs = index["packs"]!.AsObject();
        packs[manifest.Id] = new JsonObject
        {
            ["version"] = manifest.Version,
            ["digest"] = manifest.Digest,
            ["folder"] = manifest.Folder,
            ["activatedAt"] = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        };
        WriteIndex(root, index);
    }

    /// <summary>
    /// Renames the staging folder to the version folder. The download lock is open in the staging folder while it
    /// downloads; it is closed and deleted by then, but on Windows a virus scanner can hold a new file for a moment.
    /// </summary>
    static void MoveStagingFolder(string staging, string target)
    {
        var lockFile = Path.Combine(staging, DownloadLockName);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(lockFile)) File.Delete(lockFile);
                Directory.Move(staging, target);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(250);
            }
        }
    }

    static void WriteManifest(string staging, PackManifest manifest)
    {
        Directory.CreateDirectory(staging);
        var path = Path.Combine(staging, ManifestFileName);
        if (File.Exists(path)) return;
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, manifest.Write() + "\n");
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// Only one download writes a staging folder: this process holds a gate, and the folder holds a download lock that
    /// the OS opens without sharing, so the CLI and Node never write the same <c>.part</c> file. The OS releases it when
    /// the process ends, so it is never stale.
    /// </summary>
    async Task<StagingHold> EnterStaging(string root, string staging, bool wait, CancellationToken ct)
    {
        var gate = _stagingGates.GetOrAdd(staging, _ => new SemaphoreSlim(1, 1));
        if (wait) await gate.WaitAsync(ct);
        else if (!await gate.WaitAsync(0, ct))
            throw new PackException(409, "install_busy", "This pack downloads now.");
        try
        {
            _markPacksFolder(root);
            Directory.CreateDirectory(staging);
            var lockPath = Path.Combine(staging, DownloadLockName);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                    return new StagingHold(stream, gate);
                }
                catch (IOException) when (wait && attempt < 600)
                {
                    await Task.Delay(500, ct);
                }
                catch (IOException)
                {
                    throw new PackException(409, "install_busy", "Another program downloads this pack now.");
                }
            }
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    sealed class StagingHold(FileStream stream, SemaphoreSlim gate) : IDisposable
    {
        bool _released;

        public void CloseLock() => stream.Dispose();

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            stream.Dispose();
            gate.Release();
        }
    }

    /// <summary>Removes staging folders that are older than 7 days and that no download holds.</summary>
    void CleanStaging(string root)
    {
        var staging = Path.Combine(root, StagingFolderName);
        if (!Directory.Exists(staging)) return;
        var cutoff = _time.GetUtcNow().UtcDateTime - StagingMaxAge;
        foreach (var idFolder in Directory.EnumerateDirectories(staging))
        {
            foreach (var versionFolder in Directory.EnumerateDirectories(idFolder))
            {
                var newest = Directory.EnumerateFiles(versionFolder, "*", SearchOption.AllDirectories)
                    .Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(Directory.GetLastWriteTimeUtc(versionFolder)).Max();
                if (newest >= cutoff || DownloadLockHeld(Path.Combine(versionFolder, DownloadLockName))) continue;
                TryDelete(versionFolder, recursive: true);
            }
            TryDelete(idFolder);
        }
    }

    /// <summary>
    /// True when a download holds this lock now. On Windows the file goes when its process ends; on macOS and Linux
    /// it stays after a crash or a kill, but its lock is released. So the file is opened without sharing: when that
    /// works, no download holds it, and the file is removed.
    /// </summary>
    public static bool DownloadLockHeld(string lockPath)
    {
        if (!File.Exists(lockPath)) return false;
        try
        {
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        try { File.Delete(lockPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return false;
    }

    // ---------------------------------------------------------------- remove

    /// <summary>
    /// Removes every version of a pack that no registered app pins, and its entry in packs.json. Apps register their
    /// pins with POST /v1/apps/register, which comes with the clients (W1.17); until then no version is pinned.
    /// </summary>
    public (IReadOnlyList<string> Removed, PackView Pack) Remove(string id)
    {
        // The manifests are taken before the removal: a pack outside the catalog is not known after it.
        var known = Known();
        if (!known.TryGetValue(id, out var versions)) throw NotFound(id);
        if (_installs.TryGetValue(id, out var running) && running.Phase is "downloading" or "verifying" or "activating")
            throw new PackException(409, "install_busy", $"{id} installs now. Remove it when the install is done.");
        var root = Root;
        var removed = new List<string>();
        TryDelete(Path.Combine(root, StagingFolderName, id, MadeFolderName), recursive: true);
        using (StoreLock.Acquire(root, TimeSpan.FromSeconds(30), markPacksFolder: _markPacksFolder))
        {
            var index = ReadIndexNode(root);
            index["packs"]!.AsObject().Remove(id);
            WriteIndex(root, index);
            var folder = Path.Combine(root, id);
            if (Directory.Exists(folder))
            {
                foreach (var version in Directory.EnumerateDirectories(folder))
                {
                    Directory.Delete(version, recursive: true);
                    removed.Add(Path.GetFileName(version));
                }
                TryDelete(folder);
            }
        }
        _installs.TryRemove(id, out _);
        var view = View(id, versions, ReadIndex(root));
        Changed?.Invoke(view);
        return (removed, view);
    }

    // ---------------------------------------------------------------- prune

    /// <summary>
    /// Plans cleanup of superseded pack versions and unused packs on disk without modifying the store.
    /// Never flags active versions, latest catalog versions, <c>Shared core</c> packs used by an installed app,
    /// packs referenced by any registered app, or packs currently downloading/activating.
    /// </summary>
    public PrunePlan PlanPrune(PackUsageContext? usage = null)
    {
        var root = Root;
        var index = ReadIndex(root);
        var installedByPack = InstalledManifestsByPack(root);
        var ctx = usage ?? UsageProvider?.Invoke() ?? PackUsageContext.Empty;

        var superseded = new List<PruneEntry>();
        var unused = new List<PruneEntry>();

        foreach (var (id, installedVersions) in installedByPack.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (IsInstalling(id)) continue;

            index.TryGetValue(id, out var active);
            var activeFolder = active is not null && Directory.Exists(Path.Combine(root, active.Folder))
                ? NormalizeFolder(active.Folder)
                : null;
            var catalogVersion = _catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal))?.Version;

            // Determine which versions must be kept as active/latest.
            var keepFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var manifest in installedVersions)
            {
                var folder = NormalizeFolder(manifest.Folder);
                if (activeFolder is not null && string.Equals(folder, activeFolder, StringComparison.OrdinalIgnoreCase))
                    keepFolders.Add(folder);
                if (catalogVersion is not null && string.Equals(manifest.Version, catalogVersion, StringComparison.Ordinal))
                    keepFolders.Add(folder);
            }

            // If neither the active entry nor the catalog version is present on disk, keep the newest version.
            if (keepFolders.Count == 0 && installedVersions.Count > 0)
            {
                var newest = installedVersions.OrderByDescending(m => m.Version, StringComparer.Ordinal).First();
                keepFolders.Add(NormalizeFolder(newest.Folder));
            }

            foreach (var manifest in installedVersions.OrderBy(m => m.Version, StringComparer.Ordinal))
            {
                var folder = NormalizeFolder(manifest.Folder);
                if (keepFolders.Contains(folder)) continue;
                var bytes = DirectorySize(Path.Combine(root, folder), manifest.TotalBytes);
                superseded.Add(new PruneEntry(id, manifest.Version, folder, bytes, "superseded"));
            }

            // Check whether this pack itself is unused (only when we have registered-app visibility).
            if (IsUnusedPack(id, installedVersions, active, ctx))
            {
                foreach (var manifest in installedVersions.OrderBy(m => m.Version, StringComparer.Ordinal))
                {
                    var folder = NormalizeFolder(manifest.Folder);
                    if (!keepFolders.Contains(folder)) continue;
                    var bytes = DirectorySize(Path.Combine(root, folder), manifest.TotalBytes);
                    unused.Add(new PruneEntry(id, manifest.Version, folder, bytes, "unused"));
                }
            }
        }

        var supersededBytes = superseded.Sum(e => e.Bytes);
        var unusedBytes = unused.Sum(e => e.Bytes);
        return new PrunePlan(superseded, unused, supersededBytes + unusedBytes, supersededBytes, unusedBytes);
    }

    /// <summary>
    /// Removes superseded pack versions (and optionally unused packs) from disk and updates <c>packs.json</c>
    /// under the store lock. When <paramref name="dryRun"/> is true, returns what would be removed without
    /// modifying the store.
    /// </summary>
    public PruneResult Prune(bool includeUnusedPacks = false, bool dryRun = false, PackUsageContext? usage = null)
    {
        var plan = PlanPrune(usage);
        var targets = includeUnusedPacks
            ? plan.SupersededVersions.Concat(plan.UnusedPacks).ToArray()
            : plan.SupersededVersions.ToArray();

        if (dryRun || targets.Length == 0)
        {
            return new PruneResult(
                DryRun: dryRun,
                IncludeUnusedPacks: includeUnusedPacks,
                Removed: [],
                SupersededVersions: plan.SupersededVersions,
                UnusedPacks: plan.UnusedPacks,
                ReclaimedBytes: 0,
                ReclaimableBytes: plan.ReclaimableBytes);
        }

        lock (_moveGate)
        {
            if (_move is { Phase: "copying" or "checking" or "removing" })
                throw new PackException(409, "store_busy", "The pack store is moving now. Prune when the move is done.");
        }

        var root = Root;
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var knownBefore = Known();
        var removed = new List<PruneEntry>();
        var affectedIds = new HashSet<string>(StringComparer.Ordinal);

        using (StoreLock.Acquire(root, TimeSpan.FromSeconds(30), markPacksFolder: _markPacksFolder))
        {
            var index = ReadIndexNode(root);
            var packsNode = index["packs"]!.AsObject();
            var indexChanged = false;

            foreach (var entry in targets)
            {
                if (IsInstalling(entry.Id)) continue;
                var full = Path.GetFullPath(Path.Combine(root, entry.Folder));
                if (!full.StartsWith(rootFull, cmp) || full.Length == rootFull.Length)
                    continue;

                if (Directory.Exists(full))
                {
                    Directory.Delete(full, recursive: true);
                    removed.Add(entry);
                    affectedIds.Add(entry.Id);
                }

                // If the deleted folder was the active entry in packs.json, remove the index entry.
                if (packsNode[entry.Id] is JsonObject activeNode)
                {
                    var activeFolder = (string?)activeNode["folder"];
                    if (activeFolder is not null && string.Equals(NormalizeFolder(activeFolder), NormalizeFolder(entry.Folder), StringComparison.OrdinalIgnoreCase))
                    {
                        packsNode.Remove(entry.Id);
                        indexChanged = true;
                    }
                }

                TryDelete(Path.Combine(root, entry.Id));
            }

            if (indexChanged)
                WriteIndex(root, index);
        }

        if (Changed is { } changed && affectedIds.Count > 0)
        {
            var indexAfter = ReadIndex(root);
            foreach (var id in affectedIds)
            {
                if (knownBefore.TryGetValue(id, out var versions))
                    changed(View(id, versions, indexAfter));
            }
        }

        var reclaimed = removed.Sum(e => e.Bytes);
        return new PruneResult(
            DryRun: false,
            IncludeUnusedPacks: includeUnusedPacks,
            Removed: removed,
            SupersededVersions: plan.SupersededVersions,
            UnusedPacks: plan.UnusedPacks,
            ReclaimedBytes: reclaimed,
            ReclaimableBytes: plan.ReclaimableBytes);
    }

    bool IsInstalling(string id) =>
        _installs.TryGetValue(id, out var running) && running.Phase is "downloading" or "verifying" or "activating";

    static bool IsUnusedPack(string id, IReadOnlyList<PackManifest> installedVersions, IndexEntry? active, PackUsageContext ctx)
    {
        // Only classify packs as unused when at least one app is registered/known to be installed,
        // so standalone CLI runs without a live registry never falsely flag installed packs.
        if (ctx.InstalledApps.Count == 0) return false;

        // Explicitly registered by any app function -> always in use.
        if (ctx.RegisteredPackApps.TryGetValue(id, out var apps) && apps.Count > 0)
            return false;

        var sample = installedVersions.FirstOrDefault(m => active is not null && string.Equals(m.Version, active.Version, StringComparison.Ordinal))
            ?? installedVersions[0];

        var view = new PackView(
            id,
            sample.Title,
            sample.Kind,
            active is not null ? "installed" : "not-installed",
            active?.Version,
            [],
            sample.License,
            new PackAcceptance(false, null),
            null,
            null,
            [])
        { Manifest = sample };

        var meta = Dashboard.DashboardViewModels.ClassifyPack(view, ctx.InstalledApps, ctx.RegisteredPackApps);

        // Never flag Shared core packs when any app is installed.
        if (meta.IsSharedCore) return false;

        // Unused iff its target Minnex apps are not installed/registered on this computer.
        return !meta.IsForInstalledApp;
    }

    static Dictionary<string, List<PackManifest>> InstalledManifestsByPack(string root)
    {
        var result = new Dictionary<string, List<PackManifest>>(StringComparer.Ordinal);
        foreach (var manifest in ManifestsUnder(root, depth: 2, skip: StagingFolderName))
        {
            if (!result.TryGetValue(manifest.Id, out var list))
                result[manifest.Id] = list = [];
            list.Add(manifest);
        }
        return result;
    }

    static string NormalizeFolder(string folder) => folder.Replace('\\', '/').TrimEnd('/');

    static long DirectorySize(string path, long fallback)
    {
        try
        {
            if (!Directory.Exists(path)) return 0;
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch (IOException) { }
            }
            return total;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    // ---------------------------------------------------------------- move

    /// <summary>The store folder, where it comes from, what kind of place it is in, its warning, and a move in progress.</summary>
    public LocationView Location()
    {
        var folder = Folder;
        var location = LocationCheck.Describe(folder.Path, _env);
        var size = location.Kind == "sync" ? LocationCheck.FolderSize(folder.Path) : null;
        return new LocationView(folder.Path, folder.Source, location.Kind, Warning(location, size), _move);
    }

    static LocationWarning? Warning(LocationCheck.Location location, LocationCheck.Size? size) =>
        LocationCheck.WarningText(location, size) is { } text
            ? new LocationWarning(location.Provider ?? "network share", location.Kind, location.Root, text, size?.Bytes)
            : null;

    /// <summary>
    /// Checks a move and returns what the user should know first: the kind of the new folder and its warning, with the
    /// size of the store that a sync client would upload.
    /// </summary>
    public (string From, string To, LocationCheck.Location Location, LocationWarning? Warning, long Bytes) CheckMove(string path)
    {
        var folder = Folder;
        if (folder.Source == "variable")
        {
            throw new PackException(409, "location_fixed",
                $"MINNEX_PACKS_DIR sets the pack store ({folder.Path}), so Node does not move it.",
                "Unset MINNEX_PACKS_DIR to move the store, or point the variable at the new folder yourself.");
        }
        if (!string.IsNullOrWhiteSpace(_env("MINNEX_HOME")))
        {
            // A development or test run never uses the user's folders, and the store does not read locations.json then.
            throw new PackException(409, "location_fixed",
                $"MINNEX_HOME is set, so this is a development or test run and Node does not move the pack store ({folder.Path}).",
                "Set MINNEX_PACKS_DIR to use another store in such a run, or unset MINNEX_HOME to move the user's store.");
        }
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new PackException(400, "invalid_input", $"The new folder must be an absolute path: '{path}'.");
        var from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Path));
        var to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(from, to, cmp)) throw new PackException(409, "location_same", $"The pack store is in {to} already.");
        if (to.StartsWith(from + Path.DirectorySeparatorChar, cmp) || from.StartsWith(to + Path.DirectorySeparatorChar, cmp))
            throw new PackException(409, "location_nested", $"The new folder {to} and the store {from} must not be inside each other.");
        if (File.Exists(to)) throw new PackException(409, "location_not_empty", $"{to} is a file.");
        if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any())
            throw new PackException(409, "location_not_empty", $"{to} is not empty. Choose a new or empty folder.");
        var location = LocationCheck.Describe(to, _env);
        var size = LocationCheck.FolderSize(from, timeBudget: TimeSpan.FromSeconds(5));
        return (from, to, location, Warning(location, location.Kind == "sync" ? size : null), size.Bytes);
    }

    /// <summary>Starts a move in the background and returns the location with the warning for the new folder.</summary>
    public LocationView StartMove(string path)
    {
        var check = CheckMove(path);
        BeginMove(check.From, check.To);
        _ = Task.Run(() =>
        {
            try { RunMove(check.From, check.To, null, CancellationToken.None); }
            catch (PackException) { }
            catch (OperationCanceledException) { }
        });
        var folder = Folder;
        return new LocationView(folder.Path, folder.Source, LocationCheck.Describe(folder.Path, _env).Kind, null, _move)
        {
            Target = new MoveTarget(check.To, check.Location.Kind, check.Warning),
        };
    }

    /// <summary>
    /// Moves the store (packs contract, Move the store): under <c>.lock</c>, copy every file, check every copy against
    /// its source by size and SHA-256, record the new folder as <c>packs</c> in locations.json, and then remove the old
    /// copy. MINNEX_PACKS_DIR still takes precedence over locations.json.
    /// </summary>
    public void Move(string path, Action<MoveProgress>? progress, CancellationToken ct)
    {
        var check = CheckMove(path);
        BeginMove(check.From, check.To);
        RunMove(check.From, check.To, progress, ct);
    }

    void BeginMove(string from, string to)
    {
        lock (_moveGate)
        {
            if (_move is { Phase: "copying" or "checking" or "removing" })
                throw new PackException(409, "store_busy", "The pack store moves now.");
            if (_installs.Values.Any(p => p.Phase is "downloading" or "verifying" or "activating"))
                throw new PackException(409, "store_busy", "A pack installs now. Move the store when the install is done.");
            _move = new MoveProgress(from, to, "copying", 0, 0, 0, 0, _time.GetUtcNow().UtcDateTime, null);
        }
    }

    void RunMove(string from, string to, Action<MoveProgress>? progress, CancellationToken ct)
    {
        using var hold = _idle?.Hold();
        var started = _time.GetUtcNow().UtcDateTime;
        void Update(string phase, long bytes, long total, long files, long fileCount, PackError? error = null)
        {
            var p = new MoveProgress(from, to, phase, bytes, total, files, fileCount, started, error);
            lock (_moveGate) _move = p;
            progress?.Invoke(p);
        }

        StoreLock? storeLock = null;
        try
        {
            storeLock = StoreLock.Acquire(from, TimeSpan.FromSeconds(30), markPacksFolder: _markPacksFolder);
            if (Directory.Exists(Path.Combine(from, StagingFolderName))
                && Directory.EnumerateFiles(Path.Combine(from, StagingFolderName), DownloadLockName, SearchOption.AllDirectories).ToArray().Any(DownloadLockHeld))
                throw new PackException(409, "store_busy", "A pack downloads into the store now. Move it when the download is done.");

            var files = Directory.Exists(from)
                ? Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)
                    .Where(f => !IsLockFile(Path.GetRelativePath(from, f)))
                    .Select(f => (Source: f, Relative: Path.GetRelativePath(from, f), Bytes: new FileInfo(f).Length))
                    .ToArray()
                : [];
            var total = files.Sum(f => f.Bytes);
            long done = 0, count = 0;
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            _markPacksFolder(to);
            var lastReport = DateTime.MinValue;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(to, file.Relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                hashes[file.Relative] = CopyHashed(file.Source, target, n =>
                {
                    done += n;
                    if (DateTime.UtcNow - lastReport < TimeSpan.FromMilliseconds(250)) return;
                    lastReport = DateTime.UtcNow;
                    Update("copying", done, total, count, files.Length);
                }, ct);
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file.Source));
                count++;
            }
            Update("copying", done, total, count, files.Length);

            long checkedBytes = 0, checkedFiles = 0;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(to, file.Relative);
                var info = new FileInfo(target);
                if (!info.Exists || info.Length != file.Bytes || HashFile(target, ct) != hashes[file.Relative])
                    throw new PackException(500, "move_failed", $"The copy of {file.Relative} in {to} does not match the original. The store stays in {from}.");
                checkedBytes += file.Bytes;
                checkedFiles++;
                Update("checking", checkedBytes, total, checkedFiles, files.Length);
            }

            WriteChosenFolder(to);
            var now = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder.Path));
            if (!string.Equals(now, to, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                // The readers would not find the new copy, so the old one stays.
                throw new PackException(500, "move_failed",
                    $"The pack store resolves to {now}, not to {to}, after the move was recorded. The store stays in {from}.");
            }
            Update("removing", total, total, files.Length, files.Length);
            foreach (var entry in Directory.EnumerateFileSystemEntries(from))
            {
                if (Path.GetFileName(entry) == StoreLock.FileName) continue;
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            storeLock.Dispose();
            storeLock = null;
            TryDelete(from);
            Update("done", total, total, files.Length, files.Length);
        }
        catch (PackException e)
        {
            Update("failed", 0, 0, 0, 0, new PackError(e.Code, e.Message));
            throw;
        }
        catch (OperationCanceledException)
        {
            Update("failed", 0, 0, 0, 0, new PackError("cancelled", $"The move was stopped. The store stays in {from}."));
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var where = File.Exists(Path.Combine(to, IndexFileName)) && Folder.Path == to
                ? $"The store is now in {to}, but some files of the old copy in {from} could not be removed: {e.Message}"
                : $"The store stays in {from}: {e.Message}";
            Update("failed", 0, 0, 0, 0, new PackError("move_failed", where));
            throw new PackException(500, "move_failed", where);
        }
        finally
        {
            storeLock?.Dispose();
        }
    }

    static bool IsLockFile(string relative)
    {
        var name = Path.GetFileName(relative);
        return relative == StoreLock.FileName || name == DownloadLockName || name.StartsWith(StoreLock.FileName + ".stale-", StringComparison.Ordinal);
    }

    /// <summary>Sets <c>packs</c> in locations.json and keeps every other entry and key, written whole by a rename.</summary>
    void WriteChosenFolder(string to)
    {
        var file = PackStoreRoot.LocationsFile(_env);
        JsonObject locations;
        if (File.Exists(file))
        {
            try
            {
                locations = JsonNode.Parse(File.ReadAllText(file)) as JsonObject
                    ?? throw new PackException(500, "invalid_locations", $"{file} is not a JSON object.");
            }
            catch (JsonException e)
            {
                throw new PackException(500, "invalid_locations", $"{file} is not valid JSON: {e.Message}");
            }
            if ((string?)locations["format"] != "minnex.locations/1")
                throw new PackException(500, "invalid_locations", $"{file} must have \"format\": \"minnex.locations/1\".");
        }
        else
        {
            locations = new JsonObject { ["format"] = "minnex.locations/1", ["apps"] = new JsonObject() };
        }
        locations[PackStoreRoot.LocationsKey] = to;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = $"{file}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, locations.ToJsonString(NodeJson.Indented) + "\n");
        File.Move(temp, file, overwrite: true);
    }

    static string CopyHashed(string source, string target, Action<long> copied, CancellationToken ct)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
            copied(read);
        }
        output.Flush(flushToDisk: true);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    static string HashFile(string path, CancellationToken ct)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // ---------------------------------------------------------------- packs.json

    public sealed record IndexEntry(string Version, string Digest, string Folder, string ActivatedAt);

    /// <summary>The active version of each pack. A missing packs.json is an empty store.</summary>
    public static IReadOnlyDictionary<string, IndexEntry> ReadIndex(string root)
    {
        var packs = ReadIndexNode(root)["packs"]!.AsObject();
        var result = new Dictionary<string, IndexEntry>(StringComparer.Ordinal);
        foreach (var (id, node) in packs)
        {
            if (node is not JsonObject entry) continue;
            var version = (string?)entry["version"];
            var digest = (string?)entry["digest"];
            var folder = (string?)entry["folder"];
            if (version is null || digest is null || folder is null) continue;
            result[id] = new IndexEntry(version, digest, folder, (string?)entry["activatedAt"] ?? "");
        }
        return result;
    }

    static JsonObject ReadIndexNode(string root)
    {
        var path = Path.Combine(root, IndexFileName);
        if (!File.Exists(path)) return new JsonObject { ["format"] = IndexFormat, ["packs"] = new JsonObject() };
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (JsonException e)
        {
            throw new PackException(500, "invalid_store", $"{path} is not valid JSON: {e.Message}");
        }
        if (node is not JsonObject obj || (string?)obj["format"] != IndexFormat || obj["packs"] is not JsonObject)
            throw new PackException(500, "invalid_store", $"{path} must have \"format\": \"{IndexFormat}\" and an object \"packs\".");
        return obj;
    }

    static void WriteIndex(string root, JsonObject index)
    {
        var path = Path.Combine(root, IndexFileName);
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, index.ToJsonString(NodeJson.Indented) + "\n");
        File.Move(temp, path, overwrite: true);
    }

    static void TryDelete(string folder, bool recursive = false)
    {
        try
        {
            if (Directory.Exists(folder) && (recursive || !Directory.EnumerateFileSystemEntries(folder).Any()))
                Directory.Delete(folder, recursive);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A pack as <c>GET /v1/packs</c> lists it (node-api.md, Packs; the Pack schema of openapi/node.v1.yaml).</summary>
/// <param name="State"><c>not-installed</c>, <c>installing</c>, <c>installed</c>, <c>needs-acceptance</c> or <c>refused</c>.</param>
/// <param name="Active">The active version, or null.</param>
/// <param name="Versions">Every known version: in the Node catalog, installed, or with a started install.</param>
/// <param name="Path">The folder of the active version.</param>
/// <param name="UsedBy">The apps that registered the pack (W1.17).</param>
public sealed record PackView(
    string Id,
    string Title,
    string Kind,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Active,
    IReadOnlyList<PackVersion> Versions,
    PackLicense License,
    PackAcceptance Acceptance,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] InstallProgress? Install,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Path,
    IReadOnlyList<string> UsedBy)
{
    /// <summary>The manifest of the version that the pack describes: the active one, else the one an install chooses.</summary>
    [JsonIgnore]
    public PackManifest Manifest { get; init; } = null!;
}

public sealed record PackVersion(string Version, string Digest, long Bytes, bool Installed);

/// <param name="Needed">True while the license text must be accepted before the install.</param>
/// <param name="TextSha256">The SHA-256 of the license text to accept, or null when the license needs no acceptance.</param>
public sealed record PackAcceptance(bool Needed, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? TextSha256);

/// <summary>The progress of an install.</summary>
/// <param name="Phase"><c>downloading</c>, <c>verifying</c>, <c>activating</c>, <c>done</c> or <c>failed</c>.</param>
/// <param name="File">The file that downloads or is checked now.</param>
/// <param name="ResumedAt">The bytes that an earlier, interrupted run had downloaded already.</param>
public sealed record InstallProgress(
    string Version,
    string Phase,
    string? File,
    long BytesDone,
    long BytesTotal,
    long ResumedAt,
    DateTime StartedAt,
    PackError? Error);

public sealed record PackError(string Code, string Message);

/// <param name="Phase"><c>copying</c>, <c>checking</c>, <c>removing</c>, <c>done</c> or <c>failed</c>.</param>
public sealed record MoveProgress(
    string From,
    string To,
    string Phase,
    long BytesDone,
    long BytesTotal,
    long Files,
    long TotalFiles,
    DateTime StartedAt,
    PackError? Error);

/// <summary>The warning for a store folder that a sync client covers or that is on a network share.</summary>
/// <param name="Client">The sync client, or <c>network share</c>.</param>
/// <param name="Bytes">The bytes that the client would upload now, when known.</param>
public sealed record LocationWarning(string Client, string Kind, string? Root, string Text, long? Bytes);

/// <summary>The store folder, as <c>GET /v1/packs/location</c> shows it (the PackLocation schema).</summary>
/// <param name="Source"><c>variable</c> (MINNEX_PACKS_DIR), <c>locations</c> (moved by the user) or <c>default</c>.</param>
/// <param name="Kind">What kind of place the folder is in: <c>local</c>, <c>sync</c> or <c>network</c>.</param>
public sealed record LocationView(
    string Path,
    string Source,
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] LocationWarning? Warning,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] MoveProgress? Move)
{
    /// <summary>For a move that starts: the new folder, its kind, and its warning.</summary>
    public MoveTarget? Target { get; init; }
}

public sealed record MoveTarget(string Path, string Kind, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] LocationWarning? Warning);

/// <summary>Snapshot of registered apps and pack references used when checking for unused packs.</summary>
public sealed record PackUsageContext(
    IReadOnlySet<string> InstalledApps,
    IReadOnlyDictionary<string, HashSet<string>> RegisteredPackApps)
{
    public static readonly PackUsageContext Empty = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase));

    public static PackUsageContext FromFunctions(
        IReadOnlyList<Broker.RegisteredFunction> functions,
        IReadOnlyCollection<string>? registeredApps = null)
    {
        var installedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packApps = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        if (registeredApps is not null)
        {
            foreach (var app in registeredApps)
            {
                if (!string.IsNullOrWhiteSpace(app))
                    installedApps.Add(app);
            }
        }

        foreach (var fn in functions)
        {
            if (!string.IsNullOrWhiteSpace(fn.App))
                installedApps.Add(fn.App);
            foreach (var packId in fn.Packs)
            {
                if (!packApps.TryGetValue(packId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    packApps[packId] = set;
                }
                if (!string.IsNullOrWhiteSpace(fn.App))
                    set.Add(fn.App);
            }
        }

        return new PackUsageContext(installedApps, packApps);
    }
}

/// <summary>A single pack version directory eligible for cleanup.</summary>
public sealed record PruneEntry(
    string Id,
    string Version,
    string Folder,
    long Bytes,
    string Reason);

/// <summary>Result of planning pack cleanup without modifying the store.</summary>
public sealed record PrunePlan(
    IReadOnlyList<PruneEntry> SupersededVersions,
    IReadOnlyList<PruneEntry> UnusedPacks,
    long ReclaimableBytes,
    long SupersededBytes,
    long UnusedBytes);

/// <summary>Result of <see cref="PackStore.Prune"/>.</summary>
public sealed record PruneResult(
    bool DryRun,
    bool IncludeUnusedPacks,
    IReadOnlyList<PruneEntry> Removed,
    IReadOnlyList<PruneEntry> SupersededVersions,
    IReadOnlyList<PruneEntry> UnusedPacks,
    long ReclaimedBytes,
    long ReclaimableBytes);
