using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Sextant.Core.Platform;

namespace Sextant.Service.Contributions;

/// <summary>Raised when a contribution artifact exceeds the configured size limit (defense against oversized uploads).</summary>
public sealed class ContributionTooLargeException(long sizeBytes, long limitBytes)
    : Exception($"contribution artifact is {sizeBytes} bytes, exceeding the {limitBytes}-byte limit.")
{
    public long SizeBytes { get; } = sizeBytes;
    public long LimitBytes { get; } = limitBytes;
}

/// <summary>Raised when a contribution artifact's framing is malformed and cannot be parsed.</summary>
public sealed class ContributionFormatException(string message) : Exception(message);

/// <summary>
/// The on-the-wire contribution artifact (Phase 16, deterministic format v2 — issue #507): a fixed
/// framing of magic + length-prefixed <see cref="ContributionManifest"/> + the compact semantic PAYLOAD
/// (a portable Sextant catalog the client produced by indexing the exact commit). There are no archive
/// entry timestamps or random ids in the framing.
/// <para>
/// <see cref="ContentAddress"/> is the CANONICAL DIGEST: a SHA-256 over the domain tag, the manifest's
/// <see cref="ContributionManifest.CanonicalContentBytes"/> (which excludes producer provenance: worker
/// identity, creation time, CLI/SDK/toolchain versions, workloads, execution provenance, signature), and
/// <see cref="ContributionPayloadCanonicalizer.ComputeDigest"/> (the payload's semantic row SET, ignoring
/// SQLite page layout, rowids, wall-clock columns, and producer-local absolute paths). It is the
/// idempotency key stored in <c>snapshot_contributions.content_hash</c>, so two producers capturing the
/// same committed work with different clocks, machines, or row insertion order dedupe to ONE address while
/// any semantic change (commit, tenant, capability, projects, fingerprints or payload rows) changes it.
/// <see cref="WireHash"/> is the hash of the exact serialized bytes, for byte-parity checks.
/// </para>
/// <para>
/// Version 1 artifacts (whose content address was over raw wire bytes) are still parsed and accepted;
/// their canonical digest is derived the same way so they participate in canonical deduplication.
/// </para>
/// </summary>
public sealed class ContributionArtifact
{
    private static readonly byte[] Magic = "SEXTCTB1"u8.ToArray();

    private static readonly byte[] CanonicalDigestDomain = "SEXTANT-CONTRIBUTION-V2\0"u8.ToArray();

    private readonly byte[] _manifestBytes;
    private readonly byte[] _payload;

    private ContributionArtifact(ContributionManifest manifest, byte[] manifestBytes, byte[] payload)
    {
        Manifest = manifest;
        _manifestBytes = manifestBytes;
        _payload = payload;
        ContentAddress = ComputeContentAddress(manifest, ContributionPayloadCanonicalizer.ComputeDigest(payload));
        WireHash = ComputeWireHash(manifestBytes, payload);
    }

    /// <summary>The parsed manifest.</summary>
    public ContributionManifest Manifest { get; }

    /// <summary>The compact semantic payload: a portable Sextant catalog (SQLite) bytes.</summary>
    public ReadOnlyMemory<byte> Payload => _payload;

    /// <summary>
    /// The artifact's canonical digest (SHA-256 hex), excluding producer provenance and payload
    /// layout/ordering. Stable for identical committed work across machines, clocks, and row insertion
    /// orders; used as the service's content-addressed idempotency key.
    /// </summary>
    public string ContentAddress { get; }

    /// <summary>SHA-256 hex over the exact serialized artifact bytes (for byte-parity comparisons).</summary>
    public string WireHash { get; }

    /// <summary>The total artifact size in bytes (manifest + payload).</summary>
    public long SizeBytes => _manifestBytes.Length + (long)_payload.Length;

    /// <summary>Builds an artifact from a manifest and its payload bytes (client side).</summary>
    public static ContributionArtifact Create(ContributionManifest manifest, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(payload);
        return new ContributionArtifact(manifest, manifest.CanonicalBytes(), payload);
    }

    /// <summary>Serializes the artifact to a stream (magic + manifest length + manifest + payload).</summary>
    public void WriteTo(Stream stream)
    {
        stream.Write(Magic);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, _manifestBytes.Length);
        stream.Write(len);
        stream.Write(_manifestBytes);
        stream.Write(_payload);
    }

    /// <summary>Serializes the artifact to a new byte array.</summary>
    public byte[] ToArray()
    {
        using var ms = new MemoryStream();
        WriteTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Parses an artifact from its bytes, enforcing <paramref name="maxBytes"/> BEFORE allocating the
    /// payload so an oversized upload is rejected without buffering it whole. A malformed framing throws
    /// <see cref="ContributionFormatException"/>.
    /// </summary>
    public static ContributionArtifact ReadFrom(ReadOnlySpan<byte> bytes, long maxBytes)
    {
        if (bytes.Length > maxBytes)
            throw new ContributionTooLargeException(bytes.Length, maxBytes);
        var manifestLen = ManifestLength(bytes);
        if (manifestLen > bytes.Length - HeaderSize)
            throw new ContributionFormatException("contribution manifest length is out of range.");

        var manifestBytes = bytes.Slice(HeaderSize, manifestLen).ToArray();
        return new ContributionArtifact(ParseManifest(manifestBytes), manifestBytes, bytes[(HeaderSize + manifestLen)..].ToArray());
    }

    internal const int HeaderSize = 12;

    internal static int ManifestLength(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize || !bytes[..Magic.Length].SequenceEqual(Magic))
            throw new ContributionFormatException("not a Sextant contribution artifact (bad magic).");
        var length = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(Magic.Length, 4));
        if (length < 0)
            throw new ContributionFormatException("contribution manifest length is out of range.");
        return length;
    }

    internal static ContributionManifest ParseManifest(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return ContributionManifest.FromBytes(bytes);
        }
        catch (Exception ex)
        {
            throw new ContributionFormatException($"contribution manifest could not be parsed: {ex.Message}");
        }
    }

    /// <summary>Reads an artifact from a stream (buffered), enforcing the size limit.</summary>
    public static async Task<ContributionArtifact> ReadFromAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new ContributionTooLargeException(buffer.Length + read, maxBytes);
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return ReadFrom(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), maxBytes);
    }

    internal static string ComputeContentAddress(ContributionManifest manifest, string payloadDigest)
    {
        var canonicalManifest = manifest.CanonicalContentBytes();
        var canonicalPayloadHash = Encoding.UTF8.GetBytes(payloadDigest);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(CanonicalDigestDomain);
        sha.AppendData(canonicalManifest);
        sha.AppendData(canonicalPayloadHash);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static string ComputeWireHash(byte[] manifestBytes, byte[] payload)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Magic);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, manifestBytes.Length);
        sha.AppendData(len);
        sha.AppendData(manifestBytes);
        sha.AppendData(payload);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}
