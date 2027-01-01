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
                Assert.Equal("Minnex Test", (string?)packEntry["publisher"]);
                Assert.True((packEntry["totalBytes"]?.GetValue<long>() ?? 0) > 0);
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

    static PackView MakeRichPackView(
        string id,
        string title,
        string kind,
        string engine,
        string publisher,
        string spdx = "CC-BY-SA-4.0",
        string? derivedNotice = null,
        long bytes = 1_048_576,
        string state = "installed",
        params string[] capabilities)
    {
        var content = Encoding.UTF8.GetBytes($"pack-{id}");
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var derived = derivedNotice is null
            ? null
            : new PackDerivedFrom($"https://packs.example/{id}", "1.0.0", spdx, derivedNotice);
        var manifest = new PackManifest(
            Format: PackManifest.FormatName,
            Id: id,
            Version: "1.0.0",
            Title: title,
            Kind: kind,
            Engine: engine,
            Capabilities: capabilities,
            Origin: derived is null ? "upstream" : "minnex",
            DerivedFrom: derived,
            Source: new PackSource(publisher, $"https://packs.example/{id}", "1.0.0"),
            License: new PackLicense(spdx, $"https://packs.example/{id}/license", null, "allowed", [], null, "none"),
            Hardware: null,
            Files: [new PackFile("data.bin", bytes, sha, $"https://packs.example/{id}/data.bin")]);

        var active = state == "installed" ? "1.0.0" : null;
        return new PackView(
            id,
            title,
            kind,
            state,
            active,
            [new PackVersion("1.0.0", sha, bytes, state == "installed")],
            manifest.License,
            new PackAcceptance(false, null),
            null,
            state == "installed" ? $"/packs/{id}/1.0.0" : null,
            [])
        { Manifest = manifest };
    }

    [Fact]
    public void DashboardAssets_include_multi_app_filter_sort_collapsible_groups_and_strict_CSP()
    {
        var html = DashboardAssets.IndexHtml;
        var css = DashboardAssets.StylesCss;
        var js = DashboardAssets.ScriptJs;

        // Multi-app filter, sort, summary, and collapsible group controls
        Assert.Contains("pack-sort-select", html, StringComparison.Ordinal);
        Assert.Contains("Group by category", html, StringComparison.Ordinal);
        Assert.Contains("Largest first", html, StringComparison.Ordinal);
        Assert.Contains("Smallest first", html, StringComparison.Ordinal);
        Assert.Contains("Name (A&ndash;Z)", html, StringComparison.Ordinal);
        Assert.Contains("value=\"installing\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"needs-acceptance\"", html, StringComparison.Ordinal);
        Assert.Contains("pack-results-bar", html, StringComparison.Ordinal);
        Assert.Contains("pack-filter-summary", html, StringComparison.Ordinal);
        Assert.Contains("pack-reset-filters-btn", html, StringComparison.Ordinal);
        Assert.Contains("pack-toggle-groups-btn", html, StringComparison.Ordinal);
        Assert.Contains("pack-other-app-bar", html, StringComparison.Ordinal);

        // New Study-first categories and collapsible <details> groups
        Assert.Contains("books-texts", js, StringComparison.Ordinal);
        Assert.Contains("Books & Texts", js, StringComparison.Ordinal);
        Assert.Contains("reference-data", js, StringComparison.Ordinal);
        Assert.Contains("Reference & Data", js, StringComparison.Ordinal);
        Assert.Contains("collapsedGroups", js, StringComparison.Ordinal);
        Assert.Contains("document.createElement(\"details\")", js, StringComparison.Ordinal);
        Assert.Contains("pack.publisher", js, StringComparison.Ordinal);
        Assert.Contains("pack.totalBytes", js, StringComparison.Ordinal);
        Assert.Contains(".pack-group-chevron", css, StringComparison.Ordinal);
        Assert.Contains(".tab-count", css, StringComparison.Ordinal);

        // Strict CSP: zero inline styles, zero inline event handlers, zero external links
        Assert.DoesNotContain("style=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("style=", js, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onchange=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("oninput=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=\"http", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"http", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DashboardViewModels_classifies_Study_corpus_data_and_map_packs_accurately_with_app_attribution()
    {
        var packs = new[]
        {
            MakeRichPackView("odyssey-editions", "Homer: The Odyssey", "corpus", "files", "Perseus Digital Library", "CC-BY-SA-4.0", bytes: 4_200_000),
            MakeRichPackView("heimskringla", "Snorri Sturluson: Heimskringla", "corpus", "files", "Project Gutenberg", "LicenseRef-Public-Domain", bytes: 2_800_000),
            MakeRichPackView("custom-notes-corpus", "Personal Corpus", "corpus", "files", "Local", "MIT", bytes: 500_000),
            MakeRichPackView("lineage", "Rulers and families", "data", "files", "Wikidata", "CC0-1.0", "Selected office holders, their dates and families, from Wikidata.", bytes: 3_733_072),
            MakeRichPackView("wikidata-realms", "Realm names and dates", "data", "files", "Wikidata", "CC0-1.0", "Selected facts of the realms the map names, from Wikidata.", bytes: 1_524_766),
            MakeRichPackView("bible-evidence", "Bible reference evidence", "data", "files", "STEPBible & OpenBible", "CC-BY-4.0", bytes: 6_100_000),
            MakeRichPackView("odyssey-annotations", "Odyssey annotations", "data", "files", "Minnex Study", "CC-BY-SA-4.0", bytes: 950_000),
            MakeRichPackView("world-landmarks", "Notable places of the world", "data", "files", "Wikidata", "CC0-1.0", "Selected notable places, from Wikidata.", bytes: 14_000_000),
            MakeRichPackView("world-history-atlas", "World history atlas", "map", "files", "Cliopatria & Natural Earth", "CC-BY-4.0", bytes: 88_000_000),
            MakeRichPackView("historical-map", "Ancient Mediterranean map", "map", "files", "Pleiades", "CC-BY-3.0", bytes: 24_000_000),
            MakeRichPackView("world-settlements", "Historical cities", "map", "files", "Reba et al.", "CC-BY-4.0", bytes: 12_000_000),
            MakeRichPackView("world-map-art", "Engraved world map art", "map", "files", "Minnex Study", "CC-BY-4.0", "Engraved map imagery rendered from the listed sources.", bytes: 160_000_000),
            MakeRichPackView("world-settlement-art", "City and settlement art", "map", "files", "Minnex Study", "AGPL-3.0-or-later", "Drawings of towns made for the map.", bytes: 300_269_568),
            MakeRichPackView("ohm-boundaries", "OpenHistoricalMap borders", "map", "files", "OpenHistoricalMap", "CC0-1.0", "Dated country borders extracted from OpenHistoricalMap.", bytes: 187_797_504),
            MakeRichPackView("environment-layers", "Historical environment layers", "map", "files", "HYDE & RESOLVE", "CC-BY-4.0", bytes: 95_000_000),
        };

        // Custom corpus explicitly registered by another app stays owned by that app.
        var functions = new[]
        {
            new RegisteredFunction("notes.read", "notes", ["text.read"], "interactive", "node", false, ["custom-notes-corpus"]),
        };

        // Study is installed via Apps/study.json (zero broker functions registered).
        var enriched = DashboardViewModels.EnrichPacks(packs, functions, registeredApps: ["study"]);
        var byId = enriched.ToDictionary(p => p.Id, StringComparer.Ordinal);

        // Books & Texts (corpus)
        Assert.Equal(DashboardViewModels.CategoryBooksTexts, byId["odyssey-editions"].Category);
        Assert.Equal("Books & Texts", byId["odyssey-editions"].CategoryLabel);
        Assert.Equal("Offline text corpus from Perseus Digital Library (CC-BY-SA-4.0).", byId["odyssey-editions"].Description);
        Assert.Equal(["study"], byId["odyssey-editions"].UsedBy);
        Assert.False(byId["odyssey-editions"].IsSharedCore);
        Assert.True(byId["odyssey-editions"].IsForInstalledApp);
        Assert.Equal("Perseus Digital Library", byId["odyssey-editions"].Publisher);
        Assert.Equal(4_200_000L, byId["odyssey-editions"].TotalBytes);

        Assert.Equal(DashboardViewModels.CategoryBooksTexts, byId["heimskringla"].Category);
        Assert.Equal(["study"], byId["heimskringla"].UsedBy);
        Assert.False(byId["heimskringla"].IsSharedCore);

        // Explicit non-Study registration takes precedence over corpus default
        Assert.Equal(DashboardViewModels.CategoryBooksTexts, byId["custom-notes-corpus"].Category);
        Assert.Equal(["notes"], byId["custom-notes-corpus"].UsedBy);
        Assert.False(byId["custom-notes-corpus"].IsSharedCore);

        // Reference & Data (data)
        foreach (var dataId in new[] { "lineage", "wikidata-realms", "bible-evidence", "odyssey-annotations", "world-landmarks" })
        {
            Assert.Equal(DashboardViewModels.CategoryReferenceData, byId[dataId].Category);
            Assert.Equal("Reference & Data", byId[dataId].CategoryLabel);
            Assert.Equal(["study"], byId[dataId].UsedBy);
            Assert.False(byId[dataId].IsSharedCore);
            Assert.True(byId[dataId].IsForInstalledApp);
            Assert.DoesNotContain("computer-vision", byId[dataId].Description, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("Selected office holders, their dates and families, from Wikidata.", byId["lineage"].Description);
        Assert.Equal("Offline reference data from STEPBible & OpenBible.", byId["bible-evidence"].Description);

        // Maps & Places (map)
        foreach (var mapId in new[] { "world-history-atlas", "historical-map", "world-settlements", "world-map-art", "world-settlement-art", "ohm-boundaries", "environment-layers" })
        {
            Assert.Equal(DashboardViewModels.CategoryMapsPlaces, byId[mapId].Category);
            Assert.Equal("Maps & Places", byId[mapId].CategoryLabel);
            Assert.Equal(["study"], byId[mapId].UsedBy);
            Assert.False(byId[mapId].IsSharedCore);
            Assert.True(byId[mapId].IsForInstalledApp);
            Assert.DoesNotContain("computer-vision", byId[mapId].Description, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("Dated country borders extracted from OpenHistoricalMap.", byId["ohm-boundaries"].Description);
        Assert.Equal("Offline map data from Cliopatria & Natural Earth.", byId["world-history-atlas"].Description);
        Assert.Equal("Offline map data from Reba et al.", byId["world-settlements"].Description);

        // SummarizeApps recognizes Study as installed even with 0 broker functions
        var apps = DashboardViewModels.SummarizeApps(enriched, functions, registeredApps: ["study"]);
        var study = Assert.Single(apps, a => a.Id == "study");
        Assert.True(study.Installed);
        Assert.Equal(0, study.FunctionCount);
        Assert.Equal(14, study.PackCount);
    }

    [Fact]
    public void AppRecordReader_InstalledApps_discovers_local_user_apps_and_skips_services_and_corrupt_files()
    {
        var dir = Directory.CreateTempSubdirectory("mxn-apps-").FullName;
        try
        {
            Assert.Empty(AppRecordReader.InstalledApps(Path.Combine(dir, "missing")));

            Tjalve.Minnex.Storage.Surfaces.AppRecord.Write(
                new Tjalve.Minnex.Storage.Surfaces.AppRecord("study", "Minnex Study", "app", "0.8.0", "/Applications/Minnex Study.app", null, null),
                dir);
            Tjalve.Minnex.Storage.Surfaces.AppRecord.Write(
                new Tjalve.Minnex.Storage.Surfaces.AppRecord("photos", "Minnex Photos", "app", "0.9.0", "/Applications/Minnex Photos.app", null, null),
                dir);
            Tjalve.Minnex.Storage.Surfaces.AppRecord.Write(
                new Tjalve.Minnex.Storage.Surfaces.AppRecord("node", "Minnex Node", "service", "0.9.1", "/usr/local/bin/minnex-node", null, null),
                dir);
            Tjalve.Minnex.Storage.Surfaces.AppRecord.Write(
                new Tjalve.Minnex.Storage.Surfaces.AppRecord("user", "Minnex User", "service", "0.9.0", "/usr/local/bin/minnex-user", null, null),
                dir);
            Tjalve.Minnex.Storage.Surfaces.AppRecord.Write(
                new Tjalve.Minnex.Storage.Surfaces.AppRecord("capture", "Minnex Capture", "tool", "0.2.0", "/usr/local/bin/minnex-capture", null, null),
                dir);
            File.WriteAllText(Path.Combine(dir, "corrupt.json"), "{ not valid json");
            File.WriteAllText(Path.Combine(dir, "mismatch.json"), """
                {"format":"minnex.app/1","app":"other","name":"Other","kind":"app","version":"1.0","executable":"/bin/other","running":null}
                """);

            var installed = AppRecordReader.InstalledApps(dir);
            Assert.Equal(["photos", "study"], installed);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Dashboard_snapshot_detects_Study_from_Apps_dir_and_protects_Study_packs_in_prune_plan()
    {
        var root = Directory.CreateTempSubdirectory("mxn-dash-study-").FullName;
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

            // Register Minnex Study locally in Apps/study.json (without registering any broker AI functions).
            Tjalve.Minnex.Storage.Surfaces.AppRecord.Write(
                new Tjalve.Minnex.Storage.Surfaces.AppRecord("study", "Minnex Study", "app", "0.8.0", "/Applications/Minnex Study.app", null, null),
                paths.Apps);

            // Install realistic Study packs on disk in the isolated packs store.
            var odyssey = MakeRichPackView("odyssey-editions", "Homer: The Odyssey", "corpus", "files", "Perseus Digital Library", "CC-BY-SA-4.0", bytes: 1024).Manifest!;
            var lineage = MakeRichPackView("lineage", "Rulers and families", "data", "files", "Wikidata", "CC0-1.0", "Selected office holders, their dates and families, from Wikidata.", bytes: 2048).Manifest!;
            var atlas = MakeRichPackView("world-history-atlas", "World history atlas", "map", "files", "Cliopatria", "CC-BY-4.0", bytes: 4096).Manifest!;
            var indexPacks = new JsonObject();
            foreach (var m in new[] { odyssey, lineage, atlas })
            {
                var folder = Path.Combine(packsDir, m.Folder);
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(Path.Combine(folder, "data.bin"), new byte[m.Files[0].Bytes]);
                File.WriteAllText(Path.Combine(folder, PackStore.ManifestFileName), m.Write() + "\n");
                indexPacks[m.Id] = new JsonObject
                {
                    ["version"] = m.Version,
                    ["digest"] = m.Digest,
                    ["folder"] = m.Folder,
                    ["activatedAt"] = "2026-12-20T00:00:00Z",
                };
            }
            File.WriteAllText(
                Path.Combine(packsDir, PackStore.IndexFileName),
                new JsonObject { ["format"] = PackStore.IndexFormat, ["packs"] = indexPacks }.ToJsonString(NodeJson.Indented) + "\n");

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

            var photosPack = MakePackView("auraface-glintr100", "AuraFace", "model", "faces").Manifest!;
            var settings = NodeSettings.Load(paths.Data);
            var transport = new LoopbackTokenTransport(paths.State);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                paths,
                transport,
                settings,
                devices: () => TestNode.Devices,
                packs: idle => new PackStore(paths.Data, [photosPack], new HttpClient(), env: Env, idle: idle, markPacksFolder: _ => { }),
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

                // Register Photos via broker; Study is only in Apps/study.json.
                var reg = await uiHttp.PostAsJsonAsync("/v1/apps/register", new
                {
                    app = "photos",
                    version = "0.9.0",
                    functions = new[]
                    {
                        new { name = "faces", capabilities = new[] { "faces" }, lane = "background", runsIn = "node", required = true, packs = new[] { "auraface-glintr100" } },
                    },
                });
                Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

                var snapshot = await uiHttp.GetFromJsonAsync<JsonObject>("/v1/dashboard");
                Assert.NotNull(snapshot);

                var installedApps = snapshot!["installedApps"]!.AsArray().Select(n => (string?)n).ToArray();
                Assert.Contains("photos", installedApps);
                Assert.Contains("study", installedApps);

                var studySummary = snapshot["apps"]!.AsArray().First(a => (string?)a?["id"] == "study")!;
                Assert.True(studySummary["installed"]!.GetValue<bool>());
                Assert.Equal(0, studySummary["functionCount"]!.GetValue<int>());
                Assert.Equal(3, studySummary["packCount"]!.GetValue<int>());

                var packArray = snapshot["packs"]!.AsArray();
                var odysseyJson = packArray.First(p => (string?)p?["id"] == "odyssey-editions")!;
                Assert.Equal("books-texts", (string?)odysseyJson["category"]);
                Assert.Equal("Books & Texts", (string?)odysseyJson["categoryLabel"]);
                Assert.Equal("Perseus Digital Library", (string?)odysseyJson["publisher"]);
                Assert.Equal(1024L, odysseyJson["totalBytes"]!.GetValue<long>());
                Assert.False(odysseyJson["isSharedCore"]!.GetValue<bool>());
                Assert.True(odysseyJson["isForInstalledApp"]!.GetValue<bool>());

                var lineageJson = packArray.First(p => (string?)p?["id"] == "lineage")!;
                Assert.Equal("reference-data", (string?)lineageJson["category"]);
                Assert.Equal("Selected office holders, their dates and families, from Wikidata.", (string?)lineageJson["description"]);

                var atlasJson = packArray.First(p => (string?)p?["id"] == "world-history-atlas")!;
                Assert.Equal("maps-places", (string?)atlasJson["category"]);

                // Study packs must NOT be flagged as unused by prunePlan or GET /v1/packs/prune!
                Assert.Empty(snapshot["prunePlan"]!["unusedPacks"]!.AsArray());
                var pruneEndpoint = await uiHttp.GetFromJsonAsync<JsonObject>("/v1/packs/prune");
                Assert.Empty(pruneEndpoint!["unusedPacks"]!.AsArray());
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
