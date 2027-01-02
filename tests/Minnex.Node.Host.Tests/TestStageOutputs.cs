using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Deterministic valid stage output generators and zero-trust policy builders for host tests,
/// ensuring all synthetic stubs satisfy strict Finding 10 (<c>LibraryAnalyzeContract.ValidateResponse</c>) checks.
/// </summary>
internal static class TestStageOutputs
{
    public static JsonArray UnitVector(int dimensions, int seed = 0)
    {
        var arr = new JsonArray();
        var active = ((seed % dimensions) + dimensions) % dimensions;
        for (var i = 0; i < dimensions; i++)
            arr.Add(i == active ? 1.0f : 0.0f);
        return arr;
    }

    public static JsonObject BuildStageOutput(
        string stage,
        int seed = 0,
        int? width = null,
        int? height = null,
        string? pixelSha256 = null)
    {
        JsonObject obj = stage switch
        {
            "visual" => new JsonObject
            {
                ["embedding"] = UnitVector(768, seed),
                ["tags"] = new JsonArray(),
            },
            "sensitivity" => new JsonObject
            {
                ["score"] = 0.05,
                ["label"] = "safe",
            },
            "copy" => new JsonObject
            {
                ["descriptor"] = UnitVector(512, seed),
                ["dims"] = 512,
            },
            "faces" => new JsonObject
            {
                ["faces"] = new JsonArray(),
            },
            "pets" => new JsonObject
            {
                ["animals"] = new JsonArray(),
                ["persons"] = new JsonArray(),
            },
            "ocr" => new JsonObject
            {
                ["text"] = "",
                ["lines"] = new JsonArray(),
            },
            "food" => new JsonObject
            {
                ["score"] = 0.02,
                ["dishes"] = new JsonArray(),
            },
            _ => new JsonObject(),
        };

        if (width is { } w) obj["width"] = w;
        if (height is { } h) obj["height"] = h;
        if (pixelSha256 is not null) obj["pixelSha256"] = pixelSha256;
        return obj;
    }

    public static JsonObject BuildOutputsForStages(IReadOnlyList<string> stages, int seed = 0)
    {
        var outputs = new JsonObject();
        foreach (var stage in stages)
            outputs[stage] = BuildStageOutput(stage, seed);
        return outputs;
    }

    public static SecurityPolicy PolicyWith(
        string? bindAddress = "127.0.0.1",
        bool acceptCompute = false,
        bool sendCompute = false,
        bool allowRemoteAdmin = false,
        bool tailscaleEnabled = false,
        bool tailscaleOnly = false,
        string? tlsCertPath = null,
        string? tlsKeyPath = null,
        string[]? sharedApps = null,
        bool allowEdits = false)
    {
        var shares = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal);
        if (sharedApps is not null)
        {
            foreach (var app in sharedApps)
                shares[app] = new ShareAppEntry(Enabled: true, App: app, LibraryId: null, AllowEdits: allowEdits, ShareGeneration: 1);
        }

        var basePolicy = SecurityPolicy.CreateDefault();
        return basePolicy with
        {
            Capabilities = basePolicy.Capabilities with
            {
                SendCompute = basePolicy.Capabilities.SendCompute with { Enabled = sendCompute },
                AcceptCompute = acceptCompute
                    ? new AcceptComputeCapability(true, ScopeAllowList.Of(["photos"]), ScopeAllowList.Of([DataCategories.MediaVision]))
                    : basePolicy.Capabilities.AcceptCompute,
                AllowRemoteAdmin = new AllowRemoteAdminCapability(allowRemoteAdmin),
                ShareApps = shares,
            },
            Transport = basePolicy.Transport with
            {
                BindAddress = bindAddress,
                TailscaleEnabled = tailscaleEnabled,
                TailscaleOnly = tailscaleOnly,
                TlsCertPath = tlsCertPath,
                TlsKeyPath = tlsKeyPath,
            },
        };
    }

    public static ApprovedGrantTemplate PhotosComputeGrant() =>
        ApprovedGrantTemplate.ComputeSubmit(
            ScopeAllowList.Of(["photos"]),
            ScopeAllowList.Of([DataCategories.MediaVision]));
}
