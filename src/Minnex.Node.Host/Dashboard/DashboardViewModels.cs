using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Pool;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Dashboard;

/// <summary>
/// Read-only view-model metadata describing how a pack maps to Minnex apps, categories,
/// and plain-English descriptions for the <c>minnex-node open</c> browser dashboard.
/// </summary>
public sealed record PackDashboardMeta(
    string Category,
    string CategoryLabel,
    string DisplayTitle,
    string Description,
    IReadOnlyList<string> UsedBy,
    bool IsSharedCore,
    bool IsForInstalledApp);

/// <summary>
/// Enriched read-only pack entry returned by <c>/v1/dashboard</c> so the UI can group and
/// filter packs by app scope and category without altering <see cref="PackStore"/> or manifests.
/// </summary>
public sealed record DashboardPackView(
    string Id,
    string Title,
    string DisplayTitle,
    string Description,
    string Kind,
    string Category,
    string CategoryLabel,
    string State,
    string? Active,
    IReadOnlyList<PackVersion> Versions,
    PackLicense License,
    PackAcceptance Acceptance,
    InstallProgress? Install,
    string? Path,
    IReadOnlyList<string> UsedBy,
    bool IsSharedCore,
    bool IsForInstalledApp,
    IReadOnlyList<string> Capabilities,
    string? Publisher = null,
    long TotalBytes = 0);

/// <summary>
/// Summary of a Minnex app known to this Node, either registered locally or referenced by the catalog.
/// </summary>
public sealed record DashboardAppSummary(
    string Id,
    string Label,
    bool Installed,
    int FunctionCount,
    int PackCount);

/// <summary>
/// Read-only view-model helpers for Direction A dashboard redesign:
/// app-first grouping, category filtering, plain-English pack metadata, and system memory readout.
/// </summary>
public static class DashboardViewModels
{
    public const string CategoryVision = "vision";
    public const string CategoryMapsPlaces = "maps-places";
    public const string CategoryBooksTexts = "books-texts";
    public const string CategoryReferenceData = "reference-data";
    public const string CategorySpeechAudio = "speech-audio";
    public const string CategoryTextSearch = "text-search";

    public const string AppPhotos = "photos";
    public const string AppStudio = "studio";
    public const string AppConversations = "conversations";
    public const string AppStudy = "study";
    public const string AppShared = "shared";

    public static readonly IReadOnlyList<(string Id, string Label)> KnownCategories =
    [
        (CategoryVision, "Vision"),
        (CategoryMapsPlaces, "Maps & Places"),
        (CategoryBooksTexts, "Books & Texts"),
        (CategoryReferenceData, "Reference & Data"),
        (CategorySpeechAudio, "Speech & Audio"),
        (CategoryTextSearch, "Text & Search"),
    ];

    public static readonly IReadOnlyList<(string Id, string Label)> KnownOtherApps =
    [
        (AppStudio, "Studio"),
        (AppConversations, "Conversations"),
        (AppStudy, "Study"),
    ];

    static readonly HashSet<string> HiddenShelfPacks = new(StringComparer.OrdinalIgnoreCase)
    {
        "sface-2021dec",
    };

    static readonly HashSet<string> KnownStudyFilePackIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "world-history-atlas",
        "historical-map",
        "open-historical-map",
        "wikidata-realms",
        "lineage",
        "world-settlements",
        "world-settlement-art",
        "world-map-art",
        "world-landmarks",
        "ohm-boundaries",
        "environment-layers",
    };

    static readonly Dictionary<string, (string Category, string Title, string Description, string[] Apps, bool Shared)> KnownPacks =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["auraface-glintr100"] = (CategoryVision, "Face recognition (AuraFace)", "Matches recurring faces across photos privately on this computer.", [AppPhotos], false),
            ["caloriek"] = (CategoryVision, "Food & meal estimate", "Estimates dishes and meal details in food photos locally.", [AppPhotos], false),
            ["copynce-vits-224"] = (CategoryVision, "Duplicate & similar photo finder", "Finds exact copies, bursts, and visually similar images.", [AppPhotos], false),
            ["dinov2-small"] = (CategoryVision, "Pet & animal recognition", "Groups photos of the same pets and animals together.", [AppPhotos], false),
            ["image-tag-labels"] = (CategoryVision, "Photo tag vocabulary", "Provides readable labels for objects, scenes, and tags.", [AppPhotos], false),
            ["kokoro-82m"] = (CategorySpeechAudio, "Text to speech (Kokoro)", "Natural-sounding offline voice synthesis for replies and narration.", [AppConversations, AppStudy], true),
            ["map-assets"] = (CategoryMapsPlaces, "Map fonts & icons", "Labels, symbols, and styling assets for offline maps.", [AppPhotos], true),
            ["map-nordics-z15"] = (CategoryMapsPlaces, "Nordic street map", "Detailed offline street map tiles for the Nordic region up to zoom 15.", [AppPhotos], false),
            ["map-terrain-nordics-z12"] = (CategoryMapsPlaces, "Nordic terrain map", "Elevation contours and terrain shading for the Nordic region.", [AppPhotos], false),
            ["map-world-z8"] = (CategoryMapsPlaces, "World base map", "Offline world map tiles for zoomed-out browsing and trips.", [AppPhotos], true),
            ["mediapipe-face-landmarker"] = (CategoryVision, "Face landmarks & expressions", "Finds facial features, expressions, and head orientation.", [AppPhotos], false),
            ["minnex-face-age-head-v2"] = (CategoryVision, "Face age head", "Estimates face age and uncertainty from local face embeddings.", [AppPhotos], false),
            ["minnex-face-age-vision-v2"] = (CategoryVision, "Face age vision", "Estimates face age and uncertainty directly from face crops.", [AppPhotos], false),
            ["multilingual-e5-small"] = (CategoryTextSearch, "Multilingual text search", "Semantic search across notes, captions, and text in many languages.", [AppConversations, AppStudy], false),
            ["places-no-addresses"] = (CategoryMapsPlaces, "Norwegian addresses", "Offline lookup for Norwegian street addresses.", [AppPhotos], false),
            ["places-no-names"] = (CategoryMapsPlaces, "Norwegian place names", "Offline gazetteer of Norwegian towns, lakes, and landmarks.", [AppPhotos], false),
            ["places-no-trails"] = (CategoryMapsPlaces, "Norwegian trails", "Offline trail and hiking route names across Norway.", [AppPhotos], false),
            ["places-regions"] = (CategoryMapsPlaces, "Countries & regions", "Global country, state, and region boundaries for place grouping.", [AppPhotos], true),
            ["places-time-zones"] = (CategoryMapsPlaces, "Time-zone outlines", "Offline time-zone lookup from photo GPS coordinates.", [AppPhotos], true),
            ["pp-lcnet-x1-0-textline-ori"] = (CategoryTextSearch, "Text line orientation", "Detects rotated or upside-down lines before reading text.", [AppPhotos, AppStudy], false),
            ["pp-ocrv6-medium-rec"] = (CategoryTextSearch, "Text reader (OCR)", "Reads printed and handwritten text found inside images and documents.", [AppPhotos, AppStudy], false),
            ["pp-ocrv6-small-det"] = (CategoryTextSearch, "Text detector (OCR)", "Locates text regions inside photos, receipts, and screenshots.", [AppPhotos, AppStudy], false),
            ["siglip2-base-patch16-224"] = (CategoryVision, "Visual & photo search (SigLIP 2)", "Lets you search photos by plain-English descriptions offline.", [AppPhotos], true),
            ["silero-vad"] = (CategorySpeechAudio, "Voice activity detection", "Detects when someone is speaking to trim silence cleanly.", [AppConversations, AppStudio], true),
            ["vit-base-sensitivity-detector"] = (CategoryVision, "Sensitivity filter", "Locally detects sensitive images so they stay hidden when requested.", [AppPhotos], false),
            ["whisper-large-v3-turbo"] = (CategorySpeechAudio, "Speech to text (Whisper Turbo)", "High-accuracy local transcription for audio and video.", [AppConversations, AppStudio, AppStudy], false),
            ["whisper-small"] = (CategorySpeechAudio, "Speech to text (Whisper Small)", "Fast, lightweight offline transcription for lower-memory devices.", [AppConversations, AppStudio, AppStudy], true),
            ["yolox-s-2022nov"] = (CategoryVision, "Object & pet detector", "Detects people, pets, and everyday objects inside photos.", [AppPhotos], false),
            ["yunet-2023mar"] = (CategoryVision, "Face detector (YuNet)", "Finds faces in photos before recognition and grouping.", [AppPhotos], false),
        };

    public static string CategoryLabel(string category) => category switch
    {
        CategoryVision => "Vision",
        CategoryMapsPlaces => "Maps & Places",
        CategoryBooksTexts => "Books & Texts",
        CategoryReferenceData => "Reference & Data",
        CategorySpeechAudio => "Speech & Audio",
        CategoryTextSearch => "Text & Search",
        _ => "Reference & Data",
    };

    /// <summary>
    /// Calm, plain-English hardware note shown in Overview when this computer runs on CPU only.
    /// </summary>
    public const string CpuOnlyHardwareNote =
        "Running on CPU. All local models work here; connecting another computer with a GPU speeds up large imports and AI indexing (faces, visual search, and text).";

    /// <summary>
    /// Returns <see cref="CpuOnlyHardwareNote"/> when no GPU is detected or active,
    /// or <c>null</c> whenever GPU acceleration is present.
    /// </summary>
    public static string? GetHardwareNote(string? gpuModel) =>
        DefaultHardwareProbe.IsPlaceholderGpuName(gpuModel) ? CpuOnlyHardwareNote : null;

    /// <summary>
    /// Formats a calm, plain-English banner summary for the Models &amp; Packs cleanup banner,
    /// or returns <c>null</c> when no disk space can be reclaimed.
    /// </summary>
    public static string? FormatPruneSummary(PrunePlan? plan)
    {
        if (plan is null || plan.ReclaimableBytes <= 0) return null;
        var count = plan.SupersededVersions.Count + plan.UnusedPacks.Count;
        if (count == 0) return null;
        var size = LocationCheck.FormatBytes(plan.ReclaimableBytes);
        return $"Reclaim {size} from {count} old or unused model {(count == 1 ? "version" : "versions")}";
    }

    public static string AppLabel(string appId) => appId.ToLowerInvariant() switch
    {
        AppPhotos => "Photos",
        AppStudio => "Studio",
        AppConversations => "Conversations",
        AppStudy => "Study",
        AppShared => "Shared core",
        "" => "Shared core",
        _ => char.ToUpperInvariant(appId[0]) + appId[1..],
    };

    public static long ReadTotalMemoryBytes()
    {
        try
        {
            var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return bytes > 0 ? bytes : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Computes a pack's active or manifest byte size reliably for display and size sorting.</summary>
    public static long ComputeTotalBytes(PackView pack)
    {
        if (pack.Install is { Phase: "downloading" or "verifying" or "activating", BytesTotal: > 0 })
            return pack.Install.BytesTotal;

        var targetVersion = pack.Active ?? pack.Manifest?.Version;
        if (targetVersion is not null)
        {
            var match = pack.Versions.FirstOrDefault(v => string.Equals(v.Version, targetVersion, StringComparison.Ordinal));
            if (match is { Bytes: > 0 })
                return match.Bytes;
        }

        if (pack.Manifest is { TotalBytes: > 0 })
            return pack.Manifest.TotalBytes;

        var installed = pack.Versions.FirstOrDefault(v => v.Installed && v.Bytes > 0);
        if (installed is not null)
            return installed.Bytes;

        for (var i = pack.Versions.Count - 1; i >= 0; i--)
        {
            if (pack.Versions[i].Bytes > 0)
                return pack.Versions[i].Bytes;
        }

        return pack.Install?.BytesTotal is > 0 ? pack.Install.BytesTotal : 0L;
    }

    public static PackDashboardMeta ClassifyPack(
        PackView pack,
        IReadOnlySet<string> installedApps,
        IReadOnlyDictionary<string, HashSet<string>> registeredPackApps)
    {
        var capabilities = pack.Manifest?.Capabilities ?? [];
        var usedBy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (registeredPackApps.TryGetValue(pack.Id, out var declaredApps))
        {
            foreach (var app in declaredApps)
            {
                if (!string.IsNullOrWhiteSpace(app))
                    usedBy.Add(app);
            }
        }

        foreach (var app in pack.UsedBy)
        {
            if (!string.IsNullOrWhiteSpace(app))
                usedBy.Add(app);
        }

        string category;
        string displayTitle;
        string description;
        bool isSharedCore;

        if (KnownPacks.TryGetValue(pack.Id, out var known))
        {
            category = known.Category;
            displayTitle = string.IsNullOrWhiteSpace(known.Title) ? pack.Title : known.Title;
            description = known.Description;
            isSharedCore = known.Shared;
            foreach (var app in known.Apps)
                usedBy.Add(app);
        }
        else
        {
            if (usedBy.Count == 0 && IsStudyFilePack(pack))
                usedBy.Add(AppStudy);

            category = InferCategory(pack.Kind, capabilities);
            displayTitle = pack.Title;
            description = InferDescription(pack, category);
            isSharedCore = usedBy.Count > 1 || usedBy.Count == 0;
        }

        // If no apps are installed/registered yet, treat Photos as the default local app scope
        // so packs aren't all hidden away in "Other Minnex apps".
        var orderedApps = usedBy
            .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        bool isForInstalledApp = isSharedCore || orderedApps.Length == 0 || orderedApps.Any(installedApps.Contains);
        if (installedApps.Count == 0)
        {
            isForInstalledApp = isSharedCore || orderedApps.Length == 0 || orderedApps.Contains(AppPhotos, StringComparer.OrdinalIgnoreCase);
        }

        return new PackDashboardMeta(
            Category: category,
            CategoryLabel: CategoryLabel(category),
            DisplayTitle: displayTitle,
            Description: description,
            UsedBy: orderedApps,
            IsSharedCore: isSharedCore,
            IsForInstalledApp: isForInstalledApp);
    }

    public static IReadOnlyList<DashboardPackView> EnrichPacks(
        IReadOnlyList<PackView> packs,
        IReadOnlyList<RegisteredFunction> functions,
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
                set.Add(fn.App);
            }
        }

        return packs
            .Where(pack => !HiddenShelfPacks.Contains(pack.Id))
            .Select(pack =>
        {
            var meta = ClassifyPack(pack, installedApps, packApps);
            var capabilities = pack.Manifest?.Capabilities ?? [];
            return new DashboardPackView(
                Id: pack.Id,
                Title: pack.Title,
                DisplayTitle: meta.DisplayTitle,
                Description: meta.Description,
                Kind: pack.Kind,
                Category: meta.Category,
                CategoryLabel: meta.CategoryLabel,
                State: pack.State,
                Active: pack.Active,
                Versions: pack.Versions,
                License: pack.License,
                Acceptance: pack.Acceptance,
                Install: pack.Install,
                Path: pack.Path,
                UsedBy: meta.UsedBy,
                IsSharedCore: meta.IsSharedCore,
                IsForInstalledApp: meta.IsForInstalledApp,
                Capabilities: capabilities,
                Publisher: pack.Manifest?.Source?.Publisher,
                TotalBytes: ComputeTotalBytes(pack));
        }).ToArray();
    }

    public static IReadOnlyList<DashboardAppSummary> SummarizeApps(
        IReadOnlyList<DashboardPackView> packs,
        IReadOnlyList<RegisteredFunction> functions,
        IReadOnlyCollection<string>? registeredApps = null)
    {
        var installedCounts = functions
            .Where(f => !string.IsNullOrWhiteSpace(f.App))
            .GroupBy(f => f.App, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var registeredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (registeredApps is not null)
        {
            foreach (var app in registeredApps)
            {
                if (!string.IsNullOrWhiteSpace(app))
                    registeredSet.Add(app);
            }
        }

        var allAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in installedCounts.Keys)
            allAppIds.Add(id);
        foreach (var id in registeredSet)
            allAppIds.Add(id);
        foreach (var pack in packs)
        {
            foreach (var app in pack.UsedBy)
                allAppIds.Add(app);
        }
        foreach (var (id, _) in KnownOtherApps)
            allAppIds.Add(id);

        return allAppIds
            .Select(id =>
            {
                var fnCount = installedCounts.GetValueOrDefault(id, 0);
                var installed = fnCount > 0 || registeredSet.Contains(id);
                var packCount = packs.Count(p => p.UsedBy.Contains(id, StringComparer.OrdinalIgnoreCase));
                return new DashboardAppSummary(id, AppLabel(id), installed, fnCount, packCount);
            })
            .OrderByDescending(a => a.Installed)
            .ThenBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    static bool IsStudyFilePack(PackView pack)
    {
        if (string.Equals(pack.Kind, "corpus", StringComparison.OrdinalIgnoreCase))
            return true;

        var isFilePack = pack.Manifest is null
            ? pack.Kind is "data" or "map"
            : string.Equals(pack.Manifest.Engine, "files", StringComparison.OrdinalIgnoreCase);

        if (!isFilePack)
            return false;

        if (KnownStudyFilePackIds.Contains(pack.Id)
            || pack.Id.EndsWith("-annotations", StringComparison.OrdinalIgnoreCase)
            || pack.Id.EndsWith("-evidence", StringComparison.OrdinalIgnoreCase)
            || pack.Id.EndsWith("-editions", StringComparison.OrdinalIgnoreCase)
            || pack.Id.StartsWith("ebible-", StringComparison.OrdinalIgnoreCase)
            || pack.Id.StartsWith("study-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var homepage = pack.Manifest?.Source?.Homepage;
        if (!string.IsNullOrWhiteSpace(homepage)
            && homepage.Contains("minnex.study", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var derivedUrl = pack.Manifest?.DerivedFrom?.Url;
        return !string.IsNullOrWhiteSpace(derivedUrl)
            && derivedUrl.Contains("minnex.study", StringComparison.OrdinalIgnoreCase);
    }

    static string InferCategory(string kind, IReadOnlyList<string> capabilities)
    {
        if (string.Equals(kind, "corpus", StringComparison.OrdinalIgnoreCase))
            return CategoryBooksTexts;

        if (string.Equals(kind, "map", StringComparison.OrdinalIgnoreCase)
            || capabilities.Any(c => c.StartsWith("map.", StringComparison.OrdinalIgnoreCase) || c.StartsWith("places.", StringComparison.OrdinalIgnoreCase)))
        {
            return CategoryMapsPlaces;
        }
        if (capabilities.Any(c => c is "stt" or "tts" or "vad"
            || c.StartsWith("audio.", StringComparison.OrdinalIgnoreCase)
            || c.StartsWith("speech.", StringComparison.OrdinalIgnoreCase)))
        {
            return CategorySpeechAudio;
        }
        if (capabilities.Any(c => c is "ocr" or "embed.text" or "chat"
            || c.StartsWith("text.", StringComparison.OrdinalIgnoreCase)))
        {
            return CategoryTextSearch;
        }
        if (string.Equals(kind, "data", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "tool", StringComparison.OrdinalIgnoreCase))
        {
            return CategoryReferenceData;
        }
        return CategoryVision;
    }

    static string InferDescription(PackView pack, string category)
    {
        var notice = pack.Manifest?.DerivedFrom?.Notice?.Trim();
        var rawPublisher = pack.Manifest?.Source?.Publisher?.Trim();
        var publisher = string.IsNullOrWhiteSpace(rawPublisher) ? null : rawPublisher.TrimEnd('.');
        var rawSpdx = pack.License?.Spdx?.Trim();
        var spdx = !string.IsNullOrWhiteSpace(rawSpdx) && !string.Equals(rawSpdx, "unknown", StringComparison.OrdinalIgnoreCase)
            ? rawSpdx
            : null;

        static string EnsureSentence(string text) =>
            text[^1] is '.' or '!' or '?' ? text : text + ".";

        return category switch
        {
            CategoryBooksTexts => !string.IsNullOrWhiteSpace(notice)
                ? EnsureSentence(notice)
                : !string.IsNullOrWhiteSpace(publisher)
                    ? (spdx is not null
                        ? $"Offline text corpus from {publisher} ({spdx})."
                        : $"Offline text corpus from {publisher}.")
                    : "Offline text corpus stored locally.",
            CategoryReferenceData => !string.IsNullOrWhiteSpace(notice)
                ? EnsureSentence(notice)
                : !string.IsNullOrWhiteSpace(publisher)
                    ? $"Offline reference data from {publisher}."
                    : "Offline reference and annotation data stored locally.",
            CategoryMapsPlaces => !string.IsNullOrWhiteSpace(notice)
                ? EnsureSentence(notice)
                : !string.IsNullOrWhiteSpace(publisher)
                    ? (string.Equals(pack.Kind, "map", StringComparison.OrdinalIgnoreCase)
                        ? $"Offline map data from {publisher}."
                        : $"Offline places and location data from {publisher}.")
                    : (string.Equals(pack.Kind, "map", StringComparison.OrdinalIgnoreCase)
                        ? "Offline map tiles and cartography data stored locally."
                        : "Offline places and location lookup data."),
            CategorySpeechAudio => "Local audio and speech processing model.",
            CategoryTextSearch => "Local text recognition, search, or language model.",
            _ => "Local computer-vision model running privately on this computer.",
        };
    }
}
