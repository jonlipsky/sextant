using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Sextant.Service.Contributions;

/// <summary>
/// Makes the portable SQLite contribution payload canonical (issue #507). A SQLite file produced by an
/// indexer is not byte-stable: its page layout depends on transaction history and free pages, its
/// <c>last_indexed_at</c> / <c>_at</c> columns carry wall-clock time, its <c>index_runs</c> size columns
/// carry runtime file sizes, and <c>projects.disk_path</c> / <c>solutions.file_path</c> carry the
/// producer's absolute checkout paths.
/// <para>
/// <see cref="CanonicalizeFile"/> normalizes those machine/time-dependent values in place and rewrites the
/// catalog with <c>VACUUM INTO</c> so two producers with the same toolchain and deterministic row order
/// produce byte-identical payload files. <see cref="ComputeDigest"/> goes further and hashes the semantic
/// row SET of every table (ignoring rowids, page layout, SQLite header counters, and volatile columns), so
/// the canonical digest is stable even when row insertion order or SQLite layout differs.
/// </para>
/// <para>
/// All normalization is confined to fields the service never uses for validation, authorization, or
/// import semantics: <see cref="ContributionImporter"/> ignores the producer’s <c>disk_path</c> and derives
/// the target solution path from the manifest's checkout + planned relative path, and only matches the
/// payload solution's <c>file_path</c> by its relative suffix.
/// </para>
/// </summary>
public static class ContributionPayloadCanonicalizer
{
    private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();
    private static readonly byte[] DigestDomain = "SEXTANT-CONTRIBUTION-PAYLOAD-V2\0"u8.ToArray();

    /// <summary>
    /// Columns whose values are wall-clock timestamps, timing/cost measurements, or runtime file sizes.
    /// Excluded from the canonical payload digest and zeroed in the canonical file.
    /// </summary>
    public static bool IsVolatileColumn(string name) =>
        name.EndsWith("_at", StringComparison.Ordinal) ||
        name.EndsWith("_ms", StringComparison.Ordinal) ||
        name.EndsWith("_bytes", StringComparison.Ordinal);

    // Producer-local absolute paths: canonicalized in the file (solutions keeps its relative suffix so
    // ContributionImporter's plan matching works) and excluded from the semantic digest.
    private static bool IsExcludedColumn(string table, string column) =>
        IsVolatileColumn(column) ||
        (table == "projects" && column == "disk_path") ||
        (table == "solutions" && column == "file_path");

    /// <summary>
    /// Rewrites <paramref name="path"/> into canonical form in place: volatile columns are normalized,
    /// producer-local absolute paths are made checkout-relative, and the catalog is compacted with
    /// <c>VACUUM INTO</c> to obtain a deterministic page layout with no WAL/freelist residue.
    /// </summary>
    public static void CanonicalizeFile(string path, string? checkoutRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var canonicalPath = path + ".canonical-" + Guid.NewGuid().ToString("N");

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString();

            using (var conn = new SqliteConnection(connectionString))
            {
                conn.Open();
                using (var journal = conn.CreateCommand())
                {
                    journal.CommandText = "PRAGMA journal_mode = DELETE;";
                    journal.ExecuteNonQuery();
                }

                var tables = ReadTableNames(conn);
                var projectPrefixes = checkoutRoot == null ? ReadProjectRelativeDirectories(conn) : "";
                foreach (var table in tables)
                {
                    var columns = ReadColumns(conn, table);
                    using var tx = conn.BeginTransaction();
                    foreach (var (column, declaredType) in columns)
                    {
                        if (table == "projects" && column == "disk_path")
                        {
                            Execute(conn, tx, $"UPDATE \"{Escape(table)}\" SET \"{Escape(column)}\" = NULL;");
                        }
                        else if (IsVolatileColumn(column) && declaredType.Contains("INT", StringComparison.OrdinalIgnoreCase))
                        {
                            // Preserve NULL in nullable columns; zero integer unix-ms / size columns.
                            Execute(conn, tx,
                                $"UPDATE \"{Escape(table)}\" SET \"{Escape(column)}\" = 0 WHERE \"{Escape(column)}\" IS NOT NULL;");
                        }
                    }

                    if (table == "solutions" && columns.Any(c => c.Name == "file_path"))
                        CanonicalizeSolutionPaths(conn, tx, projectPrefixes, checkoutRoot);

                    tx.Commit();
                }

                using var vacuum = conn.CreateCommand();
                vacuum.CommandText = "VACUUM INTO @dest;";
                vacuum.Parameters.AddWithValue("@dest", canonicalPath);
                vacuum.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                try { if (File.Exists(path + suffix)) File.Delete(path + suffix); } catch { /* best effort */ }
            }
            File.Move(canonicalPath, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(canonicalPath)) File.Delete(canonicalPath); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Computes a SHA-256 (hex) over the canonical semantic content of a payload catalog. Row order,
    /// rowids, page layout, SQLite header counters, WAL state, volatile columns, and producer-local
    /// absolute paths do not affect the result. Non-SQLite payloads (used by synthetic unit tests) are
    /// hashed as raw bytes so the digest still detects any payload change.
    /// </summary>
    public static string ComputeDigest(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < SqliteMagic.Length || !payload.Span[..SqliteMagic.Length].SequenceEqual(SqliteMagic))
            return Convert.ToHexStringLower(SHA256.HashData(payload.Span));

        var tempPath = Path.Combine(Path.GetTempPath(), $"sextant_payload_digest_{Guid.NewGuid():N}.db");
        try
        {
            // A crafted upload can carry the SQLite magic with corrupt pages. Fall back to the raw bytes so
            // parsing the artifact framing never faults before the service's structured MalformedArtifact gate.
            try
            {
                File.WriteAllBytes(tempPath, payload.Span);
                return ComputeSqliteDigest(tempPath, default);
            }
            catch (SqliteException)
            {
                return Convert.ToHexStringLower(SHA256.HashData(payload.Span));
            }
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
        }
    }

    internal static async Task<string> ComputeFileDigestAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        var prefix = new byte[SqliteMagic.Length];
        if (await file.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false)
                == prefix.Length && prefix.AsSpan().SequenceEqual(SqliteMagic))
        {
            try { return ComputeSqliteDigest(path, ct); }
            catch (SqliteException) { ct.ThrowIfCancellationRequested(); } // Same raw fallback as ComputeDigest.
        }
        file.Position = 0;
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
    }

    private static string ComputeSqliteDigest(string tempPath, CancellationToken ct)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = tempPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var interrupt = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));
        using var safety = conn.CreateCommand();
        safety.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA temp_store=FILE;";
        safety.ExecuteNonQuery();

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        HashAppendBytes(sha, DigestDomain);

        foreach (var table in ReadTableNames(conn))
        {
            ct.ThrowIfCancellationRequested();
            var columns = ReadColumns(conn, table)
                .Select(c => c.Name)
                .Where(c => !IsExcludedColumn(table, c))
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToArray();

            HashAppendString(sha, table);
            HashAppendInt(sha, columns.Length);
            foreach (var column in columns) HashAppendString(sha, column);

            // Stream the rows in a value order SQLite computes (spilling to its temp store), so the digest depends on
            // the SET of rows, not insertion order or rowids, without buffering a large payload's rows in memory.
            var sql = columns.Length == 0
                ? $"SELECT COUNT(*) FROM \"{Escape(table)}\";"
                : $"SELECT {string.Join(", ", columns.Select(c => $"\"{Escape(c)}\""))} FROM \"{Escape(table)}\" " +
                  $"ORDER BY {string.Join(", ", columns.Select(c => $"\"{Escape(c)}\""))};";
            long count = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql;
                using var reader = cmd.ExecuteReader();
                using var row = new MemoryStream();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    row.SetLength(0);
                    if (columns.Length == 0)
                        AppendInt(row, reader.GetInt64(0));
                    else
                        for (var i = 0; i < columns.Length; i++)
                            AppendValue(row, reader, i);
                    HashAppendBytes(sha, row.GetBuffer().AsSpan(0, (int)row.Length));
                    count++;
                }
            }
            HashAppendInt(sha, count);
        }

        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static void CanonicalizeSolutionPaths(SqliteConnection conn, SqliteTransaction tx, string projectPrefix, string? checkoutRoot)
    {
        using var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT id, file_path FROM solutions;";
        var solutions = new List<(long Id, string Path)>();
        using (var reader = read.ExecuteReader())
            while (reader.Read())
                solutions.Add((reader.GetInt64(0), reader.GetString(1).Replace('\\', '/')));
        if (solutions.Count == 0) return;

        // Strip the producer's checkout root, leaving a canonical "/<repo-relative-solution-path>" that
        // still satisfies ContributionImporter's suffix match. Any trailing solution-root segments that
        // are also leading repository-relative project directory segments are part of the repo-relative
        // path (e.g. "src" in "/checkout/src/App.slnx" with projects under "src/"), so keep them.
        var rootSegments = CommonDirectorySegments(solutions.Select(s => s.Path));
        var projectSegments = projectPrefix.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var strip = 0;
        for (var k = Math.Min(projectSegments.Length, rootSegments.Length); k > 0; k--)
        {
            if (rootSegments.Skip(rootSegments.Length - k).SequenceEqual(projectSegments.Take(k), StringComparer.Ordinal))
            {
                strip = k;
                break;
            }
        }
        var root = strip == 0
            ? (rootSegments.Length == 0 ? string.Empty : "/" + string.Join('/', rootSegments))
            : (rootSegments.Length == strip ? string.Empty : "/" + string.Join('/', rootSegments[..^strip]));

        using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE solutions SET file_path = @path WHERE id = @id;";
        var pathParam = update.Parameters.Add("@path", SqliteType.Text);
        var idParam = update.Parameters.Add("@id", SqliteType.Integer);
        foreach (var (id, path) in solutions)
        {
            // Provider projects use their own repository-relative paths, so their common
            // prefix cannot recover the checkout root. The leased worker knows it exactly.
            var relative = checkoutRoot != null ? Path.GetRelativePath(checkoutRoot, path).Replace('\\', '/')
                : path.Length > root.Length ? path[root.Length..] : path;
            pathParam.Value = "/" + relative.TrimStart('/');
            idParam.Value = id;
            update.ExecuteNonQuery();
        }
    }

    private static List<string> ReadTableNames(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        var names = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static List<(string Name, string DeclaredType)> ReadColumns(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{Escape(table)}\");";
        var columns = new List<(string Name, string DeclaredType)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) columns.Add((reader.GetString(1), reader.GetString(2)));
        return columns;
    }

    private static string ReadProjectRelativeDirectories(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT repo_relative_path FROM projects;";
        var paths = new List<string>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                paths.Add(reader.GetString(0).Replace('\\', '/'));
        if (paths.Count == 0) return string.Empty;

        // Common directory segments of all projects' repo-relative paths (e.g. "src" for src/A, src/B).
        var segments = paths.Select(p => p.Split('/', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var common = new List<string>();
        for (var i = 0; i < segments[0].Length - 1; i++)
        {
            var segment = segments[0][i];
            if (segments.All(s => s.Length > i + 1 && string.Equals(s[i], segment, StringComparison.Ordinal)))
                common.Add(segment);
            else
                break;
        }
        return string.Join('/', common);
    }

    private static string[] CommonDirectorySegments(IEnumerable<string> paths)
    {
        var split = paths.Select(p => p.Split('/', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var common = new List<string>();
        for (var i = 0; i < split[0].Length - 1; i++)
        {
            var segment = split[0][i];
            if (split.All(s => s.Length > i + 1 && string.Equals(s[i], segment, StringComparison.Ordinal)))
                common.Add(segment);
            else
                break;
        }
        return common.ToArray();
    }

    private static void Execute(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Escape(string identifier) => identifier.Replace("\"", "\"\"");

    private static void AppendValue(Stream stream, SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            stream.WriteByte(0);
            return;
        }

        var value = reader.GetValue(ordinal);
        switch (value)
        {
            case long l:
                stream.WriteByte(1);
                Span<byte> intBytes = stackalloc byte[8];
                BinaryPrimitives.WriteInt64BigEndian(intBytes, l);
                stream.Write(intBytes);
                break;
            case double d:
                stream.WriteByte(2);
                Span<byte> dblBytes = stackalloc byte[8];
                BinaryPrimitives.WriteInt64BigEndian(dblBytes, BitConverter.DoubleToInt64Bits(d));
                stream.Write(dblBytes);
                break;
            case string s:
                stream.WriteByte(3);
                AppendString(stream, s);
                break;
            case byte[] b:
                stream.WriteByte(4);
                AppendInt(stream, b.Length);
                stream.Write(b);
                break;
            default:
                stream.WriteByte(3);
                AppendString(stream, value.ToString() ?? string.Empty);
                break;
        }
    }

    private static void AppendString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AppendInt(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void HashAppendString(IncrementalHash sha, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        HashAppendInt(sha, bytes.Length);
        sha.AppendData(bytes);
    }

    private static void HashAppendBytes(IncrementalHash sha, ReadOnlySpan<byte> bytes)
    {
        HashAppendInt(sha, bytes.Length);
        sha.AppendData(bytes);
    }

    private static void AppendInt(Stream stream, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void HashAppendInt(IncrementalHash sha, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        sha.AppendData(buf);
    }
}
