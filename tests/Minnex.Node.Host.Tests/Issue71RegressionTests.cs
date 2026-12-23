using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Dashboard;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Tests;

public class Issue71RegressionTests
{
    static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void Peer_tls_handlers_use_os_default_protocols_instead_of_forcing_tls13()
    {
        var root = RepoRoot();
        var poolEndpoints = File.ReadAllText(Path.Combine(root, "src", "Minnex.Node.Host", "Pool", "PoolEndpoints.cs"));
        var computePool = File.ReadAllText(Path.Combine(root, "src", "Minnex.Node.Host", "Pool", "ComputePool.cs"));

        Assert.Contains("EnabledSslProtocols = SslProtocols.None", poolEndpoints);
        Assert.DoesNotContain("EnabledSslProtocols = SslProtocols.Tls13", poolEndpoints);
        Assert.Contains("EnabledSslProtocols = SslProtocols.None", computePool);
        Assert.DoesNotContain("EnabledSslProtocols = SslProtocols.Tls13", computePool);
    }

    [Fact]
    public void Dashboard_pairing_card_mentions_other_node_and_browser_devices()
    {
        var html = DashboardAssets.IndexHtml;
        Assert.Contains("another computer's Minnex Node (for shared AI compute)", html);
        Assert.Contains("phone/browser device", html);
    }

    [Theory]
    [InlineData("caloriek.json", "caloriek-1.0.0-minnex.1/caloriek.onnx", 376080700L, "fe129aebe99cee68207c794af3b9039f6c7b18dc79066f1158d5f2f6d00c384b")]
    [InlineData("copynce-vits-224.json", "copynce-vits-224-1.0.0-minnex.1/copynce-vits-224.onnx", 87595392L, "4e992b35d3c1c673c4d10d17b5cd347329a47afa17acbe4dd98de4d7c117ad06")]
    [InlineData("minnex-face-age-head-v2.json", "minnex-face-age-head-v2-2.0.0-minnex.1/age-head-v2.onnx", 2856734L, "d48f515d204f73bfae7873a83273d9e8bb035c73f451040d8463d04a99cc2b7b")]
    [InlineData("minnex-face-age-vision-v2.json", "minnex-face-age-vision-v2-2.0.0-minnex.1/age-vision-v2-fp16.onnx", 175654842L, "e8d0edf9f87e411a97b2f583173c7b011f085d461048a5da93afe43e40c08920")]
    public void Model_pack_manifests_point_to_public_minnexapp_repo_with_unchanged_pins(
        string fileName, string expectedAssetPath, long expectedBytes, string expectedSha256)
    {
        var root = RepoRoot();
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "src", "Minnex.Node.Runtime", "Packs", fileName)))!;
        Assert.Equal("https://github.com/minnexapp/model-packs", json["source"]?["homepage"]?.GetValue<string>());
        var file = json["files"]?[0]!;
        Assert.Equal($"https://github.com/minnexapp/model-packs/releases/download/{expectedAssetPath}", file["url"]?.GetValue<string>());
        Assert.Equal(expectedBytes, file["bytes"]?.GetValue<long>());
        Assert.Equal(expectedSha256, file["sha256"]?.GetValue<string>());
    }

    [Fact]
    public void Face_age_head_reports_cpu_device_in_native_engine()
    {
        using var engine = new OnnxEngine(null!);
        Assert.Equal("cpu", engine.DeviceFor(ModelCatalog.FaceAgeHeadId));
    }
}
