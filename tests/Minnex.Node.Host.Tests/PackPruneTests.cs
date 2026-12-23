using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Dashboard;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Tray;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Tests;

public sealed class PackPruneTests
{
    sealed class NoTailscaleProvider : ITailscaleCertProvider
    {
        public static readonly NoTailscaleProvider Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    static PackManifest MakeManifest(string id, string version, string payload, params string[] capabilities)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new PackManifest(
            Format: PackManifest.FormatName,
            Id: id,
            Version: version,
            Title: $"{id} {version}",
            Kind: "model",
            Engine: "onnx",
            Capabilities: capabilities,
            Origin: "upstream",
            DerivedFrom: null,
            Source: new PackSource("Minnex Test", $"https://packs.example/{id}", version),
            License: new PackLicense("MIT", $"https://packs.example/{id}/license", null, "allowed", [], null, "none"),
            Hardware: null,
            Files: [new PackFile("model.bin", bytes.LongLength, sha, $"https://packs.example/{id}/{version}/model.bin")]);
    }

    static void InstallOnDisk(string root, PackManifest manifest, string payload, bool setActive)
    {
        var folder = Path.Combine(root, manifest.Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "model.bin"), payload);
        File.WriteAllText(Path.Combine(folder, PackStore.ManifestFileName), manifest.Write() + "\n");

        if (setActive)
        {
            var indexPath = Path.Combine(root, PackStore.IndexFileName);
            JsonObject index;
            if (File.Exists(indexPath))
            {
                index = JsonNode.Parse(File.ReadAllText(indexPath))!.AsObject();
            }
            else
            {
                index = new JsonObject { ["format"] = PackStore.IndexFormat, ["packs"] = new JsonObject() };
            }
            index["packs"]!.AsObject()[manifest.Id] = new JsonObject
            {
                ["version"] = manifest.Version,
                ["digest"] = manifest.Digest,
                ["folder"] = manifest.Folder,
                ["activatedAt"] = "2026-01-01T00:00:00Z",
            };
            File.WriteAllText(indexPath, index.ToJsonString(NodeJson.Indented) + "\n");
        }
    }

    static (string Root, string Data, string PacksDir, Func<string, string?> Env) MakeTempEnv()
    {
        var root = Directory.CreateTempSubdirectory("mxn-prune-").FullName;
        var data = Path.Combine(root, "data");
        var packsDir = Path.Combine(root, "packs");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(packsDir);
        string? Env(string name) => name switch
        {
            "MINNEX_HOME" => Path.Combine(root, "home"),
            "MINNEX_NODE_HOME" => data,
            "MINNEX_PACKS_DIR" => packsDir,
            "MINNEX_LOCAL_ROOT" => Path.Combine(root, "local"),
            "MINNEX_DISABLE_TRAY" => "1",
            _ => null,
        };
        return (root, data, packsDir, Env);
    }

    [Fact]
    public void PlanPrune_detects_superseded_versions_and_unused_packs_while_protecting_active_and_shared()
    {
        var (root, data, packsDir, env) = MakeTempEnv();
        try
        {
            var auraOld = MakeManifest("auraface-glintr100", "1.0.0", new string('a', 1024), "faces");
            var auraNew = MakeManifest("auraface-glintr100", "2.0.0", new string('b', 2048), "faces");
            var siglip = MakeManifest("siglip2-base-patch16-224", "1.0.0", new string('c', 512), "embed.image");
            var whisper = MakeManifest("whisper-large-v3-turbo", "1.0.0", new string('d', 4096), "stt");

            InstallOnDisk(packsDir, auraOld, new string('a', 1024), setActive: false);
            InstallOnDisk(packsDir, auraNew, new string('b', 2048), setActive: true);
            InstallOnDisk(packsDir, siglip, new string('c', 512), setActive: true);
            InstallOnDisk(packsDir, whisper, new string('d', 4096), setActive: true);

            // Photos is installed; Studio/Conversations/Study are NOT installed.
            var usage = new PackUsageContext(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "photos" },
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["auraface-glintr100"] = new(StringComparer.OrdinalIgnoreCase) { "photos" },
                });

            var store = new PackStore(data, [auraNew, siglip, whisper], new HttpClient(), env: env, markPacksFolder: _ => { });
            var plan = store.PlanPrune(usage);

            var superseded = Assert.Single(plan.SupersededVersions);
            Assert.Equal("auraface-glintr100", superseded.Id);
            Assert.Equal("1.0.0", superseded.Version);
            Assert.Equal("superseded", superseded.Reason);
            Assert.True(superseded.Bytes >= 1024);

            var unused = Assert.Single(plan.UnusedPacks);
            Assert.Equal("whisper-large-v3-turbo", unused.Id);
            Assert.Equal("1.0.0", unused.Version);
            Assert.Equal("unused", unused.Reason);
            Assert.True(unused.Bytes >= 4096);

            Assert.Equal(superseded.Bytes + unused.Bytes, plan.ReclaimableBytes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PlanPrune_never_flags_pack_explicitly_referenced_by_registered_app()
    {
        var (root, data, packsDir, env) = MakeTempEnv();
        try
        {
            var whisper = MakeManifest("whisper-large-v3-turbo", "1.0.0", new string('d', 2048), "stt");
            InstallOnDisk(packsDir, whisper, new string('d', 2048), setActive: true);

            var usage = new PackUsageContext(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "photos", "studio" },
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["whisper-large-v3-turbo"] = new(StringComparer.OrdinalIgnoreCase) { "studio" },
                });

            var store = new PackStore(data, [whisper], new HttpClient(), env: env, markPacksFolder: _ => { });
            var plan = store.PlanPrune(usage);

            Assert.Empty(plan.SupersededVersions);
            Assert.Empty(plan.UnusedPacks);
            Assert.Equal(0, plan.ReclaimableBytes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Prune_dry_run_keeps_files_and_real_prune_removes_selected_and_updates_index()
    {
        var (root, data, packsDir, env) = MakeTempEnv();
        try
        {
            var auraOld = MakeManifest("auraface-glintr100", "1.0.0", new string('a', 1024), "faces");
            var auraNew = MakeManifest("auraface-glintr100", "2.0.0", new string('b', 1024), "faces");
            var whisper = MakeManifest("whisper-large-v3-turbo", "1.0.0", new string('d', 2048), "stt");

            InstallOnDisk(packsDir, auraOld, new string('a', 1024), setActive: false);
            InstallOnDisk(packsDir, auraNew, new string('b', 1024), setActive: true);
            InstallOnDisk(packsDir, whisper, new string('d', 2048), setActive: true);

            var usage = new PackUsageContext(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "photos" },
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["auraface-glintr100"] = new(StringComparer.OrdinalIgnoreCase) { "photos" },
                });

            var store = new PackStore(data, [auraNew, whisper], new HttpClient(), env: env, markPacksFolder: _ => { });

            var dryRun = store.Prune(includeUnusedPacks: true, dryRun: true, usage: usage);
            Assert.True(dryRun.DryRun);
            Assert.Empty(dryRun.Removed);
            Assert.True(Directory.Exists(Path.Combine(packsDir, auraOld.Folder)));
            Assert.True(Directory.Exists(Path.Combine(packsDir, whisper.Folder)));

            // Prune superseded only (default).
            var firstPrune = store.Prune(includeUnusedPacks: false, dryRun: false, usage: usage);
            Assert.False(firstPrune.DryRun);
            Assert.Single(firstPrune.Removed);
            Assert.False(Directory.Exists(Path.Combine(packsDir, auraOld.Folder)));
            Assert.True(Directory.Exists(Path.Combine(packsDir, auraNew.Folder)));
            Assert.True(Directory.Exists(Path.Combine(packsDir, whisper.Folder)));

            // Now prune including unused packs.
            var secondPrune = store.Prune(includeUnusedPacks: true, dryRun: false, usage: usage);
            Assert.Single(secondPrune.Removed);
            Assert.Equal("whisper-large-v3-turbo", secondPrune.Removed[0].Id);
            Assert.False(Directory.Exists(Path.Combine(packsDir, whisper.Folder)));
            Assert.True(Directory.Exists(Path.Combine(packsDir, auraNew.Folder)));

            var index = PackStore.ReadIndex(packsDir);
            Assert.True(index.ContainsKey("auraface-glintr100"));
            Assert.False(index.ContainsKey("whisper-large-v3-turbo"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Http_prune_endpoints_and_dashboard_snapshot_expose_plan_and_prune()
    {
        var root = Directory.CreateTempSubdirectory("mxn-prune-api-").FullName;
        try
        {
            var paths = new NodePaths(
                Path.Combine(root, "data"),
                Path.Combine(root, "cache"),
                Path.Combine(root, "logs"),
                Path.Combine(root, "state"),
                Path.Combine(root, "apps"));
            var packsDir = Path.Combine(root, "packs");
            var autostartDir = Path.Combine(root, "autostart");
            paths.EnsureCreated();
            Directory.CreateDirectory(packsDir);
            Directory.CreateDirectory(autostartDir);

            string? Env(string name) => name switch
            {
                "MINNEX_HOME" => Path.Combine(root, "home"),
                "MINNEX_NODE_HOME" => paths.Data,
                "MINNEX_APPS_DIR" => paths.Apps,
                "MINNEX_PACKS_DIR" => packsDir,
                "MINNEX_LOCAL_ROOT" => Path.Combine(root, "local"),
                "MINNEX_AUTOSTART_DIR" => autostartDir,
                "MINNEX_DISABLE_TRAY" => "1",
                "MINNEX_MODEL_DEVICE" => "cpu",
                _ => null,
            };

            var auraOld = MakeManifest("auraface-glintr100", "1.0.0", new string('a', 1024), "faces");
            var auraNew = MakeManifest("auraface-glintr100", "2.0.0", new string('b', 1024), "faces");
            InstallOnDisk(packsDir, auraOld, new string('a', 1024), setActive: false);
            InstallOnDisk(packsDir, auraNew, new string('b', 1024), setActive: true);

            var settings = NodeSettings.Load(paths.Data);
            var transport = new LoopbackTokenTransport(paths.State);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                paths,
                transport,
                settings,
                devices: () => TestNode.Devices,
                packs: idle => new PackStore(paths.Data, [auraNew], new HttpClient(), env: Env, idle: idle, markPacksFolder: _ => { }),
                credentials: new MemoryCredentialStore(),
                mdnsPacketSink: _ => { },
                tailscale: NoTailscaleProvider.Instance,
                autostartEnvironment: new AutostartEnvironment("windows", autostartDir, Path.Combine(root, "minnex-node.exe")));
            await host.StartAsync();

            try
            {
                var dashboard = host.Services.GetRequiredService<DashboardService>();
                var opened = await dashboard.OpenSessionAsync();
                using var uiHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
                {
                    BaseAddress = new Uri(opened.BaseUrl),
                };
                using var auth = await uiHttp.GetAsync(opened.Url);
                Assert.Equal(HttpStatusCode.SeeOther, auth.StatusCode);
                var cookie = Assert.Single(auth.Headers.GetValues("Set-Cookie")).Split(';', 2)[0];
                uiHttp.DefaultRequestHeaders.Add("Cookie", cookie);
                uiHttp.DefaultRequestHeaders.Add("Origin", opened.BaseUrl);

                // GET /v1/packs/prune returns dry-run plan.
                var planJson = await uiHttp.GetFromJsonAsync<JsonObject>("/v1/packs/prune");
                Assert.NotNull(planJson);
                Assert.Single(planJson!["supersededVersions"]!.AsArray());
                Assert.True(planJson["reclaimableBytes"]!.GetValue<long>() >= 1024);

                // Dashboard snapshot includes prunePlan.
                var snapshot = await uiHttp.GetFromJsonAsync<JsonObject>("/v1/dashboard");
                Assert.NotNull(snapshot?["prunePlan"]);
                Assert.True(snapshot!["prunePlan"]!["reclaimableBytes"]!.GetValue<long>() >= 1024);

                // POST /v1/packs/prune with dryRun: true keeps folder.
                var dryResp = await uiHttp.PostAsJsonAsync("/v1/packs/prune", new { dryRun = true, includeUnusedPacks = false });
                Assert.Equal(HttpStatusCode.OK, dryResp.StatusCode);
                var dryBody = await dryResp.Content.ReadFromJsonAsync<JsonObject>();
                Assert.True(dryBody!["dryRun"]!.GetValue<bool>());
                Assert.Empty(dryBody["removed"]!.AsArray());
                Assert.True(Directory.Exists(Path.Combine(packsDir, auraOld.Folder)));

                // POST /v1/packs/prune with dryRun: false deletes superseded version.
                var realResp = await uiHttp.PostAsJsonAsync("/v1/packs/prune", new { dryRun = false, includeUnusedPacks = false });
                Assert.Equal(HttpStatusCode.OK, realResp.StatusCode);
                var realBody = await realResp.Content.ReadFromJsonAsync<JsonObject>();
                Assert.False(realBody!["dryRun"]!.GetValue<bool>());
                Assert.Single(realBody["removed"]!.AsArray());
                Assert.False(Directory.Exists(Path.Combine(packsDir, auraOld.Folder)));
                Assert.True(Directory.Exists(Path.Combine(packsDir, auraNew.Folder)));
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Cli_packs_prune_supports_dry_run_and_real_removal()
    {
        var (root, data, packsDir, _) = MakeTempEnv();
        var prevPacks = Environment.GetEnvironmentVariable("MINNEX_PACKS_DIR");
        var prevHome = Environment.GetEnvironmentVariable("MINNEX_HOME");
        Environment.SetEnvironmentVariable("MINNEX_PACKS_DIR", packsDir);
        Environment.SetEnvironmentVariable("MINNEX_HOME", Path.Combine(root, "home"));
        try
        {
            var auraOld = MakeManifest("auraface-glintr100", "1.0.0", new string('a', 1024), "faces");
            var auraNew = MakeManifest("auraface-glintr100", "2.0.0", new string('b', 1024), "faces");
            InstallOnDisk(packsDir, auraOld, new string('a', 1024), setActive: false);
            InstallOnDisk(packsDir, auraNew, new string('b', 1024), setActive: true);

            var dryOut = new StringWriter();
            var dryErr = new StringWriter();
            var dryCode = await PacksCommand.Run(["prune", "--dry-run", "--data", data], dryOut, dryErr, TextReader.Null, interactive: false);
            Assert.Equal(0, dryCode);
            Assert.Contains("auraface-glintr100", dryOut.ToString(), StringComparison.Ordinal);
            Assert.Contains("Dry run: would reclaim", dryOut.ToString(), StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(packsDir, auraOld.Folder)));

            var runOut = new StringWriter();
            var runErr = new StringWriter();
            var runCode = await PacksCommand.Run(["prune", "--data", data], runOut, runErr, TextReader.Null, interactive: false);
            Assert.Equal(0, runCode);
            Assert.Contains("Reclaimed", runOut.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(packsDir, auraOld.Folder)));
            Assert.True(Directory.Exists(Path.Combine(packsDir, auraNew.Folder)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MINNEX_PACKS_DIR", prevPacks);
            Environment.SetEnvironmentVariable("MINNEX_HOME", prevHome);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Dashboard_view_model_formats_prune_summary_and_assets_stay_csp_clean()
    {
        Assert.Null(DashboardViewModels.FormatPruneSummary(null));
        Assert.Null(DashboardViewModels.FormatPruneSummary(new PrunePlan([], [], 0, 0, 0)));

        var one = new PrunePlan([new PruneEntry("auraface-glintr100", "1.0.0", "auraface-glintr100/1.0.0-abc", 1024 * 1024, "superseded")], [], 1024 * 1024, 1024 * 1024, 0);
        Assert.Equal("Reclaim 1 MB from 1 old or unused model version", DashboardViewModels.FormatPruneSummary(one));

        var two = new PrunePlan(
            [new PruneEntry("auraface-glintr100", "1.0.0", "auraface-glintr100/1.0.0-abc", 600 * 1024 * 1024, "superseded")],
            [new PruneEntry("whisper-large-v3-turbo", "1.0.0", "whisper-large-v3-turbo/1.0.0-def", 600 * 1024 * 1024, "unused")],
            1200L * 1024 * 1024,
            600L * 1024 * 1024,
            600L * 1024 * 1024);
        var summary = DashboardViewModels.FormatPruneSummary(two);
        Assert.NotNull(summary);
        Assert.Contains("from 2 old or unused model versions", summary!, StringComparison.Ordinal);

        Assert.Contains("prune-banner", DashboardAssets.IndexHtml, StringComparison.Ordinal);
        Assert.Contains("prune-modal", DashboardAssets.IndexHtml, StringComparison.Ordinal);
        Assert.Contains("Clean up", DashboardAssets.IndexHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("style=", DashboardAssets.IndexHtml, StringComparison.OrdinalIgnoreCase);
    }
}
