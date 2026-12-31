using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Sextant.Store;

/// <summary>
/// A content-addressed store of indexed source files (issue #244), so the source text a published snapshot
/// serves (reference snippets, <c>include_source</c>) comes from the bytes that snapshot indexed, never from a
/// working tree that a later index of another commit may have moved. A blob is keyed by the file's raw SHA-256,
/// the same hash <c>file_versions.content_hash</c> records (<see cref="FileStore.ComputeContentHash"/>), so a
/// snapshot finds its text by the hash it already stores: no schema change and no per-snapshot copy (identical
/// files across commits share one blob).
/// <para>
/// Layout: <c>&lt;root&gt;/&lt;first two hex digits&gt;/&lt;64 hex digits&gt;.br</c>, Brotli-compressed. Writes are
/// best-effort and atomic (a unique temp file renamed into place); a read decompresses within
/// <see cref="MaxBytes"/> and returns the bytes only when their SHA-256 equals the requested hash, so a missing,
/// truncated, corrupt or foreign blob reads as absent and a caller can never serve the wrong text.
/// </para>
/// </summary>
public sealed class SourceTextStore
{
    /// <summary>The store's directory name under the service's artifact volume.</summary>
    public const string DirectoryName = "source-text";

    /// <summary>The largest file stored or read (16 MiB); a bigger file is not kept and reads as absent.</summary>
    public const int DefaultMaxBytes = 16 * 1024 * 1024;

    private const string BlobExtension = ".br";
    private const string TempExtension = ".tmp";
    private const int HashLength = 32;

    // A fast Brotli level: the indexer stores every file on its single writer thread, and source text still
    // compresses several-fold at this level.
    private const int CompressionQuality = 4;

    private readonly Action<string>? _log;

    public SourceTextStore(string root, Action<string>? log = null, int maxBytes = DefaultMaxBytes)
    {
        Root = Path.GetFullPath(root);
        MaxBytes = maxBytes;
        _log = log;
    }

    /// <summary>The store's root directory.</summary>
    public string Root { get; }

    /// <summary>The largest file, in bytes, the store keeps or returns.</summary>
    public int MaxBytes { get; }

    /// <summary>
    /// Stores <paramref name="content"/> under <paramref name="contentHash"/>, its raw SHA-256 computed by the caller
    /// over the same buffer. Best-effort: a file over <see cref="MaxBytes"/> or an I/O failure stores nothing (the
    /// text then reads as absent), and it never throws for either. A blob already stored under the hash is kept as
    /// it is, without reading it (issue #270: re-indexing a commit stores every file again, and verifying each one
    /// decompressed and re-hashed it). A blob is flushed to disk and then renamed into place, so a present one was
    /// written completely; an empty one is written again, and one that has otherwise gone bad (damaged on disk, or
    /// restored from a bad backup) is discarded by the next <see cref="TryGet"/>, after which <see cref="Put"/> writes
    /// it again.
    /// </summary>
    public void Put(byte[] contentHash, byte[] content)
    {
        if (contentHash.Length != HashLength || content.Length > MaxBytes)
            return;

        var target = BlobPath(contentHash);
        if (new FileInfo(target) is { Exists: true, Length: > 0 })
            return;

        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            temp = Path.Combine(Path.GetDirectoryName(target)!, $"{Convert.ToHexStringLower(contentHash)}.{Guid.NewGuid():N}{TempExtension}");
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var brotli = new BrotliStream(file, new BrotliCompressionOptions { Quality = CompressionQuality }, leaveOpen: true))
                    brotli.Write(content);
                // On disk before the rename, so a blob present under its hash is whole even after a crash.
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, target, overwrite: true);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Source text {Convert.ToHexStringLower(contentHash)} was not stored: {ex.Message}");
        }
        finally
        {
            if (temp != null)
                TryDelete(temp);
        }
    }

    /// <summary>
    /// The stored bytes whose raw SHA-256 is <paramref name="contentHash"/>, or null when none are stored or the
    /// stored blob does not verify (missing, truncated, corrupt, over <see cref="MaxBytes"/>, or another file's). A
    /// blob that does not decode or hash to its key is deleted, so the next <see cref="Put"/> stores the content again.
    /// </summary>
    public byte[]? TryGet(byte[] contentHash)
    {
        if (contentHash.Length != HashLength)
            return null;

        var path = BlobPath(contentHash);
        try
        {
            if (!File.Exists(path))
                return null;

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var brotli = new BrotliStream(file, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = brotli.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            if (CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), contentHash))
                return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            // InvalidOperationException: the Brotli decoder ran into invalid data (a corrupt blob).
        }

        // The blob is corrupt, or holds other content: discard it so the next Put stores the content again. It is moved
        // aside first (never over another file), so a good blob a concurrent Put lands at the path is not deleted.
        var discarded = $"{path}.{Guid.NewGuid():N}{TempExtension}";
        try
        {
            File.Move(path, discarded, overwrite: false);
            TryDelete(discarded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Already discarded by another reader, or not ours to change: either way, the next read decides again.
        }
        return null;
    }

    /// <summary>
    /// The key <see cref="DeleteUnreferenced"/> matches a blob by: the first 128 bits of its SHA-256, so the set of
    /// every referenced key stays compact. Two hashes sharing a key can only keep an unreferenced blob, never delete
    /// a referenced one.
    /// </summary>
    public static UInt128 SweepKey(ReadOnlySpan<byte> contentHash) => BinaryPrimitives.ReadUInt128BigEndian(contentHash);

    /// <summary>
    /// Deletes stored blobs whose <see cref="SweepKey"/> is not in <paramref name="referencedKeys"/>, plus any temp
    /// file a crashed write left behind, and stops walking the store once <paramref name="maxDeletes"/> blobs are
    /// deleted (the rest wait for the next pass). Run it only where no index is writing (the service holds its
    /// writer gate), so a blob stored ahead of its <c>file_versions</c> row is never mistaken for an orphan.
    /// Returns the number of blobs deleted.
    /// </summary>
    public int DeleteUnreferenced(IReadOnlySet<UInt128> referencedKeys, int maxDeletes)
        => DeleteUnreferenced(referencedKeys, maxDeletes, () => false, out string? _);

    /// <summary>
    /// As above, and says why the sweep left work: <c>time_budget</c> (<paramref name="shouldStop"/>),
    /// <c>source_text_cap</c> (more orphans past <paramref name="maxDeletes"/>), <c>source_text_error</c> (the store
    /// could not be enumerated or an IO error cut the walk) or <c>source_text_undeletable</c> (a blob that would not
    /// delete); null when the sweep finished. With a <paramref name="cursor"/> the walk resumes after the last path
    /// the previous slice handled and, on reaching the end of the store, completes the cycle (the cursor wraps). The first reason hit wins, in that order of occurrence.
    /// </summary>
    public int DeleteUnreferenced(IReadOnlySet<UInt128> referencedKeys, int maxDeletes,
        Func<bool> shouldStop, out string? stopReason, SourceTextSweepCursor? cursor = null)
        => DeleteUnreferenced(referencedKeys.Contains, maxDeletes, shouldStop, out stopReason, cursor, out _);

    internal int DeleteUnreferenced(Func<UInt128, bool> referenced, int maxDeletes,
        Func<bool> shouldStop, out string? stopReason, SourceTextSweepCursor? cursor, out int observed)
    {
        observed = 0;
        var lookahead = 0;
        stopReason = null;
        if (!Directory.Exists(Root))
            return 0;

        // The walk is in ordinal order of the store-relative path (shard directory, then blob name), so the cursor
        // (the last path fully handled) means the same thing on every pass.
        var after = cursor?.Position;
        var deleted = 0;
        string? last = null;
        var finished = false;
        var broke = false;
        string? seen = null;
        string? failedShard = null;
        IEnumerable<string> files;
        try
        {
            files = (EnumerateOverride ?? (root => DefaultEnumerate(root, after, shard => failedShard = shard)))(Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Source text sweep could not enumerate: {ex.Message}");
            stopReason = "source_text_error";
            return 0;
        }

        try
        {
            foreach (var path in files)
            {
                var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
                seen = relative;
                if (after != null && string.CompareOrdinal(relative, after) <= 0)
                    continue;
                if (shouldStop())
                {
                    stopReason ??= "time_budget";
                    broke = true;
                    break;
                }

                var name = Path.GetFileName(path);
                if (broke)
                {
                    // Count a bounded sample past the cap without deleting or moving the cursor.
                    if (name.EndsWith(BlobExtension, StringComparison.Ordinal) &&
                        (!TryParseBlobKey(name, out var next) || !referenced(next))) observed++;
                    if (++lookahead >= 63) break;
                    continue;
                }
                if (name.EndsWith(TempExtension, StringComparison.Ordinal))
                {
                    if (!TryDelete(path))
                    {
                        stopReason ??= "source_text_undeletable";
                        _log?.Invoke("Source text sweep could not delete a temporary blob.");
                    }
                    last = relative;
                    continue;
                }

                if (!name.EndsWith(BlobExtension, StringComparison.Ordinal))
                {
                    last = relative;
                    continue;
                }
                if (TryParseBlobKey(name, out var key) && referenced(key))
                {
                    last = relative;
                    continue;
                }
                // The cap only counts when another orphan is found: a store with nothing left past it is finished.
                // The cursor stays before this orphan, so the next slice starts with it.
                if (deleted >= maxDeletes)
                {
                    stopReason ??= "source_text_cap";
                    observed = 1;
                    broke = true;
                    continue;
                }
                if (TryDelete(path))
                    deleted++;
                else
                {
                    stopReason ??= "source_text_undeletable";
                    _log?.Invoke("Source text sweep could not delete an unreferenced blob.");
                }
                last = relative;
            }
            finished = !broke;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Source text sweep stopped early: {ex.Message}");
            stopReason ??= "source_text_error";
            // Step past the shard that failed, so the next slice does not stop at the same blob for ever.
            var shard = failedShard ?? seen?.Split('/')[0];
            if (!broke && shard != null) last = shard + "/\uffff";
        }

        // Only a walk that reached the end of the store completes the cycle; the next slice then starts over (wraps).
        // Any other stop leaves the cursor at the last path handled.
        if (cursor != null)
        {
            if (finished) cursor.CompleteCycle();
            else if (last != null) cursor.Advance(last);
        }
        return deleted;
    }

    // Test seam: replaces the directory walk so a test can fail it part-way.
    internal Func<string, IEnumerable<string>>? EnumerateOverride { get; set; }

    // Shard directories and the blobs in them in ordinal order; shards wholly before the cursor are not listed.
    // Nothing is skipped by not recursing from the root: BlobPath (Put's target) and Put's temp files
    // (<shard>/<hex>.<guid>.tmp), and TryGet's discarded blobs (<blob path>.<guid>.tmp), all sit directly in Root/<hex[..2]>/.
    private static IEnumerable<string> DefaultEnumerate(string root, string? after, Action<string> shardFailed)
    {
        var afterShard = after?.Split('/')[0];
        var shards = Directory.GetDirectories(root).OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal);
        foreach (var shard in shards)
        {
            if (afterShard != null && string.CompareOrdinal(Path.GetFileName(shard), afterShard) < 0)
                continue;
            string[] names;
            try
            {
                names = Directory.GetFiles(shard);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                shardFailed(Path.GetFileName(shard));
                throw;
            }
            foreach (var file in names.OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
                yield return file;
        }
    }

    // A blob's name is its 64-digit hex hash; any other name is not one Put wrote, so it is never referenced.
    private static bool TryParseBlobKey(string name, out UInt128 key)
    {
        key = default;
        if (name.Length != HashLength * 2 + BlobExtension.Length)
            return false;
        try
        {
            key = SweepKey(Convert.FromHexString(name.AsSpan(0, HashLength * 2)));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private string BlobPath(byte[] contentHash)
    {
        var hex = Convert.ToHexStringLower(contentHash);
        return Path.Combine(Root, hex[..2], hex + BlobExtension);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Where the source-text sweep resumes (issue #336): the store-relative path (<c>&lt;shard&gt;/&lt;name&gt;</c>, ordinal
/// order) of the last blob it handled. The service keeps one for its lifetime, like <see cref="FileSweepCursor"/>, so each
/// pass continues where the last one stopped; a restart begins again at the first shard. A walk that reaches the end of
/// the store completes the cycle and the position wraps to the start.
/// </summary>
public sealed class SourceTextSweepCursor
{
    private readonly object _gate = new();
    private string? _position;
    private long _version;
    private long _cycles;

    /// <summary>The last path handled, or null at the start of a cycle.</summary>
    public string? Position
    {
        get { lock (_gate) return _position; }
    }

    /// <summary>Changes every time the position moves or wraps, so a caller can tell a slice made progress.</summary>
    internal long Version
    {
        get { lock (_gate) return _version; }
    }

    /// <summary>How many times the walk has reached the end of the store.</summary>
    internal long Cycles
    {
        get { lock (_gate) return _cycles; }
    }

    /// <summary>Starts a cycle over (the service does it when a scheduled retention day begins).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _position = null;
            _version++;
        }
    }

    internal void Advance(string position)
    {
        lock (_gate)
        {
            _position = position;
            _version++;
        }
    }

    internal void CompleteCycle()
    {
        lock (_gate)
        {
            _position = null;
            _version++;
            _cycles++;
        }
    }
}
