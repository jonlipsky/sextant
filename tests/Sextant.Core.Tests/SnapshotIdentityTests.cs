using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Sextant.Core;

namespace Sextant.Core.Tests;

/// <summary>
/// Issue #47 regression: an OVERLAY snapshot and a FULL-LOCAL fallback snapshot that indexed the same
/// dirty working tree (same commit, tree, versions, and working-tree delta) must NOT collide on
/// <see cref="SnapshotIdentity.Hash"/>. Before the fix the overlay/fallback discriminator was absent from
/// the identity, so the two hashed identically and a fallback request could be deduped onto an overlay
/// whose shared base rows may have been garbage-collected (a reader selecting the wrong, dangling
/// generation). The discriminator is folded in ONLY for a dirty tree, so a clean committed base's identity
/// is byte-identical to before the field existed (no mass rebuild).
/// </summary>
[TestClass]
public class SnapshotIdentityTests
{
    private static SnapshotIdentity Identity(string? delta, bool isOverlay) => new()
    {
        RepositoryRemoteUrl = "https://github.com/org/repo",
        CommitSha = "commit_abc",
        TreeSha = "tree_abc",
        SchemaVersion = 14,
        AnalyzerVersion = "1",
        ConfigHash = "cfg",
        ToolchainFingerprint = "tc",
        WorkingTreeDelta = delta,
        IsOverlay = isOverlay
    };

    [TestMethod]
    public void ToolchainFingerprint_PreservesFullV1Identity()
    {
        var canonical = $"v=1;os={RuntimeInformation.OSDescription};arch={RuntimeInformation.OSArchitecture};" +
            $"framework={RuntimeInformation.FrameworkDescription}";
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        Assert.AreEqual(expected, ToolchainFingerprint.Current);
        var otherBuild = ToolchainRuntime.Current with { OsDescription = RuntimeInformation.OSDescription + " other-build" };
        Assert.AreNotEqual(expected, otherBuild.Fingerprint());
    }

    [TestMethod]
    public void RebuildGeneration_IsOptionalDeterministicAndSeparatesPublishedData()
    {
        var original = Identity(null, false);
        Assert.AreEqual(original.Hash, (original with { RebuildGeneration = null }).Hash);
        var rebuilt = original with { RebuildGeneration = "operator-1" };
        Assert.AreNotEqual(original.Hash, rebuilt.Hash);
        Assert.AreEqual(rebuilt.Hash, (original with { RebuildGeneration = "operator-1" }).Hash);
        Assert.AreNotEqual(rebuilt.Hash, (original with { RebuildGeneration = "operator-2" }).Hash);
    }

    [TestMethod]
    public void DirtyOverlay_AndDirtyFallback_SameTree_HaveDistinctIdentities()
    {
        var overlay = Identity("delta_edit1", isOverlay: true);
        var fallback = Identity("delta_edit1", isOverlay: false);

        Assert.AreNotEqual(overlay.Hash, fallback.Hash,
            "an overlay and a full-local fallback over the same dirty tree must not share an identity (#47)");
    }

    [TestMethod]
    public void CleanBase_IdentityIsIndependentOfOverlayFlag()
    {
        // A clean committed base is never an overlay; the discriminator must NOT be folded in when the
        // tree is clean, so its hash is stable regardless of the (irrelevant) IsOverlay flag — this is
        // what keeps every previously-published base snapshot's identity byte-identical.
        var cleanFalse = Identity(delta: null, isOverlay: false);
        var cleanTrue = Identity(delta: null, isOverlay: true);

        Assert.AreEqual(cleanFalse.Hash, cleanTrue.Hash,
            "a clean base's identity must not depend on the overlay discriminator (byte-identical, no rebuild)");
    }

    [TestMethod]
    public void DirtyOverlay_IsDeterministic()
    {
        Assert.AreEqual(
            Identity("delta_x", isOverlay: true).Hash,
            Identity("delta_x", isOverlay: true).Hash,
            "the same overlay inputs must recompute the same identity (idempotent restart)");
    }

    [TestMethod]
    public void CapabilityFingerprint_FoldedOnlyWhenSet_LocalIdentityUnchanged()
    {
        // Phase 15 / CRITICAL 2: a null capability (local/single-node run) must leave the identity
        // byte-identical to before the field existed, while a non-null capability changes it.
        var withoutCapability = Identity(delta: null, isOverlay: false);
        var withCapability = withoutCapability with { CapabilityFingerprint = "cap-linux" };

        Assert.AreNotEqual(withoutCapability.Hash, withCapability.Hash,
            "a set capability fingerprint must change the identity (criterion 5 gate)");

        var nullCapabilityExplicit = withoutCapability with { CapabilityFingerprint = null };
        Assert.AreEqual(withoutCapability.Hash, nullCapabilityExplicit.Hash,
            "a null capability must not perturb the identity (local path unchanged)");
    }

    [TestMethod]
    public void DifferentCapabilities_ProduceDistinctIdentities()
    {
        var linuxBuilt = Identity(delta: null, isOverlay: false) with { CapabilityFingerprint = "cap-linux" };
        var windowsBuilt = Identity(delta: null, isOverlay: false) with { CapabilityFingerprint = "cap-windows" };

        Assert.AreNotEqual(linuxBuilt.Hash, windowsBuilt.Hash,
            "snapshots built under different worker capabilities must not share an identity");
    }

    [TestMethod]
    public void SdkPinPolicy_FoldedOnlyWhenSet_DefaultIdentityUnchanged()
    {
        // Issue #113: the default (override-on) policy and every local run leave the component null, so their
        // identity is byte-identical to before it existed. The pre-image below is the pre-#113 one, verbatim.
        var identity = Identity(delta: null, isOverlay: false) with { CapabilityFingerprint = "cap-linux" };
        const string preSdkPinPreImage =
            "v=1;repo=https://github.com/org/repo;commit=commit_abc;tree=tree_abc;schema=14;analyzer=1;config=cfg;" +
            "toolchain=tc;delta=;capability=cap-linux";
        var expected = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(preSdkPinPreImage)));

        Assert.AreEqual(expected, identity.Hash, "a null SDK-pin policy must not perturb the identity");
        Assert.AreEqual(expected, (identity with { SdkPinPolicy = null }).Hash);

        var strict = identity with { SdkPinPolicy = "strict" };
        Assert.AreNotEqual(identity.Hash, strict.Hash,
            "a snapshot built with the override disabled must never share an identity with an override-on one");
        Assert.AreEqual(strict.Hash, (identity with { SdkPinPolicy = "strict" }).Hash, "deterministic");
    }
}
