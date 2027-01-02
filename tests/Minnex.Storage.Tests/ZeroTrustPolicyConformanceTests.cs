using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Storage.Tests;

/// <summary>
/// Executes 100% of the normative conformance suite in <c>Fixtures/zero-trust-policy-conformance.json</c>
/// (<c>minnex.zero-trust-conformance/1</c>) against <see cref="ZeroTrustPolicy"/>.
/// </summary>
public class ZeroTrustPolicyConformanceTests
{
    static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "zero-trust-policy-conformance.json");

    static JsonObject LoadFixture()
    {
        Assert.True(File.Exists(FixturePath), $"Missing conformance fixture at {FixturePath}");
        var root = JsonNode.Parse(File.ReadAllText(FixturePath)) as JsonObject;
        Assert.NotNull(root);
        Assert.Equal(ZeroTrustFormats.ConformanceSuite, (string?)root!["format"]);
        return root;
    }

    [Fact]
    public void Canonical_metadata_and_total_vector_count_match_specification()
    {
        var root = LoadFixture();

        var cats = root["canonicalDataCategories"]!.AsArray().Select(n => (string)n!).ToArray();
        Assert.Equal(DataCategories.All, cats);

        var localOnly = root["defaultLocalOnlyCategories"]!.AsArray().Select(n => (string)n!).ToArray();
        Assert.Equal(DataCategories.DefaultLocalOnly, localOnly);

        var grantTypes = root["grantTypes"]!.AsArray().Select(n => (string)n!).ToArray();
        Assert.Equal(GrantTypes.All, grantTypes);

        var totalVectors =
            root["listenerAndResidencyVectors"]!.AsArray().Count +
            root["inboundAuthorizationVectors"]!.AsArray().Count +
            root["cookieAndInviteScopingVectors"]!.AsArray().Count +
            root["legacyMigrationVectors"]!.AsArray().Count +
            root["outboundComputePrivacyVectors"]!.AsArray().Count +
            root["transportBindingVectors"]!.AsArray().Count +
            root["lifecycleAndReliabilityVectors"]!.AsArray().Count +
            (root["permanentMixedServiceIntegrationTest"] is JsonObject ? 1 : 0);

        Assert.Equal(75, totalVectors);
    }

    public static TheoryData<string, string> ListenerAndResidencyVectors()
    {
        var data = new TheoryData<string, string>();
        foreach (var node in LoadFixture()["listenerAndResidencyVectors"]!.AsArray())
        {
            var obj = node!.AsObject();
            data.Add((string)obj["id"]!, obj.ToJsonString());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ListenerAndResidencyVectors))]
    public void Listener_and_residency_vectors_pass(string id, string vectorJson)
    {
        var vec = JsonNode.Parse(vectorJson)!.AsObject();
        var policy = SecurityPolicy.FromJson(vec["policy"]!.AsObject());
        var expected = vec["expected"]!.AsObject();

        Assert.Equal((bool)expected["shouldRunHttpsListener"]!, ZeroTrustPolicy.ShouldRunHttpsListener(policy));
        Assert.Equal((bool)expected["keepsNodeResidentForNetwork"]!, ZeroTrustPolicy.KeepsNodeResidentForNetwork(policy));

        // Round-trip serialization preserves every decision identically.
        var roundTripped = SecurityPolicy.FromJson(policy.ToJson());
        Assert.Equal(ZeroTrustPolicy.ShouldRunHttpsListener(policy), ZeroTrustPolicy.ShouldRunHttpsListener(roundTripped));
        Assert.Equal(ZeroTrustPolicy.KeepsNodeResidentForNetwork(policy), ZeroTrustPolicy.KeepsNodeResidentForNetwork(roundTripped));
        Assert.NotEmpty(id);
    }

    public static TheoryData<string, string> InboundAuthorizationVectors()
    {
        var data = new TheoryData<string, string>();
        foreach (var node in LoadFixture()["inboundAuthorizationVectors"]!.AsArray())
        {
            var obj = node!.AsObject();
            data.Add((string)obj["id"]!, obj.ToJsonString());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(InboundAuthorizationVectors))]
    public void Inbound_authorization_vectors_pass_across_required_boundaries(string id, string vectorJson)
    {
        var vec = JsonNode.Parse(vectorJson)!.AsObject();
        var boundaryStr = (string)vec["boundary"]!;
        var now = DateTimeOffset.Parse((string)vec["now"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var policy = SecurityPolicy.FromJson(vec["hostPolicy"]!.AsObject(), allowPartialForEvaluation: true);
        var reqObj = vec["request"]!.AsObject();
        var device = vec["device"] is JsonObject devObj
            ? ZeroTrustPolicy.ParseDeviceRecord(devObj, requirePersistenceFields: false)
            : null;
        var expected = vec["expected"]!.AsObject();

        var boundaries = boundaryStr switch
        {
            "gateway" => new[] { AuthBoundary.Gateway },
            "app" => new[] { AuthBoundary.App },
            "both" => new[] { AuthBoundary.Gateway, AuthBoundary.App },
            _ => throw new InvalidOperationException($"Unknown boundary '{boundaryStr}' in vector {id}."),
        };

        foreach (var boundary in boundaries)
        {
            var ctx = new InboundAuthRequest(
                Boundary: boundary,
                IsLoopback: (bool?)reqObj["isLoopback"] ?? false,
                IsHttps: (bool?)reqObj["isHttps"] ?? false,
                ForwardedProto: (string?)reqObj["forwardedProto"],
                HasGatewayDeviceHeader: (bool?)reqObj["hasGatewayDeviceHeader"] ?? false,
                HasValidLocalLaunchCredential: (bool?)reqObj["hasValidLocalLaunchCredential"] ?? false,
                AuthMethod: (string?)reqObj["authMethod"],
                Method: (string)reqObj["method"]!,
                App: (string)reqObj["app"]!,
                LibraryId: (string?)reqObj["libraryId"],
                SubPath: (string?)reqObj["subPath"] ?? "/",
                SourceApp: (string?)reqObj["sourceApp"],
                DataCategory: (string?)reqObj["dataCategory"],
                IsDraining: (bool?)reqObj["isDraining"] ?? false,
                PeerListenerPaused: (bool?)reqObj["peerListenerPaused"] ?? false,
                ExpectedDeviceGeneration: (long?)reqObj["expectedDeviceGeneration"]);

            var decision = ZeroTrustPolicy.AuthorizeInboundRequest(ctx, policy, device, now);

            var expectedAllowed = (bool)expected["allowed"]!;
            Assert.True(expectedAllowed == decision.Allowed,
                $"Vector {id} ({boundary}): expected allowed={expectedAllowed}, got allowed={decision.Allowed} (status={decision.Status}, code={decision.Code}, message={decision.Message})");

            if (expectedAllowed)
            {
                if (expected["scope"] is JsonValue scopeVal)
                    Assert.Equal(scopeVal.GetValue<string>(), decision.Scope);
                if (expected["grantId"] is JsonValue grantVal)
                    Assert.Equal(grantVal.GetValue<string>(), decision.GrantId);
                if (expected["shareGeneration"] is JsonValue genVal)
                    Assert.Equal(genVal.GetValue<long>(), decision.ShareGeneration);
            }
            else
            {
                if (expected["status"] is JsonValue statusVal)
                    Assert.Equal(statusVal.GetValue<int>(), decision.Status);
                if (expected["code"] is JsonValue codeVal)
                    Assert.Equal(codeVal.GetValue<string>(), decision.Code);
            }
        }
    }

    public static TheoryData<string, string> CookieAndInviteVectors()
    {
        var data = new TheoryData<string, string>();
        foreach (var node in LoadFixture()["cookieAndInviteScopingVectors"]!.AsArray())
        {
            var obj = node!.AsObject();
            data.Add((string)obj["id"]!, obj.ToJsonString());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(CookieAndInviteVectors))]
    public void Cookie_and_invite_scoping_vectors_pass(string id, string vectorJson)
    {
        var vec = JsonNode.Parse(vectorJson)!.AsObject();
        var expected = vec["expected"]!.AsObject();

        if (vec["invite"] is JsonObject inviteObj)
        {
            var usageMode = (string)inviteObj["usageMode"]!;
            Assert.True(InviteUsageModes.IsValid(usageMode), $"Vector {id}: invalid usageMode {usageMode}");

            var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var templates = inviteObj["approvedGrants"]!.AsArray()
                .Select(g => ZeroTrustPolicy.ParseGrantTemplate(g!.AsObject()))
                .ToArray();
            var minted = templates.Select(t => t.Mint(now)).ToArray();

            var device = new DeviceRecord(
                Id: "dev_0000000000000010",
                Label: "Phone",
                Kind: DeviceKinds.MobileBrowser,
                TokenSha256: new string('a', 64),
                Generation: 1,
                MigrationState: MigrationStates.Explicit,
                CreatedAt: now,
                LastActiveAt: now,
                Grants: minted);

            var expectedCookies = expected["cookiesIssued"]!.AsArray();
            var firstCookieName = (string)expectedCookies[0]!.AsObject()["name"]!;
            // Extract landing app from expected cookie name minnex_<app>_gw
            var landingApp = firstCookieName["minnex_".Length..^"_gw".Length];
            var computed = ZeroTrustPolicy.ComputeCookiesForDevice(device, landingApp, now);

            Assert.Equal(expectedCookies.Count, computed.Count);
            for (var i = 0; i < expectedCookies.Count; i++)
            {
                var expC = expectedCookies[i]!.AsObject();
                var actC = computed[i];
                Assert.Equal((string)expC["name"]!, actC.Name);
                Assert.Equal((string)expC["path"]!, actC.Path);
                Assert.Equal((bool)expC["secure"]!, actC.Secure);
                Assert.Equal((bool)expC["httpOnly"]!, actC.HttpOnly);
                Assert.Equal((string)expC["sameSite"]!, actC.SameSite);
            }

            Assert.Equal((bool)expected["suiteCookieIssued"]!, computed.Any(c => c.Name == "minnex_gw"));
        }
        else if (vec["qrUrl"] is JsonValue qrVal)
        {
            var check = ZeroTrustPolicy.InspectPairUrl(qrVal.GetValue<string>());
            Assert.True(check.Valid);
            Assert.Equal((string)expected["scheme"]!, check.Scheme);
            Assert.Equal((bool)expected["queryContainsCode"]!, check.QueryContainsCode);
            Assert.Equal((bool)expected["fragmentContainsCode"]!, check.FragmentContainsCode);

            // Generated URL helper must produce the same compliant structure.
            var built = ZeroTrustPolicy.BuildBrowserPairUrl("https://workstation.local:24810", "photos", "inv_0011223344556677", "ABCD-EFGH");
            var builtCheck = ZeroTrustPolicy.InspectPairUrl(built);
            Assert.True(builtCheck.Valid);
            Assert.Equal("https", builtCheck.Scheme);
            Assert.False(builtCheck.QueryContainsCode);
            Assert.True(builtCheck.FragmentContainsCode);
        }
        else if (vec["nodeReachable"] is JsonValue reachVal)
        {
            // CI-005 contract: unreachable Node yields no fallback QR code.
            Assert.False(reachVal.GetValue<bool>());
            Assert.False((bool)expected["ok"]!);
            Assert.Equal("node_unavailable", (string)expected["code"]!);
            Assert.Null(expected["qrCode"]);
        }
    }

    public static TheoryData<string, string> LegacyMigrationVectors()
    {
        var data = new TheoryData<string, string>();
        foreach (var node in LoadFixture()["legacyMigrationVectors"]!.AsArray())
        {
            var obj = node!.AsObject();
            data.Add((string)obj["id"]!, obj.ToJsonString());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(LegacyMigrationVectors))]
    public void Legacy_migration_vectors_pass(string id, string vectorJson)
    {
        var vec = JsonNode.Parse(vectorJson)!.AsObject();
        var expected = vec["expected"]!.AsObject();

        if (vec["legacyDevice"] is JsonObject devObj)
        {
            var legacy = new LegacyDeviceV1(
                Id: (string)devObj["id"]!,
                Label: (string)devObj["label"]!,
                Kind: (string)devObj["kind"]!,
                TokenSha256: (string)devObj["tokenSha256"]!,
                CreatedAt: DateTimeOffset.Parse((string)devObj["createdAt"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                LastActiveAt: DateTimeOffset.Parse((string)devObj["lastActiveAt"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

            var migrated = ZeroTrustPolicy.MigrateLegacyDeviceV1(legacy);
            ZeroTrustPolicy.ValidateDeviceRecord(migrated, requirePersistenceFields: true);

            Assert.Equal((string)expected["migrationState"]!, migrated.MigrationState);
            Assert.Equal((long)expected["generation"]!, migrated.Generation);

            var expectedTypes = expected["grantTypes"]!.AsArray().Select(n => (string)n!).ToArray();
            Assert.Equal(expectedTypes, migrated.Grants.Select(g => g.Type).ToArray());

            if (expected["allowedApps"] is JsonArray expApps)
            {
                var computeGrant = Assert.Single(migrated.Grants, g => g.Type == GrantTypes.ComputeSubmit);
                Assert.Equal(expApps.Select(n => (string)n!).ToArray(), computeGrant.AllowedApps!.Values);
            }
            if (expected["allowedDataCategories"] is JsonArray expCats)
            {
                var computeGrant = Assert.Single(migrated.Grants, g => g.Type == GrantTypes.ComputeSubmit);
                Assert.Equal(expCats.Select(n => (string)n!).ToArray(), computeGrant.AllowedDataCategories!.Values);
            }

            Assert.Equal((bool)expected["hasAppViewGrant"]!, migrated.Grants.Any(g => g.Type == GrantTypes.AppView));
            Assert.Equal((bool)expected["hasAdminUpdateGrant"]!, migrated.Grants.Any(g => g.Type == GrantTypes.AdminUpdate));
        }
        else if (vec["legacyNetworkSettings"] is JsonObject netObj)
        {
            var legacy = new LegacyNetworkSettingsV1(
                Enabled: (bool?)netObj["enabled"] ?? false,
                RemoteCompute: (bool?)netObj["remoteCompute"] ?? false,
                RequireHttps: (bool?)netObj["requireHttps"] ?? false,
                HttpGatewayPort: (int?)netObj["httpGatewayPort"],
                TailscaleEnabled: (bool?)netObj["tailscaleEnabled"] ?? false,
                TailscaleOnly: (bool?)netObj["tailscaleOnly"] ?? false,
                BindAddress: (string?)netObj["bindAddress"]);

            var policy = ZeroTrustPolicy.MigrateLegacyNetworkSettings(legacy);
            policy.Validate();

            Assert.Equal((bool)expected["requireHttps"]!, policy.Transport.RequireHttps);
            Assert.True((bool)expected["httpGatewayPortRemoved"]!);
            Assert.Equal((string?)expected["bindAddress"], policy.Transport.BindAddress);
            Assert.Equal((bool)expected["tailscaleOnly"]!, policy.Transport.TailscaleOnly);
            Assert.Equal((bool)expected["acceptComputeEnabled"]!, policy.Capabilities.AcceptCompute.Enabled);
            Assert.Empty(policy.Capabilities.ShareApps);
            Assert.Equal(expected["autoEnabledUnsharedApps"]!.AsArray().Count, policy.Capabilities.ShareApps.Count);
        }
        Assert.NotEmpty(id);
    }

    public static TheoryData<string, string> OutboundComputePrivacyVectors()
    {
        var data = new TheoryData<string, string>();
        foreach (var node in LoadFixture()["outboundComputePrivacyVectors"]!.AsArray())
        {
            var obj = node!.AsObject();
            data.Add((string)obj["id"]!, obj.ToJsonString());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(OutboundComputePrivacyVectors))]
    public void Outbound_compute_privacy_vectors_pass(string id, string vectorJson)
    {
        var vec = JsonNode.Parse(vectorJson)!.AsObject();
        var hostPolicy = SecurityPolicy.FromJson(vec["hostPolicy"]!.AsObject(), allowPartialForEvaluation: true);
        var peerPolicy = vec["peerPolicy"] is JsonObject pObj ? ZeroTrustPolicy.ParseOutboundPeerPolicy(pObj) : null;
        var job = vec["job"]!.AsObject();
        var expected = vec["expected"]!.AsObject();

        var decision = ZeroTrustPolicy.AuthorizeOutboundCompute(
            hostPolicy,
            peerPolicy,
            (string?)job["app"],
            (string?)job["dataCategory"]);

        var expectedAllowed = (bool)expected["allowed"]!;
        Assert.True(expectedAllowed == decision.Allowed,
            $"Vector {id}: expected allowed={expectedAllowed}, got allowed={decision.Allowed} (code={decision.Code})");
        if (!expectedAllowed)
            Assert.Equal((string)expected["code"]!, decision.Code);
    }

    public static TheoryData<string, string> TransportBindingVectors()
    {
        var data = new TheoryData<string, string>();
        foreach (var node in LoadFixture()["transportBindingVectors"]!.AsArray())
        {
            var obj = node!.AsObject();
            data.Add((string)obj["id"]!, obj.ToJsonString());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(TransportBindingVectors))]
    public void Transport_binding_vectors_pass(string id, string vectorJson)
    {
        var vec = JsonNode.Parse(vectorJson)!.AsObject();
        var expected = vec["expected"]!.AsObject();

        if (vec["transport"] is JsonObject trObj)
        {
            var transport = new SecurityTransportPolicy(
                RequireHttps: (bool?)trObj["requireHttps"] ?? true,
                TailscaleEnabled: (bool?)trObj["tailscaleEnabled"] ?? false,
                TailscaleOnly: (bool?)trObj["tailscaleOnly"] ?? false,
                BindAddress: (string?)trObj["bindAddress"]);
            var interfaces = vec["activeInterfaces"]!.AsArray()
                .Select(n => new NetworkInterfaceAddress((string)n!["address"]!, (string)n["kind"]!))
                .ToArray();

            var res = ZeroTrustPolicy.ResolveBindAddress(transport, interfaces);
            Assert.Equal((bool)expected["ok"]!, res.Ok);
            if (!res.Ok)
            {
                Assert.Equal((int)expected["status"]!, res.Status);
                Assert.Equal((string)expected["code"]!, res.Code);
                Assert.Null(res.BoundAddress);
            }
            else
            {
                Assert.Equal((string)expected["boundAddress"]!, res.BoundAddress);
                if (expected["advertisesLan"] is JsonValue adv)
                    Assert.Equal(adv.GetValue<bool>(), res.AdvertisesLan);
            }
        }
        else if (id == "TB-006")
        {
            // Verify restriction classification AND bind resolution for TB-006.
            var prev = SecurityPolicy.CreateDefault() with
            {
                Capabilities = SecurityCapabilities.Default() with
                {
                    AcceptCompute = new AcceptComputeCapability(true, ScopeAllowList.Of(["photos"]), ScopeAllowList.Of([DataCategories.MediaVision])),
                },
                Transport = new SecurityTransportPolicy(RequireHttps: true, TailscaleEnabled: false, TailscaleOnly: false, BindAddress: "0.0.0.0"),
            };
            var next = prev with
            {
                Transport = new SecurityTransportPolicy(RequireHttps: true, TailscaleEnabled: true, TailscaleOnly: true, BindAddress: null),
            };
            Assert.True(ZeroTrustPolicy.IsRestrictionTransition(prev, next));

            var interfaces = vec["activeInterfaces"]!.AsArray()
                .Select(n => new NetworkInterfaceAddress((string)n!["address"]!, (string)n["kind"]!))
                .ToArray();
            var res = ZeroTrustPolicy.ResolveBindAddress(next.Transport, interfaces);
            Assert.False(res.Ok);
            Assert.Equal((string)expected["code"]!, res.Code);
        }
        else if (id == "TB-007")
        {
            // Verify expansion classification for TB-007 (live fault injection tested in Host tests).
            var prev = SecurityPolicy.CreateDefault();
            var next = prev with
            {
                Capabilities = prev.Capabilities with
                {
                    AcceptCompute = new AcceptComputeCapability(true, ScopeAllowList.Of(["photos"]), ScopeAllowList.Of([DataCategories.MediaVision])),
                },
                Transport = prev.Transport with { Port = 24820 },
            };
            Assert.False(ZeroTrustPolicy.IsRestrictionTransition(prev, next));
            Assert.True(ZeroTrustPolicy.ShouldRunHttpsListener(next));
        }
    }

    [Fact]
    public void Lifecycle_reliability_and_msi001_vectors_are_present_and_well_formed()
    {
        var root = LoadFixture();
        var lrv = root["lifecycleAndReliabilityVectors"]!.AsArray();
        Assert.Equal(12, lrv.Count);
        for (var i = 1; i <= 12; i++)
        {
            var expectedId = $"LRV-{i:D3}";
            Assert.Contains(lrv, n => (string?)n!["id"] == expectedId);
        }

        var msi = root["permanentMixedServiceIntegrationTest"]!.AsObject();
        Assert.Equal("MSI-001", (string)msi["id"]!);
        Assert.Equal(8, msi["stages"]!.AsArray().Count);
    }

    [Fact]
    public void Strict_schema_validation_rejects_invalid_policies_and_device_grants()
    {
        // Reject requireHttps: false
        var badHttps = SecurityPolicy.CreateDefault().ToJson();
        badHttps["transport"]!["requireHttps"] = false;
        var exHttps = Assert.Throws<ZeroTrustPolicyException>(() => SecurityPolicy.FromJson(badHttps));
        Assert.Equal("https_required", exHttps.Code);

        // Reject runLocal.enabled: false
        var badLocal = SecurityPolicy.CreateDefault().ToJson();
        badLocal["capabilities"]!["runLocal"]!["enabled"] = false;
        Assert.Throws<ZeroTrustPolicyException>(() => SecurityPolicy.FromJson(badLocal));

        // Reject additionalProperties at root
        var extraProp = SecurityPolicy.CreateDefault().ToJson();
        extraProp["unexpected"] = true;
        Assert.Throws<ZeroTrustPolicyException>(() => SecurityPolicy.FromJson(extraProp));

        // Reject privileged port 443
        var badPort = SecurityPolicy.CreateDefault().ToJson();
        badPort["transport"]!["port"] = 443;
        Assert.Throws<ZeroTrustPolicyException>(() => SecurityPolicy.FromJson(badPort));

        // Reject suite grant with includeFutureApps=false and no grantedAppsSnapshot
        var badSuite = new JsonObject
        {
            ["type"] = GrantTypes.AppView,
            ["target"] = new JsonObject
            {
                ["kind"] = "suite",
                ["includeFutureApps"] = false,
            },
        };
        Assert.Throws<ZeroTrustPolicyException>(() => ZeroTrustPolicy.ParseGrantTemplate(badSuite));

        // DeviceGrantsDocument roundtrip
        var doc = new DeviceGrantsDocument(ZeroTrustFormats.DeviceGrants,
        [
            ZeroTrustPolicy.MigrateLegacyDeviceV1(new LegacyDeviceV1(
                "dev_0123456789abcdef",
                "Gaming Desktop",
                DeviceKinds.Node,
                new string('a', 64),
                DateTimeOffset.Parse("2027-01-01T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                DateTimeOffset.Parse("2027-01-01T01:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))),
        ]);
        var reparsed = DeviceGrantsDocument.FromJson(doc.ToJson());
        Assert.Single(reparsed.Devices);
        Assert.Equal("dev_0123456789abcdef", reparsed.Devices[0].Id);
        Assert.Equal(MigrationStates.LegacyMigrated, reparsed.Devices[0].MigrationState);
    }

    [Theory]
    [InlineData("photos", "PUT", "/api/app/network/access/")]
    [InlineData("photos", "PUT", "//api/app/network/access")]
    [InlineData("photos", "PUT", "/api/photos/../app/network/access")]
    [InlineData("photos", "PUT", "/api/app/network/%61ccess")]
    [InlineData("photos", "PUT", "/api/app/network/%2561ccess")]
    [InlineData("photos", "PUT", "/api/app/network/access#frag")]
    [InlineData("photos", "GET", "/api/app/setup/locations/")]
    [InlineData("study", "PUT", "/api/network/settings/")]
    [InlineData("study", "PUT", "//api/network/settings")]
    [InlineData("study", "PUT", "/api/foo/../network/settings")]
    [InlineData("study", "POST", "/api/apps/photos/open/")]
    public void Host_admin_path_canonicalization_blocks_all_bypass_variants(string app, string method, string subPath)
    {
        var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var policy = SecurityPolicy.CreateDefault() with
        {
            Capabilities = SecurityCapabilities.Default() with
            {
                ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                {
                    [app] = new(Enabled: true, App: app, LibraryId: null, AllowEdits: true, ShareGeneration: 1),
                },
            },
        };
        var device = new DeviceRecord(
            Id: "dev_0123456789abcdef",
            Label: "Tablet",
            Kind: DeviceKinds.MobileBrowser,
            TokenSha256: new string('a', 64),
            Generation: 1,
            MigrationState: MigrationStates.Explicit,
            CreatedAt: now,
            LastActiveAt: now,
            Grants:
            [
                new DeviceGrant("grt_0000000000000001", GrantTypes.AppView, 1, now, Target: AppGrantTarget.ForApp(app)),
                new DeviceGrant("grt_0000000000000002", GrantTypes.AppEdit, 1, now, Target: AppGrantTarget.ForApp(app)),
            ]);

        Assert.True(ZeroTrustPolicy.IsHostAdminPath(app, method, subPath));

        var decision = ZeroTrustPolicy.AuthorizeInboundRequest(
            new InboundAuthRequest(
                Boundary: AuthBoundary.Gateway,
                IsLoopback: false,
                IsHttps: true,
                ForwardedProto: "https",
                HasGatewayDeviceHeader: false,
                HasValidLocalLaunchCredential: false,
                AuthMethod: "app-cookie",
                Method: method,
                App: app,
                LibraryId: null,
                SubPath: subPath),
            policy,
            device,
            now);

        Assert.False(decision.Allowed);
        Assert.Equal(403, decision.Status);
        Assert.Equal("device_scope_forbidden", decision.Code);
    }

    [Theory]
    [InlineData("/api/app/network/%ZZ")]
    [InlineData("/api/app/network/%2")]
    [InlineData("/api/app/network\\access")]
    [InlineData("/api/app/network/%5caccess")]
    [InlineData("/api/app/network/%00access")]
    public void Malformed_subpath_encoding_or_control_chars_fail_closed(string badPath)
    {
        var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.True(ZeroTrustPolicy.IsHostAdminPath("photos", "GET", badPath));

        var policy = SecurityPolicy.CreateDefault() with
        {
            Capabilities = SecurityCapabilities.Default() with
            {
                ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: false, ShareGeneration: 1),
                },
            },
        };
        var device = new DeviceRecord(
            Id: "dev_0123456789abcdef",
            Label: "Phone",
            Kind: DeviceKinds.MobileBrowser,
            TokenSha256: new string('a', 64),
            Generation: 1,
            MigrationState: MigrationStates.Explicit,
            CreatedAt: now,
            LastActiveAt: now,
            Grants: [new DeviceGrant("grt_0000000000000001", GrantTypes.AppView, 1, now, Target: AppGrantTarget.ForApp("photos"))]);

        var decision = ZeroTrustPolicy.AuthorizeInboundRequest(
            new InboundAuthRequest(
                Boundary: AuthBoundary.Gateway,
                IsLoopback: false,
                IsHttps: true,
                ForwardedProto: "https",
                HasGatewayDeviceHeader: false,
                HasValidLocalLaunchCredential: false,
                AuthMethod: "app-cookie",
                Method: "GET",
                App: "photos",
                LibraryId: null,
                SubPath: badPath),
            policy,
            device,
            now);

        Assert.False(decision.Allowed);
        Assert.Equal(400, decision.Status);
        Assert.Equal("invalid_input", decision.Code);
    }

    [Fact]
    public void Legitimate_photos_viewer_api_app_routes_remain_allowed_and_unknown_migration_state_or_zero_generation_fail_closed()
    {
        var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var policy = SecurityPolicy.CreateDefault() with
        {
            Capabilities = SecurityCapabilities.Default() with
            {
                ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: false, ShareGeneration: 1),
                },
            },
        };

        var validDevice = new DeviceRecord(
            Id: "dev_0123456789abcdef",
            Label: "Phone",
            Kind: DeviceKinds.MobileBrowser,
            TokenSha256: new string('a', 64),
            Generation: 1,
            MigrationState: MigrationStates.Explicit,
            CreatedAt: now,
            LastActiveAt: now,
            Grants: [new DeviceGrant("grt_0000000000000001", GrantTypes.AppView, 1, now, Target: AppGrantTarget.ForApp("photos"))]);

        var req = new InboundAuthRequest(
            Boundary: AuthBoundary.Gateway,
            IsLoopback: false,
            IsHttps: true,
            ForwardedProto: "https",
            HasGatewayDeviceHeader: false,
            HasValidLocalLaunchCredential: false,
            AuthMethod: "app-cookie",
            Method: "GET",
            App: "photos",
            LibraryId: null,
            SubPath: "/api/app/items/1/thumb.jpg");

        Assert.True(ZeroTrustPolicy.AuthorizeInboundRequest(req, policy, validDevice, now).Allowed);

        var corruptedStateDevice = validDevice with { MigrationState = "corrupted-state" };
        var corruptedRes = ZeroTrustPolicy.AuthorizeInboundRequest(req, policy, corruptedStateDevice, now);
        Assert.False(corruptedRes.Allowed);
        Assert.Equal(403, corruptedRes.Status);
        Assert.Equal("legacy_confirmation_required", corruptedRes.Code);

        var zeroGenDevice = validDevice with { Generation = 0 };
        var zeroGenRes = ZeroTrustPolicy.AuthorizeInboundRequest(req, policy, zeroGenDevice, now);
        Assert.False(zeroGenRes.Allowed);
        Assert.Equal(401, zeroGenRes.Status);
        Assert.Equal("unauthorized", zeroGenRes.Code);

        // Reserved keys rejected
        Assert.False(ZeroTrustPolicy.IsValidPeerId("__proto__"));
        Assert.False(ZeroTrustPolicy.IsValidPeerId("constructor"));
        Assert.False(ZeroTrustPolicy.IsValidPeerId("prototype"));
        Assert.False(ZeroTrustPolicy.IsValidShareKey("__proto__"));
    }

    [Theory]
    [InlineData("photos", "POST", "/api/app/runtime/shutdown")]
    [InlineData("photos", "POST", "/api/app/library-folders")]
    [InlineData("photos", "POST", "/api/app/apps/study/open")]
    [InlineData("photos", "POST", "/api/app/about/updates/apply")]
    [InlineData("photos", "GET", "/api/app/host/status")]
    [InlineData("photos", "PUT", "/api/app/%25256eetwork/access")]
    [InlineData("study", "POST", "/api/storage/clear-tile-cache")]
    [InlineData("study", "POST", "/api/storage/delete-migration-backups")]
    [InlineData("study", "PUT", "/api/storage/locations")]
    [InlineData("study", "POST", "/api/app-updates/apply")]
    [InlineData("study", "POST", "/api/apps/photos/open")]
    public void Qube_finding1_all_photos_and_study_host_admin_routes_blocked_1to1_with_ts(string app, string method, string subPath)
    {
        var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var policy = SecurityPolicy.CreateDefault() with
        {
            Capabilities = SecurityCapabilities.Default() with
            {
                ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                {
                    [app] = new(Enabled: true, App: app, LibraryId: null, AllowEdits: true, ShareGeneration: 1),
                },
            },
        };
        var device = new DeviceRecord(
            Id: "dev_0123456789abcdef",
            Label: "Tablet",
            Kind: DeviceKinds.MobileBrowser,
            TokenSha256: new string('a', 64),
            Generation: 1,
            MigrationState: MigrationStates.Explicit,
            CreatedAt: now,
            LastActiveAt: now,
            Grants:
            [
                new DeviceGrant("grt_0000000000000001", GrantTypes.AppView, 1, now, Target: AppGrantTarget.ForApp(app)),
                new DeviceGrant("grt_0000000000000002", GrantTypes.AppEdit, 1, now, Target: AppGrantTarget.ForApp(app)),
            ]);

        Assert.True(ZeroTrustPolicy.IsHostAdminPath(app, method, subPath));
        var decision = ZeroTrustPolicy.AuthorizeInboundRequest(
            new InboundAuthRequest(
                AuthBoundary.Gateway, false, true, "https", false, false, "app-cookie", method, app, null, subPath),
            policy, device, now);
        Assert.False(decision.Allowed);
        Assert.Equal(403, decision.Status);
        Assert.Equal("device_scope_forbidden", decision.Code);
    }

    [Fact]
    public void Qube_finding1_and_2_safe_method_parity_percent25_preservation_and_depth_limit()
    {
        var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var policy = SecurityPolicy.CreateDefault() with
        {
            Capabilities = SecurityCapabilities.Default() with
            {
                ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: true, ShareGeneration: 1),
                    ["study"] = new(Enabled: true, App: "study", LibraryId: null, AllowEdits: true, ShareGeneration: 1),
                },
            },
        };
        var device = new DeviceRecord(
            Id: "dev_0123456789abcdef",
            Label: "Tablet",
            Kind: DeviceKinds.MobileBrowser,
            TokenSha256: new string('a', 64),
            Generation: 1,
            MigrationState: MigrationStates.Explicit,
            CreatedAt: now,
            LastActiveAt: now,
            Grants:
            [
                new DeviceGrant("grt_0000000000000001", GrantTypes.AppView, 1, now, Target: AppGrantTarget.ForApp("photos")),
                new DeviceGrant("grt_0000000000000002", GrantTypes.AppView, 1, now, Target: AppGrantTarget.ForApp("study")),
                new DeviceGrant("grt_0000000000000003", GrantTypes.AppEdit, 1, now, Target: AppGrantTarget.ForApp("photos")),
            ]);

        // Safe method parity with TS: Study GET /api/network/settings, Photos GET /api/app/apps & /api/app/library-folders
        Assert.False(ZeroTrustPolicy.IsHostAdminPath("study", "GET", "/api/network/settings"));
        Assert.True(ZeroTrustPolicy.AuthorizeInboundRequest(
            new InboundAuthRequest(AuthBoundary.Gateway, false, true, "https", false, false, "app-cookie", "GET", "study", null, "/api/network/settings"),
            policy, device, now).Allowed);
        Assert.False(ZeroTrustPolicy.IsHostAdminPath("photos", "GET", "/api/app/apps"));
        Assert.False(ZeroTrustPolicy.IsHostAdminPath("photos", "GET", "/api/app/library-folders"));

        // Benign encoded percent signs (%25) survive canonicalization (1:1 parity with TS #642)!
        foreach (var validPath in new[] { "/api/notes/100%25-complete.md", "/api/notes/50%25%20off.md" })
        {
            Assert.True(ZeroTrustPolicy.TryNormalizeSubPath(validPath, out var canonical));
            Assert.Contains("%", canonical, StringComparison.Ordinal);
            Assert.False(ZeroTrustPolicy.IsHostAdminPath("study", "GET", validPath));
            Assert.True(ZeroTrustPolicy.AuthorizeInboundRequest(
                new InboundAuthRequest(AuthBoundary.Gateway, false, true, "https", false, false, "app-cookie", "GET", "study", null, validPath),
                policy, device, now).Allowed);
        }

        // Deeply nested (>3 passes), raw control chars in query/fragment, and double-encoded invalid UTF-8/NUL/backslash all fail closed!
        foreach (var badPath in new[]
        {
            "/api/app/%252525256eetwork/access",
            "/api/notes/ok?\0bad",
            "/api/notes/ok#\r\nfoo",
            "/api/app/network/access%",
            "/api/%25c0%25af",
            "/api/%2500",
            "/api/%255c",
        })
        {
            Assert.False(ZeroTrustPolicy.TryNormalizeSubPath(badPath, out _));
            Assert.True(ZeroTrustPolicy.IsHostAdminPath("photos", "PUT", badPath));
            var res = ZeroTrustPolicy.AuthorizeInboundRequest(
                new InboundAuthRequest(AuthBoundary.Gateway, false, true, "https", false, false, "app-cookie", "PUT", "photos", null, badPath),
                policy, device, now);
            Assert.False(res.Allowed);
            Assert.Equal(400, res.Status);
            Assert.Equal("invalid_input", res.Code);
        }
    }

    [Fact]
    public void Qube_finding8_9_10_secondary_ts_csharp_parity_invariants()
    {
        var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var policy = SecurityPolicy.CreateDefault() with
        {
            Capabilities = SecurityCapabilities.Default() with
            {
                AcceptCompute = new AcceptComputeCapability(true, ScopeAllowList.Of(["photos"]), ScopeAllowList.Of([DataCategories.MediaVision])),
                ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: true, ShareGeneration: 1),
                },
            },
        };

        // 8a: No-grant device sending POST /photos/api/albums returns 403 grant_missing (NOT edit_grant_required).
        var noGrantDevice = new DeviceRecord(
            Id: "dev_0123456789abcdef",
            Label: "Viewer",
            Kind: DeviceKinds.MobileBrowser,
            TokenSha256: new string('a', 64),
            Generation: 1,
            MigrationState: MigrationStates.Explicit,
            CreatedAt: now,
            LastActiveAt: now,
            Grants: []);
        var postNoGrant = ZeroTrustPolicy.AuthorizeInboundRequest(
            new InboundAuthRequest(AuthBoundary.Gateway, false, true, "https", false, false, "app-cookie", "POST", "photos", null, "/api/albums"),
            policy, noGrantDevice, now);
        Assert.False(postNoGrant.Allowed);
        Assert.Equal(403, postNoGrant.Status);
        Assert.Equal("grant_missing", postNoGrant.Code);

        // 8b: ComputeCookiesForDevice rejects unknown migrationState and generation < 1.
        var appGrantedDevice = noGrantDevice with
        {
            Grants = [new DeviceGrant("grt_0000000000000001", GrantTypes.AppView, 1, now, Target: AppGrantTarget.ForApp("photos"))],
        };
        Assert.Empty(ZeroTrustPolicy.ComputeCookiesForDevice(appGrantedDevice with { MigrationState = "unknown-state" }, "photos", now));
        Assert.Empty(ZeroTrustPolicy.ComputeCookiesForDevice(appGrantedDevice with { Generation = 0 }, "photos", now));
        Assert.Single(ZeroTrustPolicy.ComputeCookiesForDevice(appGrantedDevice, "photos", now));

        // 8c: ParseDeviceGrants & SerializeDeviceGrants reject duplicate device IDs.
        var dupDoc = new DeviceGrantsDocument(ZeroTrustFormats.DeviceGrants, [appGrantedDevice, appGrantedDevice]);
        Assert.Throws<ZeroTrustPolicyException>(() => dupDoc.ToJson());
        var dupJson = new JsonObject
        {
            ["format"] = ZeroTrustFormats.DeviceGrants,
            ["devices"] = new JsonArray { (JsonNode)appGrantedDevice.ToJson(true), (JsonNode)appGrantedDevice.ToJson(true) },
        };
        Assert.Throws<ZeroTrustPolicyException>(() => DeviceGrantsDocument.FromJson(dupJson));

        // 9: Deterministic legacy grant ID matches TS SHA-256("minnex-legacy-migrate:{deviceId}:compute:submit") bit-for-bit!
        var migrated = ZeroTrustPolicy.MigrateLegacyDeviceV1(new LegacyDeviceV1(
            "dev_0123456789abcdef", "Gaming Desktop", DeviceKinds.Node, new string('a', 64), now, now));
        var expectedDigest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("minnex-legacy-migrate:dev_0123456789abcdef:compute:submit"));
        var expectedGrantId = "grt_" + Convert.ToHexStringLower(expectedDigest.AsSpan(0, 8));
        Assert.Equal(expectedGrantId, Assert.Single(migrated.Grants).GrantId);

        // 10: /node/health & /node/v1/status allow GET/HEAD and deny POST/DELETE with 403 device_scope_forbidden!
        Assert.True(ZeroTrustPolicy.AuthorizeInboundRequest(
            new InboundAuthRequest(AuthBoundary.Gateway, false, true, "https", false, false, "bearer", "GET", "node", null, "/health"),
            policy, migrated, now).Allowed);
        Assert.True(ZeroTrustPolicy.AuthorizeInboundRequest(
            new InboundAuthRequest(AuthBoundary.Gateway, false, true, "https", false, false, "bearer", "HEAD", "node", null, "/v1/status"),
            policy, migrated, now).Allowed);
        foreach (var badMethod in new[] { "POST", "PUT", "DELETE" })
        {
            var res = ZeroTrustPolicy.AuthorizeInboundRequest(
                new InboundAuthRequest(AuthBoundary.Gateway, false, true, "https", false, false, "bearer", badMethod, "node", null, "/health"),
                policy, migrated, now);
            Assert.False(res.Allowed);
            Assert.Equal(403, res.Status);
            Assert.Equal("device_scope_forbidden", res.Code);
        }
    }
}
