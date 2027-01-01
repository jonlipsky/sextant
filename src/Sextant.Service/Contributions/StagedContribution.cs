using System.Security.Cryptography;
using Sextant.Core.Platform;

namespace Sextant.Service.Contributions;

/// <summary>Owns one quarantined payload file from upload through validation and import.</summary>
internal sealed class StagedContribution(
    ContributionManifest manifest, string payloadPath, long sizeBytes, string contentAddress, string wireHash,
    Action cleanup) : IDisposable
{
    public ContributionManifest Manifest { get; } = manifest;
    public string PayloadPath { get; } = payloadPath;
    public long SizeBytes { get; } = sizeBytes;
    public string ContentAddress { get; } = contentAddress;
    public string WireHash { get; } = wireHash;
    private Action? _cleanup = cleanup;
    public void Dispose() => Interlocked.Exchange(ref _cleanup, null)?.Invoke();

    // The length prefix is untrusted. Raising the payload limit must never permit a multi-GB JSON allocation.
    private const int MaxManifestBytes = 64 * 1024 * 1024;

    public static async Task<StagedContribution> ReadAsync(Stream input, long maxBytes, ServicePaths? paths, CancellationToken ct)
    {
        var scratch = paths?.AllocateScratch("contrib") ?? Directory.CreateTempSubdirectory("contribution-").FullName;
        void Cleanup()
        {
            if (paths != null) paths.ReleaseScratch(scratch);
            else Directory.Delete(scratch, recursive: true);
        }

        try
        {
            var path = Path.Combine(scratch, "payload.db");
            using var wire = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            async ValueTask<int> ReadChunkAsync(int minimum)
            {
                // Read at most one byte past the limit, including on streams without a Content-Length.
                var remaining = maxBytes - total;
                var length = remaining < buffer.Length ? (int)remaining + 1 : buffer.Length;
                var read = await input.ReadAtLeastAsync(buffer.AsMemory(0, length), Math.Min(minimum, length),
                    throwOnEndOfStream: false, ct).ConfigureAwait(false);
                total += read;
                if (total > maxBytes) throw new ContributionTooLargeException(total, maxBytes);
                wire.AppendData(buffer, 0, read);
                return read;
            }

            var available = await ReadChunkAsync(ContributionArtifact.HeaderSize).ConfigureAwait(false);
            var length = ContributionArtifact.ManifestLength(buffer.AsSpan(0, available));
            if (length > maxBytes - ContributionArtifact.HeaderSize)
                throw new ContributionTooLargeException(ContributionArtifact.HeaderSize + (long)length, maxBytes);
            if (length > MaxManifestBytes)
                throw new ContributionFormatException("contribution manifest exceeds 64 MiB.");

            var bytes = new byte[length];
            var copied = Math.Min(available - ContributionArtifact.HeaderSize, length);
            buffer.AsSpan(ContributionArtifact.HeaderSize, copied).CopyTo(bytes);
            if (copied < length)
            {
                // The declared length was checked against both limits above.
                var rest = bytes.AsMemory(copied);
                if (await input.ReadAtLeastAsync(rest, rest.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false) != rest.Length)
                    throw new ContributionFormatException("contribution manifest length is out of range.");
                wire.AppendData(rest.Span);
                total += rest.Length;
            }

            var manifest = ContributionArtifact.ParseManifest(bytes);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var offset = ContributionArtifact.HeaderSize + copied;
                await file.WriteAsync(buffer.AsMemory(offset, available - offset), ct).ConfigureAwait(false);
                while ((available = await ReadChunkAsync(buffer.Length).ConfigureAwait(false)) != 0)
                    await file.WriteAsync(buffer.AsMemory(0, available), ct).ConfigureAwait(false);
            }
            var digest = await ContributionPayloadCanonicalizer.ComputeFileDigestAsync(path, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new(manifest, path, total - ContributionArtifact.HeaderSize,
                ContributionArtifact.ComputeContentAddress(manifest, digest), Convert.ToHexStringLower(wire.GetHashAndReset()), Cleanup);
        }
        catch
        {
            Cleanup();
            throw;
        }
    }
}
