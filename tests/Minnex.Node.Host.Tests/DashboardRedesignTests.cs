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

public sealed class DashboardRedesignTests
{
    sealed class NoTailscaleProvider : ITailscaleCertProvider
    {
        public static readonly NoTailscaleProvider Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    static PackView MakePackView(string id, string title, string kind, params string[] capabilities)
    {
        var content = Encoding.UTF8.GetBytes($"weights-{id}");
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var manifest = new PackManifest(
            Format: PackManifest.FormatName,
            Id: id,
            Version: "1.0.0",
            Title: title,
            Kind: kind,
            Engine: kind == "model" ? "onnx" : "files",
            Capabilities: capabilities,
            Origin: "upstream",
            DerivedFrom: null,
            Source: new PackSource("Minnex Test", $"https://packs.example/{id}", "1.0.0"),
            License: new PackLicense("MIT", $"https://packs.example/{id}/license", null, "yes", [], null, "none"),
            Hardware: null,
            Files: [new PackFile("model.bin", content.LongLength, sha, $"https://packs.example/{id}/model.bin")]);

        return new PackView(
            id,
            title,
            kind,
            "not-installed",
            null,
            [new PackVersion("1.0.0", sha, content.LongLength, false)],
            manifest.License,
            new PackAcceptance(false, null),
            null,
            null,
            [])
        { Manifest = manifest };
    }

    [Fact]
    public void DashboardAssets_use_shared_Minnex_suite_theme_rail_and_strict_CSP_constraints()
    {
        var html = DashboardAssets.IndexHtml;
        var css = DashboardAssets.StylesCss;
        var js = DashboardAssets.ScriptJs;

        // Shared Minnex suite theme tokens & typography
        Assert.Contains("--bg: #faf8f3", css, StringComparison.Ordinal);
        Assert.Contains("--bg-2: #f4f1e9", css, StringComparison.Ordinal);
        Assert.Contains("--card: #fffdf8", css, StringComparison.Ordinal);
        Assert.Contains("--ink: #2a2118", css, StringComparison.Ordinal);
        Assert.Contains("--ink-2: #6b5e4c", css, StringComparison.Ordinal);
        Assert.Contains("--ink-3: #9a8d78", css, StringComparison.Ordinal);
        Assert.Contains("--line: rgba(42, 33, 24, 0.11)", css, StringComparison.Ordinal);
        Assert.Contains("--accent: #a9761b", css, StringComparison.Ordinal);
        Assert.Contains("--ok: #2e7d52", css, StringComparison.Ordinal);
        Assert.Contains("'Literata', Georgia, serif", css, StringComparison.Ordinal);
        Assert.Contains("'Inter', system-ui, sans-serif", css, StringComparison.Ordinal);
        Assert.Contains("border-radius: 999px", css, StringComparison.Ordinal);
        Assert.Contains("--radius: 12px", css, StringComparison.Ordinal);

        // Left vertical-stem navigation rail
        Assert.Contains("suite-rail", html, StringComparison.Ordinal);
        Assert.Contains("rail-item::before", css, StringComparison.Ordinal);
        Assert.Contains("Overview", html, StringComparison.Ordinal);
        Assert.Contains("Models &amp; Packs", html, StringComparison.Ordinal);
        Assert.Contains("Computers", html, StringComparison.Ordinal);
        Assert.Contains("Network &amp; Pairing", html, StringComparison.Ordinal);
        Assert.Contains("Engines", html, StringComparison.Ordinal);
        Assert.Contains("rail-footer", html, StringComparison.Ordinal);

        // Overview 3-column hardware readout + connected apps + Add computer
        Assert.Contains("Processor", html, StringComparison.Ordinal);
        Assert.Contains("Graphics", html, StringComparison.Ordinal);
        Assert.Contains("Memory", html, StringComparison.Ordinal);
        Assert.Contains("connected-apps-list", html, StringComparison.Ordinal);
        Assert.Contains("Add computer", html, StringComparison.Ordinal);

        // Models & Packs two-axis filters + quiet collapsed other-apps shelf
        Assert.Contains("pack-app-tabs", html, StringComparison.Ordinal);
        Assert.Contains("pack-category-pills", html, StringComparison.Ordinal);
        Assert.Contains("pack-status-select", html, StringComparison.Ordinal);
        Assert.Contains("pack-search-input", html, StringComparison.Ordinal);
        Assert.Contains("other-apps-shelf", html, StringComparison.Ordinal);
        Assert.Contains("Other Minnex apps (not installed on this computer)", html, StringComparison.Ordinal);
        Assert.Contains("Show optional packs", html, StringComparison.Ordinal);

        // LAN-first pairing and strictly contained QR box
        Assert.Contains("Home network (LAN)", js, StringComparison.Ordinal);
        Assert.Contains("Tailscale", js, StringComparison.Ordinal);
        Assert.Contains("overflow: hidden", css, StringComparison.Ordinal);
        Assert.Contains("max-width: 168px", css, StringComparison.Ordinal);

        // Strict CSP invariants: no inline style=, no external links
        Assert.DoesNotContain("style=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=\"http", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"http", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Dashboard_cpu_only_hardware_note_renders_calmly_and_hides_when_gpu_is_present()
    {
        const string expectedCopy =
            "Running on CPU. All local models work here; connecting another computer with a GPU speeds up large imports and AI indexing (faces, visual search, and text).";

        Assert.Equal(expectedCopy, DashboardViewModels.CpuOnlyHardwareNote);
        Assert.Equal(expectedCopy, DashboardViewModels.GetHardwareNote(null));
        Assert.Equal(expectedCopy, DashboardViewModels.GetHardwareNote(""));
        Assert.Equal(expectedCopy, DashboardViewModels.GetHardwareNote("   "));
        Assert.Equal(expectedCopy, DashboardViewModels.GetHardwareNote("Unknown GPU"));
        Assert.Equal(expectedCopy, DashboardViewModels.GetHardwareNote("unknown"));
        Assert.Equal(expectedCopy, DashboardViewModels.GetHardwareNote("GPU"));
        Assert.Null(DashboardViewModels.GetHardwareNote("NVIDIA GeForce RTX 4090"));
        Assert.Null(DashboardViewModels.GetHardwareNote("Apple M3 Pro"));

        var html = DashboardAssets.IndexHtml;
        var css = DashboardAssets.StylesCss;
        var js = DashboardAssets.ScriptJs;

        Assert.Contains($"<p id=\"hw-cpu-note\" class=\"hw-cpu-note\" hidden>{expectedCopy}</p>", html, StringComparison.Ordinal);
        Assert.Contains(".hw-cpu-note", css, StringComparison.Ordinal);
        Assert.Contains("color: var(--ink-3)", css, StringComparison.Ordinal);
        Assert.Contains("$(\"hw-cpu-note\")", js, StringComparison.Ordinal);
        Assert.Contains("cpuNote.hidden = hasGpu;", js, StringComparison.Ordinal);

        Assert.DoesNotContain("style=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("style=", js, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DashboardViewModels_classifies_packs_by_category_and_separates_non_installed_apps()
    {
        var packs = new[]
        {
            MakePackView("siglip2-base-patch16-224", "SigLIP 2", "model", "embed.image", "embed.text"),
            MakePackView("auraface-glintr100", "AuraFace", "model", "faces"),
            MakePackView("minnex-face-age-head-v2", "Face Age Head v2", "model", "face.age", "face.age.pediatric"),
            MakePackView("minnex-face-age-vision-v2", "Face Age Vision v2", "model", "face.age", "face.age.pediatric"),
            MakePackView("map-nordics-z15", "Nordic map", "map", "map.tiles"),
            MakePackView("whisper-large-v3-turbo", "Whisper Turbo", "model", "stt"),
            MakePackView("pp-ocrv6-medium-rec", "PP-OCR", "model", "ocr"),
            MakePackView("multilingual-e5-small", "Multilingual E5", "model", "embed.text"),
            MakePackView("sface-2021dec", "SFace", "model", "faces"),
        };

        var functions = new[]
        {
            new RegisteredFunction("photos.faces", "photos", ["faces"], "background", "node", true, ["auraface-glintr100"]),
        };

        var enriched = DashboardViewModels.EnrichPacks(packs, functions);
        var byId = enriched.ToDictionary(p => p.Id, StringComparer.Ordinal);

        Assert.DoesNotContain("sface-2021dec", byId.Keys);
        Assert.DoesNotContain("photos", byId["multilingual-e5-small"].UsedBy);
        Assert.Contains("conversations", byId["multilingual-e5-small"].UsedBy);
        Assert.Contains("study", byId["multilingual-e5-small"].UsedBy);
        Assert.False(byId["multilingual-e5-small"].IsForInstalledApp);

        Assert.Equal(DashboardViewModels.CategoryVision, byId["siglip2-base-patch16-224"].Category);
        Assert.True(byId["siglip2-base-patch16-224"].IsSharedCore);
        Assert.True(byId["siglip2-base-patch16-224"].IsForInstalledApp);

        Assert.Equal(DashboardViewModels.CategoryVision, byId["auraface-glintr100"].Category);
        Assert.True(byId["auraface-glintr100"].IsForInstalledApp);
        Assert.Contains("photos", byId["auraface-glintr100"].UsedBy);

        Assert.Equal(DashboardViewModels.CategoryVision, byId["minnex-face-age-head-v2"].Category);
        Assert.Equal("Face age head", byId["minnex-face-age-head-v2"].DisplayTitle);
        Assert.True(byId["minnex-face-age-head-v2"].IsForInstalledApp);
        Assert.Contains("photos", byId["minnex-face-age-head-v2"].UsedBy);

        Assert.Equal(DashboardViewModels.CategoryVision, byId["minnex-face-age-vision-v2"].Category);
        Assert.Equal("Face age vision", byId["minnex-face-age-vision-v2"].DisplayTitle);
        Assert.True(byId["minnex-face-age-vision-v2"].IsForInstalledApp);
        Assert.Contains("photos", byId["minnex-face-age-vision-v2"].UsedBy);

        Assert.Equal(DashboardViewModels.CategoryMapsPlaces, byId["map-nordics-z15"].Category);
        Assert.Equal("Maps & Places", byId["map-nordics-z15"].CategoryLabel);

        Assert.Equal(DashboardViewModels.CategorySpeechAudio, byId["whisper-large-v3-turbo"].Category);
        Assert.Equal("Speech & Audio", byId["whisper-large-v3-turbo"].CategoryLabel);
        // Whisper Turbo belongs to Conversations/Studio/Study, none of which are registered here.
        Assert.False(byId["whisper-large-v3-turbo"].IsForInstalledApp);

        Assert.Equal(DashboardViewModels.CategoryTextSearch, byId["pp-ocrv6-medium-rec"].Category);
        Assert.Equal("Text & Search", byId["pp-ocrv6-medium-rec"].CategoryLabel);
        Assert.True(byId["pp-ocrv6-medium-rec"].IsForInstalledApp);

        var apps = DashboardViewModels.SummarizeApps(enriched, functions);
        Assert.Contains(apps, a => a.Id == "photos" && a.Installed && a.FunctionCount == 1);
        Assert.Contains(apps, a => a.Id == "studio" && !a.Installed);
        Assert.Contains(apps, a => a.Id == "conversations" && !a.Installed);
        Assert.Contains(apps, a => a.Id == "study" && !a.Installed);
    }

    [Fact]
    public async Task Dashboard_snapshot_includes_memoryBytes_apps_and_enriched_pack_metadata()
    {
        var root = Directory.CreateTempSubdirectory("mxn-dash-rd-").FullName;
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

            var samplePack = MakePackView("siglip2-base-patch16-224", "SigLIP 2", "model", "embed.image").Manifest!;
            var settings = NodeSettings.Load(paths.Data);
            var transport = new LoopbackTokenTransport(paths.State);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                paths,
                transport,
                settings,
                devices: () => TestNode.Devices,
                packs: idle => new PackStore(paths.Data, [samplePack], new HttpClient(), env: Env, idle: idle, markPacksFolder: _ => { }),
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

                var reg = await uiHttp.PostAsJsonAsync("/v1/apps/register", new
                {
                    app = "photos",
                    version = "0.8.0",
                    functions = new[]
                    {
                        new { name = "search", capabilities = new[] { "embed.image" }, lane = "background", runsIn = "node", required = true, packs = new[] { "siglip2-base-patch16-224" } },
                    },
                });
                Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

                var snapshot = await uiHttp.GetFromJsonAsync<JsonObject>("/v1/dashboard");
                Assert.NotNull(snapshot);
                Assert.True((snapshot!["memoryBytes"]?.GetValue<long>() ?? 0) > 0);
                var installedApps = snapshot["installedApps"]?.AsArray();
                Assert.NotNull(installedApps);
                Assert.Contains(installedApps!, n => (string?)n == "photos");

                var packEntry = snapshot["packs"]!.AsArray().First(p => (string?)p?["id"] == "siglip2-base-patch16-224")!;
                Assert.Equal("vision", (string?)packEntry["category"]);
                Assert.Equal("Vision", (string?)packEntry["categoryLabel"]);
                Assert.False(string.IsNullOrWhiteSpace((string?)packEntry["description"]));
                Assert.True(packEntry["isSharedCore"]!.GetValue<bool>());
                Assert.True(packEntry["isForInstalledApp"]!.GetValue<bool>());
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
