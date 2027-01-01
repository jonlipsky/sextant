using System.Text;
using Sextant.Core.Platform;
using Sextant.Service.Contributions;

namespace Sextant.Service.Tests;

/// <summary>
/// The content-addressed contribution wire container (Phase 16): deterministic framing, a stable content
/// address that changes iff the manifest or payload changes (the idempotency key for criterion 2), and the
/// size-limit / malformed-framing guards enforced BEFORE the payload is buffered whole.
/// </summary>
[TestClass]
public class ContributionArtifactTests
{
    private static ContributionManifest Manifest(string commit = "abc123", string capability = "linux-x64|net8.0") => new()
    {
        Tenant = "octo",
        RepositoryRemoteUrl = "https://github.com/octo/app",
        CommitSha = commit,
        SchemaVersion = 18,
        AnalyzerVersion = "1",
        CliVersion = "1.2.3",
        ToolchainFingerprint = "toolchain-abc",
        CapabilityFingerprint = capability,
        PayloadSnapshotIdentityHash = "payload-hash",
        Producer = "runner-1"
    };

    private static byte[] Payload(string content) => Encoding.UTF8.GetBytes(content);

    [TestMethod]
    public void Round_trips_through_bytes()
    {
        var original = ContributionArtifact.Create(Manifest(), Payload("payload-bytes"));

        var parsed = ContributionArtifact.ReadFrom(original.ToArray(), long.MaxValue);

        Assert.AreEqual(original.ContentAddress, parsed.ContentAddress);
        Assert.AreEqual(original.Manifest.CommitSha, parsed.Manifest.CommitSha);
        Assert.AreEqual(original.Manifest.ManifestHash, parsed.Manifest.ManifestHash);
        CollectionAssert.AreEqual(original.Payload.ToArray(), parsed.Payload.ToArray());
    }

    [TestMethod]
    public void Content_address_is_stable_for_identical_inputs()
    {
        var a = ContributionArtifact.Create(Manifest(), Payload("same"));
        var b = ContributionArtifact.Create(Manifest(), Payload("same"));
        Assert.AreEqual(a.ContentAddress, b.ContentAddress);
    }

    [TestMethod]
    public void Content_address_changes_when_manifest_changes()
    {
        var a = ContributionArtifact.Create(Manifest(commit: "aaa"), Payload("same"));
        var b = ContributionArtifact.Create(Manifest(commit: "bbb"), Payload("same"));
        Assert.AreNotEqual(a.ContentAddress, b.ContentAddress);
    }

    [TestMethod]
    public void Content_address_changes_when_payload_changes()
    {
        var a = ContributionArtifact.Create(Manifest(), Payload("one"));
        var b = ContributionArtifact.Create(Manifest(), Payload("two"));
        Assert.AreNotEqual(a.ContentAddress, b.ContentAddress);
    }

    [TestMethod]
    public void Oversized_artifact_is_rejected_before_parsing()
    {
        var bytes = ContributionArtifact.Create(Manifest(), Payload("some-larger-payload")).ToArray();
        Assert.ThrowsExactly<ContributionTooLargeException>(() => ContributionArtifact.ReadFrom(bytes, bytes.Length - 1));
    }

    [TestMethod]
    public void Bad_magic_is_a_format_error()
    {
        var bytes = Encoding.ASCII.GetBytes("NOTMAGIC and some trailing content here");
        Assert.ThrowsExactly<ContributionFormatException>(() => ContributionArtifact.ReadFrom(bytes, long.MaxValue));
    }

    [TestMethod]
    public void Truncated_manifest_length_is_a_format_error()
    {
        var bytes = ContributionArtifact.Create(Manifest(), Payload("payload")).ToArray();
        // Corrupt the big-endian manifest length (offset 8..11) to claim more than the buffer holds.
        bytes[8] = 0x7F;
        Assert.ThrowsExactly<ContributionFormatException>(() => ContributionArtifact.ReadFrom(bytes, long.MaxValue));
    }

    private sealed class FragmentedStream(byte[] bytes, CancellationTokenSource? cancel = null) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 1000) cancel?.Cancel();
            return base.ReadAsync(buffer[..Math.Min(7, buffer.Length)], cancellationToken);
        }
    }

    [TestMethod]
    public async Task Staged_digests_match_buffered_artifacts()
    {
        var paths = new ServicePaths(ServiceTestFixtures.NewOptions(ServiceTestFixtures.NewDbPath()).Volumes);
        var sqlite = ContributionTestFixtures.BuildArtifact("https://example.org/a/b", "abcd", "linux",
            [new("App.csproj", "net10.0")]);
        foreach (var original in new[] { sqlite, ContributionArtifact.Create(Manifest(), Payload("synthetic")),
            ContributionArtifact.Create(Manifest(), Payload("SQLite format 3\0invalid")) })
        {
            var bytes = original.ToArray();
            using var input = new FragmentedStream(bytes);
            using var staged = await StagedContribution.ReadAsync(input, bytes.Length, paths, default);
            Assert.AreEqual(original.ContentAddress, staged.ContentAddress);
            Assert.AreEqual(original.WireHash, staged.WireHash);
            Assert.AreEqual(original.SizeBytes, staged.SizeBytes);
            Assert.IsTrue(paths.IsScratch(staged.PayloadPath));
            CollectionAssert.AreEqual(original.Payload.ToArray(), File.ReadAllBytes(staged.PayloadPath));
        }
        Assert.IsFalse(Directory.EnumerateDirectories(paths.ScratchRoot).Any());
    }

    [TestMethod]
    public async Task Staging_releases_partial_files_on_cancellation_overflow_and_invalid_framing()
    {
        var paths = new ServicePaths(ServiceTestFixtures.NewOptions(ServiceTestFixtures.NewDbPath()).Volumes);
        var bytes = ContributionArtifact.Create(Manifest(), new byte[4096]).ToArray();
        using var cancel = new CancellationTokenSource();
        using var cancelled = new FragmentedStream(bytes, cancel);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            StagedContribution.ReadAsync(cancelled, long.MaxValue, paths, cancel.Token));
        using var input = new FragmentedStream(bytes);
        await Assert.ThrowsExactlyAsync<ContributionTooLargeException>(() =>
            StagedContribution.ReadAsync(input, 2000, paths, default));
        Assert.AreEqual(2001L, input.Position);
        bytes[8] = 0x7f;
        await Assert.ThrowsExactlyAsync<ContributionFormatException>(() =>
            StagedContribution.ReadAsync(new MemoryStream(bytes), long.MaxValue, paths, default));
        Assert.IsFalse(Directory.EnumerateDirectories(paths.ScratchRoot).Any());
    }
}
