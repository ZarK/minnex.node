using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Storage.Tests;

/// <summary>
/// Unit tests for <see cref="ZeroTrustPolicy.ApplyPatch"/> verifying scoped merges, monotonic generations,
/// <c>expectedPolicyVersion</c> optimistic concurrency (<c>409 policy_version_conflict</c>), and fail-closed
/// unknown-key and schema validation (<c>400</c>).
/// </summary>
public sealed class ZeroTrustPolicyPatchTests
{
    static SecurityPolicy SeedPolicy() => new(
        Format: ZeroTrustFormats.SecurityPolicy,
        PolicyVersion: 3,
        Capabilities: new SecurityCapabilities(
            RunLocal: new RunLocalCapability(true),
            SendCompute: new SendComputeCapability(true, [DataCategories.HealthMedical, DataCategories.Financial]),
            AcceptCompute: new AcceptComputeCapability(
                true,
                ScopeAllowList.Of(["photos"]),
                ScopeAllowList.Of([DataCategories.MediaVision])),
            ShareApps: new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
            {
                ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: false, ShareGeneration: 2),
                ["study:lib_1"] = new(Enabled: true, App: "study", LibraryId: "lib_1", AllowEdits: true, ShareGeneration: 4),
            },
            AllowRemoteAdmin: new AllowRemoteAdminCapability(true)),
        Transport: new SecurityTransportPolicy(
            RequireHttps: true,
            TailscaleEnabled: true,
            TailscaleOnly: false,
            BindAddress: "127.0.0.1",
            Port: 28443,
            TlsCertPath: "/etc/minnex/cert.pem",
            TlsKeyPath: "/etc/minnex/key.pem"),
        OutboundPeers: new Dictionary<string, OutboundPeerPolicy>(StringComparer.Ordinal)
        {
            ["peer_alpha"] = new(
                PeerId: "peer_alpha",
                Label: "Studio GPU",
                Enabled: true,
                AllowedApps: ScopeAllowList.Of(["photos"]),
                AllowedDataCategories: ScopeAllowList.Of([DataCategories.MediaVision]),
                DeniedDataCategories: [DataCategories.PersonalNotes],
                PeerGeneration: 5),
        });

    [Fact]
    public void ApplyPatch_shareApps_upserts_toggles_and_removes_without_touching_sibling_shares()
    {
        var current = SeedPolicy();

        // Disable "photos" without specifying shareGeneration and add "notes" -> "study:lib_1" remains untouched!
        var patch1 = JsonNode.Parse("""
        {
          "expectedPolicyVersion": 3,
          "capabilities": {
            "shareApps": {
              "photos": {
                "enabled": false,
                "app": "photos",
                "allowEdits": false
              },
              "notes": {
                "enabled": true,
                "app": "notes",
                "allowEdits": true
              }
            }
          }
        }
        """)!.AsObject();

        var after1 = ZeroTrustPolicy.ApplyPatch(current, patch1);
        Assert.Equal(4, after1.PolicyVersion);
        Assert.Equal(3, after1.Capabilities.ShareApps["photos"].ShareGeneration); // auto-bumped 2 -> 3 on Enabled change
        Assert.False(after1.Capabilities.ShareApps["photos"].Enabled);
        Assert.Equal(current.Capabilities.ShareApps["study:lib_1"], after1.Capabilities.ShareApps["study:lib_1"]);
        Assert.True(after1.Capabilities.ShareApps["notes"].Enabled);
        Assert.Equal(1, after1.Capabilities.ShareApps["notes"].ShareGeneration);

        // Idempotent re-patch with shareGeneration: 1 never regresses ShareGeneration below existing 3.
        var patchIdempotent = JsonNode.Parse("""
        {
          "capabilities": {
            "shareApps": {
              "photos": {
                "enabled": false,
                "app": "photos",
                "allowEdits": false,
                "shareGeneration": 1
              }
            }
          }
        }
        """)!.AsObject();
        var afterIdempotent = ZeroTrustPolicy.ApplyPatch(after1, patchIdempotent);
        Assert.Equal(5, afterIdempotent.PolicyVersion);
        Assert.Equal(3, afterIdempotent.Capabilities.ShareApps["photos"].ShareGeneration);

        // Null removes "notes" cleanly while keeping "photos" and "study:lib_1".
        var patchRemove = JsonNode.Parse("""
        {
          "capabilities": {
            "shareApps": {
              "notes": null
            }
          }
        }
        """)!.AsObject();
        var afterRemove = ZeroTrustPolicy.ApplyPatch(afterIdempotent, patchRemove);
        Assert.Equal(6, afterRemove.PolicyVersion);
        Assert.False(afterRemove.Capabilities.ShareApps.ContainsKey("notes"));
        Assert.True(afterRemove.Capabilities.ShareApps.ContainsKey("photos"));
        Assert.True(afterRemove.Capabilities.ShareApps.ContainsKey("study:lib_1"));
    }

    [Fact]
    public void ApplyPatch_scoped_acceptCompute_leaves_shareApps_sendCompute_and_allowRemoteAdmin_untouched()
    {
        var current = SeedPolicy();
        var patch = JsonNode.Parse("""
        {
          "capabilities": {
            "acceptCompute": {
              "enabled": false
            }
          }
        }
        """)!.AsObject();

        var updated = ZeroTrustPolicy.ApplyPatch(current, patch);
        Assert.Equal(4, updated.PolicyVersion);
        Assert.False(updated.Capabilities.AcceptCompute.Enabled);
        Assert.Equal(current.Capabilities.AcceptCompute.AllowedApps, updated.Capabilities.AcceptCompute.AllowedApps);
        Assert.Equal(current.Capabilities.AcceptCompute.AllowedDataCategories, updated.Capabilities.AcceptCompute.AllowedDataCategories);
        Assert.Equal(current.Capabilities.SendCompute, updated.Capabilities.SendCompute);
        Assert.Equal(current.Capabilities.AllowRemoteAdmin, updated.Capabilities.AllowRemoteAdmin);
        Assert.Equal(current.Capabilities.ShareApps.Count, updated.Capabilities.ShareApps.Count);
        Assert.Equal(current.Capabilities.ShareApps["photos"], updated.Capabilities.ShareApps["photos"]);
        Assert.Equal(current.Capabilities.ShareApps["study:lib_1"], updated.Capabilities.ShareApps["study:lib_1"]);
        Assert.Equal(current.Transport, updated.Transport);
        Assert.Equal(current.OutboundPeers["peer_alpha"], updated.OutboundPeers["peer_alpha"]);
    }

    [Fact]
    public void ApplyPatch_transport_and_outboundPeers_preserve_omitted_and_clear_explicit_nulls()
    {
        var current = SeedPolicy();

        // Clear bindAddress and port via explicit null while omitting tlsCertPath/tlsKeyPath/tailscaleEnabled;
        // update peer_alpha permissions (omitting peerGeneration -> bumps 5 -> 6) and add peer_beta, then remove peer_alpha.
        var patch1 = JsonNode.Parse("""
        {
          "transport": {
            "bindAddress": null,
            "port": null,
            "tailscaleOnly": true
          },
          "outboundPeers": {
            "peer_alpha": {
              "peerId": "peer_alpha",
              "label": "Studio GPU",
              "enabled": false,
              "allowedApps": ["photos"],
              "allowedDataCategories": ["media_vision"]
            },
            "peer_beta": {
              "peerId": "peer_beta",
              "label": "Home NAS",
              "enabled": true,
              "allowedApps": "*",
              "allowedDataCategories": ["public_corpus"]
            }
          },
          "computerName": "Research Workstation"
        }
        """)!.AsObject();

        var after1 = ZeroTrustPolicy.ApplyPatch(current, patch1);
        Assert.Null(after1.Transport.BindAddress);
        Assert.Null(after1.Transport.Port);
        Assert.True(after1.Transport.TailscaleOnly);
        Assert.True(after1.Transport.TailscaleEnabled); // preserved
        Assert.Equal("/etc/minnex/cert.pem", after1.Transport.TlsCertPath); // preserved
        Assert.Equal("/etc/minnex/key.pem", after1.Transport.TlsKeyPath); // preserved
        Assert.Equal(6, after1.OutboundPeers["peer_alpha"].PeerGeneration);
        Assert.False(after1.OutboundPeers["peer_alpha"].Enabled);
        Assert.Equal(1, after1.OutboundPeers["peer_beta"].PeerGeneration);

        // Label-only update on peer_beta does not bump peerGeneration; null on peer_alpha removes peer_alpha.
        var patch2 = JsonNode.Parse("""
        {
          "outboundPeers": {
            "peer_alpha": null,
            "peer_beta": {
              "peerId": "peer_beta",
              "label": "Home NAS Renamed",
              "enabled": true,
              "allowedApps": "*",
              "allowedDataCategories": ["public_corpus"]
            }
          }
        }
        """)!.AsObject();

        var after2 = ZeroTrustPolicy.ApplyPatch(after1, patch2);
        Assert.False(after2.OutboundPeers.ContainsKey("peer_alpha"));
        Assert.Equal("Home NAS Renamed", after2.OutboundPeers["peer_beta"].Label);
        Assert.Equal(1, after2.OutboundPeers["peer_beta"].PeerGeneration);
    }

    [Fact]
    public void ApplyPatch_expectedPolicyVersion_mismatch_throws_409_even_when_stale_patch_conflicts_cross_field()
    {
        var v3 = SeedPolicy(); // PolicyVersion == 3, both tlsCertPath and tlsKeyPath set

        // Another writer clears both TLS paths first -> PolicyVersion becomes 4.
        var v4 = ZeroTrustPolicy.ApplyPatch(v3, JsonNode.Parse("""
        {
          "transport": {
            "tlsCertPath": null,
            "tlsKeyPath": null
          }
        }
        """)!.AsObject());
        Assert.Equal(4, v4.PolicyVersion);
        Assert.Null(v4.Transport.TlsCertPath);
        Assert.Null(v4.Transport.TlsKeyPath);

        // Stale writer built against v3 updates only tlsKeyPath with expectedPolicyVersion: 3.
        // Merged onto v4, tlsCertPath would be null while tlsKeyPath is non-null, so expectedPolicyVersion
        // MUST be checked first and report 409 policy_version_conflict (retryable) rather than 400 invalid_policy!
        var staleCrossFieldPatch = JsonNode.Parse("""
        {
          "expectedPolicyVersion": 3,
          "transport": {
            "tlsKeyPath": "/etc/minnex/rotated-key.pem"
          }
        }
        """)!.AsObject();

        var ex = Assert.Throws<ZeroTrustPolicyException>(() => ZeroTrustPolicy.ApplyPatch(v4, staleCrossFieldPatch));
        Assert.Equal(409, ex.Status);
        Assert.Equal("policy_version_conflict", ex.Code);
        Assert.Equal("expectedPolicyVersion", ex.Field);
        Assert.Null(v4.Transport.TlsKeyPath);
        Assert.Equal(4, v4.PolicyVersion);
    }

    [Fact]
    public void ApplyPatch_with_generation_floors_advances_generations_across_remove_and_readd()
    {
        var current = SeedPolicy(); // photos: ShareGeneration 2, peer_alpha: PeerGeneration 5
        var shareFloors = new Dictionary<string, long>(StringComparer.Ordinal) { ["photos"] = 2 };
        var peerFloors = new Dictionary<string, long>(StringComparer.Ordinal) { ["peer_alpha"] = 5 };

        var removed = ZeroTrustPolicy.ApplyPatch(
            current,
            JsonNode.Parse("""
            {
              "capabilities": { "shareApps": { "photos": null } },
              "outboundPeers": { "peer_alpha": null }
            }
            """)!.AsObject(),
            shareFloors,
            peerFloors);
        Assert.False(removed.Capabilities.ShareApps.ContainsKey("photos"));
        Assert.False(removed.OutboundPeers.ContainsKey("peer_alpha"));

        var readded = ZeroTrustPolicy.ApplyPatch(
            removed,
            JsonNode.Parse("""
            {
              "capabilities": {
                "shareApps": {
                  "photos": { "enabled": true, "app": "photos", "allowEdits": false }
                }
              },
              "outboundPeers": {
                "peer_alpha": {
                  "peerId": "peer_alpha",
                  "label": "Studio GPU",
                  "enabled": true,
                  "allowedApps": ["photos"],
                  "allowedDataCategories": ["media_vision"]
                }
              }
            }
            """)!.AsObject(),
            shareFloors,
            peerFloors);

        Assert.Equal(3, readded.Capabilities.ShareApps["photos"].ShareGeneration);
        Assert.Equal(6, readded.OutboundPeers["peer_alpha"].PeerGeneration);
    }

    [Theory]
    [InlineData("""{"unknownRoot":true}""", 400, "invalid_policy")]
    [InlineData("""{"policyVersion":3}""", 400, "invalid_policy")]
    [InlineData("""{"format":"minnex.security-policy/1"}""", 400, "invalid_policy")]
    [InlineData("""{"expectedPolicyVersion":0}""", 400, "invalid_policy")]
    [InlineData("""{"expectedPolicyVersion":"3"}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":null}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"runLocal":{"enabled":false}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"extraCap":{}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"acceptCompute":{"unknownField":1}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"sendCompute":{"unknownField":1}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"allowRemoteAdmin":{}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"allowRemoteAdmin":{"enabled":true,"extra":1}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"shareApps":{"__proto__":null}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"shareApps":{"photos":{"enabled":true,"app":"photos","allowEdits":false,"unknown":1}}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"shareApps":{"photos":{"enabled":true,"app":"photos","allowEdits":false,"shareGeneration":0}}}}""", 400, "invalid_policy")]
    [InlineData("""{"capabilities":{"shareApps":{"photos":{"enabled":true,"app":"photos","allowEdits":false,"shareGeneration":9223372036854775807}}}}""", 400, "invalid_policy")]
    [InlineData("""{"transport":{"requireHttps":false}}""", 400, "https_required")]
    [InlineData("""{"transport":{"unknownTransportKey":true}}""", 400, "invalid_policy")]
    [InlineData("""{"transport":{"tlsCertPath":null}}""", 400, "invalid_policy")]
    [InlineData("""{"outboundPeers":{"__proto__":null}}""", 400, "invalid_policy")]
    [InlineData("""{"outboundPeers":{"peer_alpha":{"peerId":"peer_alpha","label":"X","enabled":true,"allowedApps":"*","allowedDataCategories":"*","extra":1}}}""", 400, "invalid_policy")]
    [InlineData("""{"outboundPeers":{"peer_alpha":{"peerId":"peer_alpha","label":"X","enabled":true,"allowedApps":"*","allowedDataCategories":"*","peerGeneration":9223372036854775807}}}""", 400, "invalid_policy")]
    [InlineData("""{"computerName":"   "}""", 400, "invalid_policy")]
    public void ApplyPatch_rejects_unknown_keys_invalid_types_and_requireHttps_false_fail_closed(
        string patchJson,
        int expectedStatus,
        string expectedCode)
    {
        var current = SeedPolicy();
        var patch = JsonNode.Parse(patchJson)!.AsObject();

        var ex = Assert.Throws<ZeroTrustPolicyException>(() => ZeroTrustPolicy.ApplyPatch(current, patch));
        Assert.Equal(expectedStatus, ex.Status);
        Assert.Equal(expectedCode, ex.Code);
    }
}
