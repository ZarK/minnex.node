namespace Tjalve.Minnex.Storage.Folders;

/// <summary>What the scan decided about one file (contracts/folder-scan.md, Matching rules).</summary>
public sealed record ScanDecision
{
    /// <summary>new, unchanged, found-again, changed, moved, moved-changed or missing.</summary>
    public required string Outcome { get; init; }

    /// <summary>The observed path; for <c>missing</c>, the entry's last path.</summary>
    public required string Path { get; init; }

    /// <summary>The journal entry the decision is about (a new id for <c>new</c>).</summary>
    public required string EntryId { get; init; }

    /// <summary>The entry's previous path, for <c>moved</c> and <c>moved-changed</c>.</summary>
    public string? From { get; init; }

    /// <summary>The entry that held the observed path and leaves it.</summary>
    public string? Displaced { get; init; }

    /// <summary><c>changed</c>, <c>moved</c> or <c>moved-changed</c> of an entry that was missing.</summary>
    public bool FoundAgain { get; init; }

    /// <summary><c>unchanged</c> with facts that the journal records anew: a file id, a case-only rename, or the availability.</summary>
    public bool Updated { get; init; }

    /// <summary>A new or changed file that is still being written; the journal does not take it yet.</summary>
    public bool Settling { get; init; }

    /// <summary>The observed file; null for <c>missing</c>.</summary>
    public ListedFile? File { get; init; }
}

/// <summary>The counts of a scan.</summary>
public sealed class ScanCounts
{
    /// <summary>Files listed.</summary>
    public int Listed { get; internal set; }

    /// <summary>Listed files that are online-only.</summary>
    public int OnlineOnly { get; internal set; }

    /// <summary>Unchanged files.</summary>
    public int Unchanged { get; internal set; }

    /// <summary>New files.</summary>
    public int New { get; internal set; }

    /// <summary>Changed files.</summary>
    public int Changed { get; internal set; }

    /// <summary>Moved files, also moved and changed.</summary>
    public int Moved { get; internal set; }

    /// <summary>Files that went missing.</summary>
    public int Missing { get; internal set; }

    /// <summary>Missing files that were found again.</summary>
    public int FoundAgain { get; internal set; }

    /// <summary>Files that went away between the listing and their content hash.</summary>
    public int Vanished { get; internal set; }

    /// <summary>Files that are still being written.</summary>
    public int Settling { get; internal set; }
}

/// <summary>A new entry with the name of an entry that went missing in the same scan (rule 6b).</summary>
public sealed record RenameCandidate(string NewEntryId, string MissingEntryId);

/// <summary>The result of <see cref="FolderScanner.ScanAsync"/>.</summary>
public sealed class ScanResult
{
    /// <summary>The scanned root.</summary>
    public required string Root { get; init; }

    /// <summary>The scan's clock.</summary>
    public required long NowMs { get; init; }

    /// <summary>Every decision, <c>unchanged</c> included, in the order the rules made them.</summary>
    public required IReadOnlyList<ScanDecision> Decisions { get; init; }

    /// <summary>The counts.</summary>
    public required ScanCounts Counts { get; init; }

    /// <summary>Rule 6b pairs.</summary>
    public required IReadOnlyList<RenameCandidate> RenameCandidates { get; init; }

    /// <summary>False when a folder could not be listed: its entries were not checked.</summary>
    public required bool Complete { get; init; }

    /// <summary>The journal after this scan. Settling files keep their earlier entry, or none.</summary>
    public required JournalFile Journal { get; init; }
}

/// <summary>Options of <see cref="FolderScanner.ScanAsync"/>.</summary>
public sealed class ScanOptions
{
    /// <summary>The scan's clock, UTC milliseconds. Default now.</summary>
    public long? NowMs { get; init; }

    /// <summary>A file changed less than this long ago is settling. Default 10 seconds.</summary>
    public long QuietMs { get; init; } = 10_000;

    /// <summary>
    /// The content hash (lowercase hex) of a local file, or null when it is gone. Without it, rules 4 and 6 do not run
    /// and rule 2 needs a strong file id. It is never called for an online-only file.
    /// </summary>
    public Func<ListedFile, CancellationToken, ValueTask<string?>>? Hash { get; init; }

    /// <summary>New entry ids. Default <see cref="JournalFile.NewEntryId"/>.</summary>
    public Func<string>? NewId { get; init; }
}

/// <summary>
/// Compares a listing with the journal of the same root and decides, for every file, whether it is unchanged, new,
/// changed, moved or missing (contracts/folder-scan.md, Matching rules). It reads no file, except through the hash
/// function for rules 2 (weak ids), 4 and 6.
/// </summary>
public static class FolderScanner
{
    sealed class Entry
    {
        public required string Id;
        public required string Path;
        public long Size;
        public long ModifiedMs;
        public string? FileId;
        public string? VolumeId;
        public string Availability = "local";
        public string State = "present";
        public string? ContentHash;
        public long FirstSeenMs;
        public long ChangedMs;
        public long SeenMs;
        public long StateChangedMs;

        public static Entry From(JournalEntry e) => new()
        {
            Id = e.Id,
            Path = e.Path,
            Size = e.Size,
            ModifiedMs = e.ModifiedMs,
            FileId = e.FileId,
            VolumeId = e.VolumeId,
            Availability = e.Availability,
            State = e.State,
            ContentHash = e.ContentHash,
            FirstSeenMs = e.FirstSeenMs,
            ChangedMs = e.ChangedMs,
            SeenMs = e.SeenMs,
            StateChangedMs = e.StateChangedMs,
        };

        public JournalEntry ToRecord() => new()
        {
            Id = Id,
            Path = Path,
            Size = Size,
            ModifiedMs = ModifiedMs,
            FileId = FileId,
            VolumeId = VolumeId,
            Availability = Availability,
            State = State,
            ContentHash = ContentHash,
            FirstSeenMs = FirstSeenMs,
            ChangedMs = ChangedMs,
            SeenMs = SeenMs,
            StateChangedMs = StateChangedMs,
        };
    }

    sealed class Tracked
    {
        public required Entry E;
        public JournalEntry? Original;
        public bool Settled;
        public bool Displaced;
        public required string FolderKey;
        public required string NameKey;
    }

    sealed record Deferred(ListedFile File, Tracked? X, List<Tracked> Candidates);

    /// <summary>Scans a listing against a journal of the same root.</summary>
    public static async Task<ScanResult> ScanAsync(FolderListing listing, JournalFile journal, ScanOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ScanOptions();
        var now = options.NowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var quietMs = options.QuietMs;
        var newId = options.NewId ?? JournalFile.NewEntryId;
        var ic = listing.IgnoresCase;
        var fileSystem = listing.FileSystem;
        var strong = listing.IdReliability == "strong";

        var tracked = new OrderedDictionary<string, Tracked>(StringComparer.Ordinal);
        var folders = new Dictionary<string, OrderedDictionary<string, List<Tracked>>>(StringComparer.Ordinal);
        var byFileId = new Dictionary<string, List<Tracked>>(StringComparer.Ordinal);
        var bySize = new Dictionary<long, List<Tracked>>();
        var decisions = new List<ScanDecision>();
        var counts = new ScanCounts { Listed = listing.Files.Count };
        var notObserved = new List<Tracked>();
        var deferred = new List<Deferred>();
        var newEntries = new List<Tracked>();
        var becameMissing = new List<Tracked>();
        var settlingIds = new HashSet<string>(StringComparer.Ordinal);

        (string FolderKey, string NameKey) KeysOf(string path)
        {
            var (folder, name) = FolderKeys.SplitPath(path);
            return (FolderKeys.PathKey(folder, ic), FolderKeys.PathKey(name, ic));
        }

        OrderedDictionary<string, List<Tracked>> FolderMap(string folderKey)
        {
            if (!folders.TryGetValue(folderKey, out var m)) folders[folderKey] = m = new OrderedDictionary<string, List<Tracked>>(StringComparer.Ordinal);
            return m;
        }

        void Track(Tracked t)
        {
            tracked[t.E.Id] = t;
            var m = FolderMap(t.FolderKey);
            if (!m.TryGetValue(t.NameKey, out var list)) m[t.NameKey] = [t];
            else if (!list.Contains(t)) list.Add(t);
        }

        void Untrack(Tracked t)
        {
            if (folders.TryGetValue(t.FolderKey, out var m) && m.TryGetValue(t.NameKey, out var list)) list.Remove(t);
        }

        void IndexFileId(Tracked t)
        {
            if (t.E.FileId is null || t.E.VolumeId is null) return;
            var key = $"{t.E.VolumeId}\n{t.E.FileId}";
            if (!byFileId.TryGetValue(key, out var list)) byFileId[key] = [t];
            else if (!list.Contains(t)) list.Add(t);
        }

        foreach (var entry in journal.Entries)
        {
            var (folderKey, nameKey) = KeysOf(entry.Path);
            var t = new Tracked { E = Entry.From(entry), Original = entry, FolderKey = folderKey, NameKey = nameKey };
            Track(t);
            IndexFileId(t);
            if (!bySize.TryGetValue(entry.Size, out var list)) bySize[entry.Size] = [t];
            else list.Add(t);
        }

        // What the listing saw, for the checks that the Photos scanner makes on the disk.
        var observed = new Dictionary<string, ListedFile>(StringComparer.Ordinal);
        foreach (var f in listing.Files) observed[FolderKeys.PathKey(f.Path, ic)] = f;
        var listedKeys = listing.ListedFolders.Select(f => FolderKeys.PathKey(f, ic)).ToHashSet(StringComparer.Ordinal);
        var notCheckedKeys = listing.UnlistedFolders.Select(f => FolderKeys.PathKey(f.Path, ic))
            .Concat(listing.SkippedFolders.Select(f => FolderKeys.PathKey(f, ic)))
            .ToHashSet(StringComparer.Ordinal);
        var skippedFileKeys = listing.SkippedFiles.Select(f => FolderKeys.PathKey(f, ic)).Distinct(StringComparer.Ordinal).ToList();

        // "listed", "gone" (not there, below a listed folder), or "unknown" (not listed, or left out).
        string FolderState(string folderKey)
        {
            if (listedKeys.Contains(folderKey)) return "listed";
            var current = folderKey;
            while (current.Length > 0)
            {
                if (notCheckedKeys.Contains(current)) return "unknown";
                var parent = FolderKeys.SplitPath(current).Folder;
                if (listedKeys.Contains(parent)) return "gone";
                current = parent;
            }

            return "unknown";
        }

        static string AvailabilityOf(ListedFile f) => f.OnlineOnly ? "online-only" : "local";

        void Emit(ScanDecision d)
        {
            decisions.Add(d);
            switch (d.Outcome)
            {
                case "new": counts.New++; break;
                case "unchanged": counts.Unchanged++; break;
                case "found-again": counts.FoundAgain++; break;
                case "changed":
                    counts.Changed++;
                    if (d.FoundAgain) counts.FoundAgain++;
                    break;
                case "moved":
                case "moved-changed": counts.Moved++; break;
                case "missing": counts.Missing++; break;
            }

            if (d.Settling)
            {
                counts.Settling++;
                settlingIds.Add(d.EntryId);
            }
        }

        bool SettlingOf(ListedFile f) => !f.OnlineOnly && FolderKeys.IsSettling(f.ModifiedMs, f.CreatedMs, now, quietMs);

        void Apply(Tracked t, ListedFile f, string? contentHash, bool setHash)
        {
            var e = t.E;
            if (e.Size != f.Size || e.ModifiedMs != f.ModifiedMs) e.ChangedMs = now;
            if (e.State != "present") e.StateChangedMs = now;
            e.State = "present";
            e.Path = f.Path;
            e.Size = f.Size;
            e.ModifiedMs = f.ModifiedMs;
            e.FileId = f.FileId ?? e.FileId;
            e.VolumeId = f.VolumeId ?? e.VolumeId;
            e.Availability = AvailabilityOf(f);
            e.SeenMs = now;
            if (setHash) e.ContentHash = contentHash;
            IndexFileId(t);
        }

        bool FactsChanged(Tracked t, ListedFile f) =>
            (f.FileId is not null && t.E.FileId != f.FileId)
            || (f.VolumeId is not null && t.E.VolumeId != f.VolumeId)
            || t.E.Path != f.Path
            || t.E.Availability != AvailabilityOf(f);

        Tracked? FindX(string folderKey, string nameKey)
        {
            if (!folders.TryGetValue(folderKey, out var m) || !m.TryGetValue(nameKey, out var list)) return null;
            return list.FirstOrDefault(t => t.E.State == "present" && !t.Settled)
                ?? list.Where(t => t.E.State == "missing" && !t.Settled && !t.Displaced).OrderByDescending(t => t.E.StateChangedMs).FirstOrDefault();
        }

        Tracked? FindByFileId(ListedFile f, Tracked? exclude)
        {
            if (!byFileId.TryGetValue($"{f.VolumeId}\n{f.FileId}", out var list)) return null;
            return list.FirstOrDefault(t => t != exclude && t.E.FileId == f.FileId && t.E.VolumeId == f.VolumeId && !(t.Settled && t.E.State == "present"));
        }

        bool PathHoldsFileId(Tracked t, ListedFile f)
        {
            var state = FolderState(t.FolderKey);
            if (state == "gone") return false;
            if (state == "unknown") return true;
            return observed.TryGetValue(FolderKeys.PathKey(t.E.Path, ic), out var there) && there.FileId == f.FileId && there.VolumeId == f.VolumeId;
        }

        bool PathHoldsFacts(Tracked t)
        {
            var state = FolderState(t.FolderKey);
            if (state == "gone") return false;
            if (state == "unknown") return true;
            return observed.TryGetValue(FolderKeys.PathKey(t.E.Path, ic), out var there)
                && there.Size == t.E.Size && FolderKeys.TimesEqual(there.ModifiedMs, t.E.ModifiedMs, fileSystem);
        }

        var hashCache = new Dictionary<string, string?>(StringComparer.Ordinal);
        async ValueTask<string?> HashOf(ListedFile f)
        {
            if (options.Hash is null || f.OnlineOnly) return null;
            if (!hashCache.TryGetValue(f.Path, out var hash)) hashCache[f.Path] = hash = await options.Hash(f, cancellationToken).ConfigureAwait(false);
            return hash;
        }

        async ValueTask<bool> HashEquals(ListedFile f, Tracked t)
        {
            if (t.E.ContentHash is null || options.Hash is null || f.OnlineOnly) return false;
            return await HashOf(f).ConfigureAwait(false) == t.E.ContentHash;
        }

        void EmitNew(ListedFile f, string? contentHash)
        {
            var id = newId();
            var e = new Entry
            {
                Id = id,
                Path = f.Path,
                Size = f.Size,
                ModifiedMs = f.ModifiedMs,
                FileId = f.FileId,
                VolumeId = f.VolumeId,
                Availability = AvailabilityOf(f),
                State = "present",
                ContentHash = contentHash,
                FirstSeenMs = now,
                ChangedMs = now,
                SeenMs = now,
                StateChangedMs = now,
            };
            var (folderKey, nameKey) = KeysOf(f.Path);
            var t = new Tracked { E = e, Original = null, Settled = true, FolderKey = folderKey, NameKey = nameKey };
            Track(t);
            IndexFileId(t);
            newEntries.Add(t);
            Emit(new ScanDecision { Outcome = "new", Path = f.Path, EntryId = id, File = f, Settling = SettlingOf(f) });
        }

        void EmitChanged(ListedFile f, Tracked x, string? contentHash)
        {
            var foundAgain = x.E.State != "present";
            Emit(new ScanDecision { Outcome = "changed", Path = f.Path, EntryId = x.E.Id, File = f, FoundAgain = foundAgain, Settling = SettlingOf(f) });
            x.Settled = true;
            Apply(x, f, contentHash, setHash: true);
        }

        void EmitMove(string outcome, ListedFile f, Tracked y, Tracked? x)
        {
            string? displaced = null;
            if (x is not null && x.E.State == "present" && x != y)
            {
                x.Displaced = true;
                x.E.State = "missing";
                x.E.StateChangedMs = now;
                displaced = x.E.Id;
            }

            var foundAgain = y.E.State != "present";
            Emit(new ScanDecision
            {
                Outcome = outcome,
                Path = f.Path,
                EntryId = y.E.Id,
                From = y.E.Path,
                File = f,
                Displaced = displaced,
                FoundAgain = foundAgain,
                Settling = outcome == "moved-changed" && SettlingOf(f),
            });
            Untrack(y);
            (y.FolderKey, y.NameKey) = KeysOf(f.Path);
            y.Displaced = false;
            y.Settled = true;
            Apply(y, f, null, setHash: outcome == "moved-changed");
            Track(y);
        }

        void MarkMissing(Tracked t)
        {
            if (t.Settled && t.E.State == "present") return;
            if (t.E.State != "missing") t.E.StateChangedMs = now;
            t.E.State = "missing";
            t.Settled = true;
            becameMissing.Add(t);
            Emit(new ScanDecision { Outcome = "missing", Path = t.E.Path, EntryId = t.E.Id });
        }

        async ValueTask Match(ListedFile f, string folderKey, string nameKey)
        {
            var x = FindX(folderKey, nameKey);
            var idsUsable = listing.IdReliability != "unusable" && f.FileId is not null && f.VolumeId is not null;

            // Rule 1: unchanged.
            if (x is not null && x.E.Size == f.Size && FolderKeys.TimesEqual(x.E.ModifiedMs, f.ModifiedMs, fileSystem))
            {
                var sameId = x.E.FileId is not null && x.E.FileId == f.FileId && x.E.VolumeId == f.VolumeId;
                if (sameId || !idsUsable || FindByFileId(f, x) is null)
                {
                    if (x.E.State != "present")
                    {
                        Emit(new ScanDecision { Outcome = "found-again", Path = f.Path, EntryId = x.E.Id, File = f });
                    }
                    else
                    {
                        Emit(new ScanDecision { Outcome = "unchanged", Path = f.Path, EntryId = x.E.Id, File = f, Updated = FactsChanged(x, f) });
                    }

                    x.Settled = true;
                    Apply(x, f, null, setHash: false);
                    return;
                }
            }

            // Rules 2 and 3: another entry has the observed file id, and its own path no longer holds it.
            if (idsUsable)
            {
                var y = FindByFileId(f, x);
                if (y is not null && !PathHoldsFileId(y, f))
                {
                    var sameFacts = y.E.Size == f.Size && FolderKeys.TimesEqual(y.E.ModifiedMs, f.ModifiedMs, fileSystem);
                    if (sameFacts && (strong || await HashEquals(f, y).ConfigureAwait(false)))
                    {
                        EmitMove("moved", f, y, x);
                        return;
                    }

                    if (!sameFacts && strong)
                    {
                        EmitMove("moved-changed", f, y, x);
                        return;
                    }
                }
            }

            // Rules 4 and 6: an entry that left its path has the same size (and, with an entry at the path, the same time).
            if (options.Hash is not null && !f.OnlineOnly)
            {
                var candidates = new List<Tracked>();
                foreach (var c in bySize.GetValueOrDefault(f.Size) ?? [])
                {
                    if (c == x || (c.Settled && c.E.State == "present") || c.E.Size != f.Size) continue;
                    if (x is not null && !FolderKeys.TimesEqual(c.E.ModifiedMs, f.ModifiedMs, fileSystem)) continue;
                    if (c.E.State == "missing" || c.Displaced || !PathHoldsFacts(c)) candidates.Add(c);
                }

                if (candidates.Count > 0)
                {
                    if (x is not null) x.Settled = true;
                    deferred.Add(new Deferred(f, x, candidates));
                    return;
                }
            }

            // Rule 5: changed in place.
            if (x is not null)
            {
                EmitChanged(f, x, null);
                return;
            }

            // Rule 7: new.
            EmitNew(f, null);
        }

        // The walk: each listed folder's files in name order, then the folder's entries that no file took.
        var filesByFolder = new Dictionary<string, List<ListedFile>>(StringComparer.Ordinal);
        foreach (var f in listing.Files)
        {
            var k = FolderKeys.PathKey(FolderKeys.SplitPath(f.Path).Folder, ic);
            if (!filesByFolder.TryGetValue(k, out var list)) filesByFolder[k] = [f];
            else list.Add(f);
            if (f.OnlineOnly) counts.OnlineOnly++;
        }

        var skippedByFolder = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var k in skippedFileKeys)
        {
            var (folder, name) = FolderKeys.SplitPath(k);
            if (!skippedByFolder.TryGetValue(folder, out var s)) skippedByFolder[folder] = s = new HashSet<string>(StringComparer.Ordinal);
            s.Add(name);
        }

        var walked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in listing.ListedFolders)
        {
            var folderKey = FolderKeys.PathKey(folder, ic);
            if (!walked.Add(folderKey)) continue;
            var seen = new HashSet<string>(skippedByFolder.GetValueOrDefault(folderKey) ?? [], StringComparer.Ordinal);
            foreach (var f in filesByFolder.GetValueOrDefault(folderKey) ?? [])
            {
                var nameKey = FolderKeys.PathKey(FolderKeys.SplitPath(f.Path).Name, ic);
                seen.Add(nameKey);
                await Match(f, folderKey, nameKey).ConfigureAwait(false);
            }

            if (folders.TryGetValue(folderKey, out var m))
            {
                foreach (var list in m.Values.ToList())
                {
                    foreach (var t in list.ToList())
                    {
                        if (t.E.State != "present" || t.Settled) continue;
                        if (!t.Displaced && !seen.Contains(t.NameKey)) notObserved.Add(t);
                        else if (seen.Contains(t.NameKey)) t.Settled = true; // A name the listing left out (hidden, ignored): not checked.
                    }
                }
            }
        }

        // Settle: pair the observations that wait for their content hash.
        if (deferred.Count > 0)
        {
            var hashed = new List<(Deferred D, string Hash)>();
            foreach (var d in deferred)
            {
                var hash = await HashOf(d.File).ConfigureAwait(false);
                if (hash is null)
                {
                    counts.Vanished++;
                    if (d.X is not null) d.X.Settled = false;
                    continue;
                }

                hashed.Add((d, hash));
            }

            var paired = new HashSet<Deferred>();
            var used = new HashSet<string>(StringComparer.Ordinal);
            var groups = new OrderedDictionary<string, List<Deferred>>(StringComparer.Ordinal);
            foreach (var (d, hash) in hashed)
            {
                if (!groups.TryGetValue(hash, out var g)) groups[hash] = [d];
                else g.Add(d);
            }

            foreach (var (hash, observations) in groups)
            {
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                var candidates = new List<Tracked>();
                foreach (var d in observations)
                {
                    foreach (var c in d.Candidates)
                    {
                        if (!seenIds.Add(c.E.Id)) continue;
                        if (!(c.Settled && c.E.State == "present") && c.E.ContentHash == hash) candidates.Add(c);
                    }
                }

                var pairs = new List<(Deferred D, Tracked C)>();
                var sortedObservations = observations.OrderBy(d => d.File.Path, StringComparer.Ordinal).ToList();
                foreach (var d in sortedObservations)
                {
                    var nameKey = KeysOf(d.File.Path).NameKey;
                    var same = candidates.Where(c => !used.Contains(c.E.Id) && c.NameKey == nameKey).OrderBy(c => c.E.Path, StringComparer.Ordinal).FirstOrDefault();
                    if (same is not null)
                    {
                        used.Add(same.E.Id);
                        paired.Add(d);
                        pairs.Add((d, same));
                    }
                }

                var restCandidates = candidates.Where(c => !used.Contains(c.E.Id)).OrderBy(c => c.E.Path, StringComparer.Ordinal).ToList();
                var restObservations = sortedObservations.Where(d => !paired.Contains(d)).ToList();
                for (var i = 0; i < Math.Min(restCandidates.Count, restObservations.Count); i++)
                {
                    used.Add(restCandidates[i].E.Id);
                    paired.Add(restObservations[i]);
                    pairs.Add((restObservations[i], restCandidates[i]));
                }

                foreach (var (d, c) in pairs.OrderBy(p => p.D.File.Path, StringComparer.Ordinal)) EmitMove("moved", d.File, c, d.X);
            }

            foreach (var (d, hash) in hashed)
            {
                if (paired.Contains(d)) continue;
                if (d.X is not null && !d.X.Displaced) EmitChanged(d.File, d.X, hash);
                else EmitNew(d.File, hash);
            }
        }

        // Settle: entries that are gone from completely listed folders become missing.
        foreach (var t in notObserved)
        {
            if (!t.Settled && t.E.State == "present") MarkMissing(t);
        }

        foreach (var t in tracked.Values.ToList())
        {
            if (t.Displaced && !t.Settled) MarkMissing(t);
        }

        foreach (var t in tracked.Values.ToList())
        {
            if (t.Settled || t.Displaced || t.E.State != "present" || listedKeys.Contains(t.FolderKey)) continue;
            if (FolderState(t.FolderKey) == "gone") MarkMissing(t);
        }

        // Rule 6b: each entry that went missing is the rename candidate of at most one new entry with its name.
        var renameCandidates = new List<RenameCandidate>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var created in newEntries.OrderBy(t => t.E.Path, StringComparer.Ordinal))
        {
            var missing = becameMissing.Where(t => !taken.Contains(t.E.Id) && t.NameKey == created.NameKey).OrderBy(t => t.E.Path, StringComparer.Ordinal).FirstOrDefault();
            if (missing is not null)
            {
                taken.Add(missing.E.Id);
                renameCandidates.Add(new RenameCandidate(created.E.Id, missing.E.Id));
            }
        }

        var entries = new List<JournalEntry>();
        foreach (var t in tracked.Values)
        {
            if (settlingIds.Contains(t.E.Id))
            {
                if (t.Original is not null) entries.Add(t.Original);
            }
            else
            {
                entries.Add(t.E.ToRecord());
            }
        }

        // A stable sort, as in the reference implementation: two entries can share a path (a displaced one and its successor).
        entries = entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
        return new ScanResult
        {
            Root = listing.Root,
            NowMs = now,
            Decisions = decisions,
            Counts = counts,
            RenameCandidates = renameCandidates,
            Complete = listing.Complete,
            Journal = new JournalFile(listing.Root, now, entries),
        };
    }
}
