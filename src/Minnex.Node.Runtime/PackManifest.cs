using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Minnex.Node.Runtime;

/// <summary>
/// One version of one pack: a manifest in the minnex.pack/1 format of the packs contract (minnex.core
/// contracts/packs.md). <see cref="Read"/> refuses a manifest that breaks a rule of the contract's schema.
/// </summary>
public sealed record PackManifest(
    [property: JsonRequired] string Format,
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Version,
    [property: JsonRequired] string Title,
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string Engine,
    [property: JsonRequired] IReadOnlyList<string> Capabilities,
    [property: JsonRequired] string Origin,
    PackDerivedFrom? DerivedFrom,
    [property: JsonRequired] PackSource Source,
    [property: JsonRequired] PackLicense License,
    PackHardware? Hardware,
    [property: JsonRequired] IReadOnlyList<PackFile> Files,
    PackRecipe? Recipe = null)
{
    public const string FormatName = "minnex.pack/1";

    /// <summary>
    /// Names as the schema spells them, numbers as numbers, every property the schema requires present and no other
    /// property.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
    };

    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new("^[0-9A-Za-z][0-9A-Za-z._+-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex CapabilityPattern = new(@"^[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)*$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha1Pattern = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The digest of the exact bytes of this version: the SHA-256, in lowercase hex, of one line
    /// <c>&lt;sha256&gt;  &lt;path&gt;\n</c> for each file, sorted by path in ordinal byte order.
    /// </summary>
    [JsonIgnore]
    public string Digest
    {
        get
        {
            var lines = new StringBuilder();
            foreach (var file in Files.OrderBy(file => file.Path, StringComparer.Ordinal))
            {
                lines.Append(file.Sha256).Append("  ").Append(file.Path).Append('\n');
            }

            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString())));
        }
    }

    /// <summary>The folder of this version in the pack store, relative to its root: <c>&lt;id&gt;/&lt;version&gt;-&lt;sha8&gt;</c>.</summary>
    [JsonIgnore]
    public string Folder => $"{Id}/{Version}-{Digest[..8]}";

    [JsonIgnore]
    public long TotalBytes => Files.Sum(file => file.Bytes);

    public static PackManifest Read(ReadOnlySpan<byte> json)
    {
        PackManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PackManifest>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The pack manifest is not valid {FormatName} JSON: {ex.Message}", ex);
        }

        if (manifest is null)
        {
            throw new InvalidDataException("The pack manifest is empty.");
        }

        manifest.Check();
        return manifest;
    }

    public string Write() => JsonSerializer.Serialize(this, JsonOptions);

    private void Check()
    {
        Require(Format == FormatName, $"format is '{Format}', not '{FormatName}'");
        Require(Id is not null && IdPattern.IsMatch(Id) && Id != "location", $"id '{Id}' is not a pack id");
        Require(Version is not null && VersionPattern.IsMatch(Version), $"version '{Version}' is not a pack version");
        Require(!string.IsNullOrEmpty(Title), "title is empty");
        Require(Kind is "model" or "map" or "data" or "corpus" or "tool", $"kind '{Kind}' is not known");
        Require(Engine is "onnx" or "generative" or "files", $"engine '{Engine}' is not known");
        Require(Capabilities is not null && Capabilities.All(capability => capability is not null && CapabilityPattern.IsMatch(capability)), "a capability is not a capability name");
        Require(Capabilities!.Distinct(StringComparer.Ordinal).Count() == Capabilities!.Count, "a capability is listed twice");
        Require(Origin is "upstream" or "minnex", $"origin '{Origin}' is not known");
        Require(Origin != "minnex" || DerivedFrom is not null, "a pack that Minnex made needs derivedFrom");
        if (DerivedFrom is not null)
        {
            Require(IsUri(DerivedFrom.Url) && !string.IsNullOrEmpty(DerivedFrom.Revision) && !string.IsNullOrEmpty(DerivedFrom.License) && !string.IsNullOrEmpty(DerivedFrom.Notice), "derivedFrom needs url, revision, license and notice");
        }

        Require(Source is not null && !string.IsNullOrEmpty(Source.Publisher) && IsUri(Source.Homepage) && !string.IsNullOrEmpty(Source.Revision), "source needs publisher, homepage and revision");
        Require(License is not null, "license is missing");
        Require(!string.IsNullOrEmpty(License!.Spdx) && IsUri(License.Url), "license needs spdx and url");
        Require(License.Commercial is "allowed" or "restricted" or "unknown", $"license.commercial '{License.Commercial}' is not known");
        Require(License.Limits is not null && License.Limits.All(limit => !string.IsNullOrEmpty(limit)), "license.limits has an empty entry");
        Require(License.Acceptance is "required" or "none", $"license.acceptance '{License.Acceptance}' is not known");
        Require(License.Acceptance != "required" || !string.IsNullOrEmpty(License.File), "a license that needs acceptance names its file");
        Require(Hardware?.Providers is null || Hardware.Providers.All(provider => provider is "webgpu" or "coreml" or "cpu"), "hardware.providers has an unknown provider");
        Require(Hardware is null || (Hardware.MemoryBytes is null or >= 0 && Hardware.GpuMemoryBytes is null or >= 0), "hardware memory is negative");
        Require(Files is not null && Files.Count > 0, "files is empty");
        foreach (var file in Files!)
        {
            Require(file is not null, "files has a null entry");
            Require(IsRelativePath(file!.Path), $"file path '{file.Path}' is not a relative path with / separators");
            // A recipe says how the device makes the file, so its hash is known only then.
            Require(file.Bytes >= 0 && (Recipe is not null && string.IsNullOrEmpty(file.Sha256) || file.Sha256 is not null && Sha256Pattern.IsMatch(file.Sha256)), $"{file.Path} needs bytes and a lowercase hex sha256");
            Require(IsHttps(file.Url), $"{file.Path} needs an https url");
            Require(file.Role is null || file.Role.Length > 0, $"{file.Path} has an empty role");
            if (file.Parts is not null)
            {
                Require(file.Parts.Count >= 2, $"{file.Path} has fewer than two parts");
                Require(file.Parts.All(part => part is not null && IsHttps(part.Url) && part.Bytes >= 1 && part.Sha256 is not null && Sha256Pattern.IsMatch(part.Sha256)), $"{file.Path} has a part without an https url, bytes or sha256");
                Require(file.Parts.Sum(part => part.Bytes) == file.Bytes, $"the parts of {file.Path} do not add up to its bytes");
            }

            Require(IsPinned(file.Url) && (file.Parts is null || file.Parts.All(part => IsPinned(part.Url))), $"{file.Path} has a Hugging Face url that names a branch, not a commit");
        }

        Require(Files.Select(file => file.Path).Distinct(StringComparer.Ordinal).Count() == Files.Count, "a file path is listed twice");
        if (Recipe is not null)
        {
            Require(Files.Count == 1, "a recipe makes one file");
            Require(IsHttps(Recipe.From.Replace(PackRecipe.DatePlaceholder, "20260101", StringComparison.Ordinal)), "recipe.from needs an https url");
            Require(Recipe.Bbox is null || Recipe.Bbox.Count == 4 && Recipe.MaxZoom is >= 0 and <= 20, "a recipe with a bbox has four numbers and a maxZoom");
        }

        Require(License.File is null || Files.Any(file => file.Path == License.File), $"license.file '{License.File}' is not in files");
    }

    private static bool IsUri(string? value) => Uri.TryCreate(value, UriKind.Absolute, out _);

    private static bool IsHttps(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>
    /// False for a Hugging Face url whose resolve path names a branch: every url is pinned, and a Hugging Face url
    /// names a commit, <c>https://huggingface.co/&lt;owner&gt;/&lt;repo&gt;/resolve/&lt;40 hex&gt;/&lt;path&gt;</c>. The url
    /// must be an absolute https url (<see cref="IsHttps"/>); hf.co is the short host of Hugging Face.
    /// </summary>
    private static bool IsPinned(string url)
    {
        var uri = new Uri(url);
        if (!uri.Host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase) && !uri.Host.Equals("hf.co", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var resolve = Array.IndexOf(segments, "resolve");
        return resolve >= 0 && resolve + 1 < segments.Length && segments[resolve + 1].Length == 40 && Sha1Pattern.IsMatch(segments[resolve + 1]);
    }

    /// <summary>
    /// True for a path that stays inside the version folder on every OS: segments separated by '/', none of them
    /// empty, '.' or '..', and no segment that Windows reads as something else: no ':' (a drive letter or an alternate
    /// data stream), no character that a Windows file name cannot hold, no trailing dot or space, and no reserved
    /// device name.
    /// </summary>
    private static bool IsRelativePath(string? path) =>
        !string.IsNullOrEmpty(path)
        && path[0] != '/'
        && path.Split('/').All(IsSafeSegment);

    private static readonly char[] UnsafeNameChars = ['\\', ':', '*', '?', '"', '<', '>', '|'];

    private static readonly Regex ReservedNamePattern =
        new(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static bool IsSafeSegment(string segment)
    {
        if (segment is "" or "." or "..")
        {
            return false;
        }

        if (segment.IndexOfAny(UnsafeNameChars) >= 0 || segment.Any(char.IsControl) || segment[^1] is '.' or ' ')
        {
            return false;
        }

        return !ReservedNamePattern.IsMatch(segment.Split('.')[0].TrimEnd(' '));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"The pack manifest breaks {FormatName}: {message}."));
        }
    }
}

/// <summary>
/// How this computer makes the file of a pack from what a publisher offers now, for data that the publisher replaces, so
/// that no fixed file can be pinned. The store records an ordinary manifest of what was made.
/// </summary>
/// <param name="From">The url. <see cref="DatePlaceholder"/> stands for the date of a dated build: the newest there is.</param>
/// <param name="Bbox">West, south, east, north: the part of a PMTiles build to keep. Without it, the file is taken whole.</param>
/// <param name="MaxZoom">The highest zoom level to keep.</param>
public sealed record PackRecipe([property: JsonRequired] string From, IReadOnlyList<double>? Bbox = null, int? MaxZoom = null)
{
    public const string DatePlaceholder = "{date}";
}

public sealed record PackDerivedFrom(
    [property: JsonRequired] string Url,
    [property: JsonRequired] string Revision,
    [property: JsonRequired] string License,
    [property: JsonRequired] string Notice,
    IReadOnlyList<PackTrainingData>? TrainingData = null);

/// <summary>A data set that the original model of a Minnex-made pack was trained on.</summary>
public sealed record PackTrainingData([property: JsonRequired] string Name, [property: JsonRequired] string? License, string? Url = null);

public sealed record PackSource(
    [property: JsonRequired] string Publisher,
    [property: JsonRequired] string Homepage,
    [property: JsonRequired] string Revision);

/// <param name="Attribution">The credit line that About shows, or null when no credit is necessary.</param>
public sealed record PackLicense(
    [property: JsonRequired] string Spdx,
    [property: JsonRequired] string Url,
    string? File,
    [property: JsonRequired] string Commercial,
    [property: JsonRequired] IReadOnlyList<string> Limits,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Attribution,
    [property: JsonRequired] string Acceptance);

public sealed record PackHardware(long? MemoryBytes, long? GpuMemoryBytes, IReadOnlyList<string>? Providers);

/// <param name="Path">The path in the pack's folder, with / separators.</param>
/// <param name="Role">What the file is to the engine, for example <c>tokenizer</c>.</param>
public sealed record PackFile(
    [property: JsonRequired] string Path,
    [property: JsonRequired] long Bytes,
    string Sha256,
    [property: JsonRequired] string Url,
    string? Role = null,
    IReadOnlyList<PackFilePart>? Parts = null);

public sealed record PackFilePart(
    [property: JsonRequired] string Url,
    [property: JsonRequired] long Bytes,
    [property: JsonRequired] string Sha256);
