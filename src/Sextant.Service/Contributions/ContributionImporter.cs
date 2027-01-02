using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Core.Platform;
using Sextant.Store;

namespace Sextant.Service.Contributions;

/// <summary>The result of importing one contribution's payload into an assembly snapshot.</summary>
public sealed record ContributionImportSummary
{
    public required int ProjectsImported { get; init; }
    public required int SymbolsImported { get; init; }
    public required int OccurrencesImported { get; init; }
    public IReadOnlyList<ProjectOutcome> Diagnostics { get; init; } = [];
}

/// <summary>
/// Copies a validated contribution's compact semantic PAYLOAD (a portable Sextant catalog containing a
/// complete main snapshot and optional leased providers) into the service catalog, remapping every foreign key
/// (Phase 16). It is invoked only AFTER <see cref="ContributionValidator"/> accepts the contribution, and
/// runs inside the service's single writer transaction, so an assembled snapshot is published atomically.
///
/// Assembly (acceptance criterion 4): multiple contributions built by DIFFERENT capabilities (Windows +
/// macOS) target the SAME capability-less assembly snapshot identity and each imports its own DISJOINT
/// project versions into that one pending snapshot; each imported project-version row is stamped with the
/// capability that produced it (migration 018 <c>projects.capability_fingerprint</c>), so the assembled
/// snapshot records which environment produced each project version while presenting ONE repository
/// snapshot. Determinism: payload rows are copied in ascending id order and id maps thread the remap, so a
/// given payload imports to byte-identical semantic rows every time.
/// </summary>
public sealed class ContributionImporter(SqliteConnection target)
{
    // Issue #507: canonical payloads carry no wall-clock time (their `_at` columns are zeroed so artifacts are
    // byte-stable across producers), so imported rows are stamped with the catalog's own import time.
    private readonly long _importedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// Imports the payload snapshot's project versions + compact rows into <paramref name="targetSnapshotId"/>
    /// (a pending snapshot), stamping each project's capability from the manifest. Returns import counts.
    /// </summary>
    public ContributionImportSummary Import(
        SqliteConnection payload, long payloadSnapshotId, long targetSnapshotId, long targetRepositoryId,
        ContributionManifest manifest, long now, IReadOnlyList<string>? plannedSolutions = null, string? checkout = null) =>
        ImportSnapshots(payload, payloadSnapshotId, targetSnapshotId, targetRepositoryId, manifest, now, [], plannedSolutions, checkout);

    internal ContributionImportSummary ImportSnapshots(
        SqliteConnection payload, long payloadSnapshotId, long targetSnapshotId, long targetRepositoryId,
        ContributionManifest manifest, long now, ProviderTarget[] providers, IReadOnlyList<string>? plannedSolutions, string? checkout)
    {
        var targetSnapshots = new SnapshotStore(target);
        var targetProjects = new ProjectStore(target);
        var payloadSnapshots = new SnapshotStore(payload);

        var capabilityByCanonical = manifest.Projects.ToDictionary(p => p.CanonicalId, p => p.CapabilityFingerprint);

        var projectMap = new Dictionary<long, long>();
        using var fileVersionMap = new ImportIdMap();
        using var symbolMap = new SymbolMap(payload, requireMappedTargets: providers.Length > 0);
        using var occurrenceMap = new ImportIdMap();
        var symbolsImported = 0;

        var owners = providers.SelectMany(p => p.Input.Projects
            .Select(id => (id, provider: p))).ToDictionary(x => x.id, x => x.provider);
        // The combined map resolves solution membership and edge targets. Only fresh
        // projects own new occurrences, comments, relationships and dependency rows.
        var reused = new Dictionary<long, long>();
        var allProjects = payloadSnapshots.GetSnapshotProjectIds(payloadSnapshotId).Concat(owners.Keys);
        foreach (var payloadProjectId in allProjects.Order())
        {
            var source = ReadProject(payload, payloadProjectId);
            var provider = owners.GetValueOrDefault(payloadProjectId);
            var snapshot = provider?.Snapshot ?? targetSnapshotId;
            var repository = provider?.Repository ?? targetRepositoryId;
            if (providers.Length != 0)
            {
                var remote = provider?.Input.Pin.Repository ?? GitRemoteNormalizer.Normalize(manifest.RepositoryRemoteUrl);
                if (source.GitRemoteUrl != remote || source.LogicalCanonicalId != CanonicalIdGenerator.Generate(
                    remote, source.RepoRelativePath, source.TargetFramework ?? ""))
                    throw new InvalidDataException("project identity differs from its planned repository");
            }
            var logicalId = targetSnapshots.EnsureLogicalProject(
                repository, source.LogicalCanonicalId, source.RepoRelativePath, source.TargetFramework, now);
            // A restaged provider can retain projects pinned by an earlier published parent.
            if (provider != null && targetProjects.GetSnapshotProjectRow(snapshot, logicalId) is long existing)
            {
                reused.Add(payloadProjectId, existing);
                MapReusedSymbols(payload, payloadProjectId, existing, symbolMap.Reused);
                continue;
            }

            if (provider is { Reused: true })
                throw new InvalidDataException($"existing provider lacks {source.RepoRelativePath} ({source.TargetFramework})");

            var identity = new ProjectIdentity
            {
                CanonicalId = source.LogicalCanonicalId,
                GitRemoteUrl = source.GitRemoteUrl,
                RepoRelativePath = source.RepoRelativePath,
                // Reconstruct submodule pin paths only from service-planned relative paths.
                DiskPath = providers.Length == 0 ? null :
                    Path.Combine(checkout!, provider?.Input.Pin.Path ?? "", source.RepoRelativePath),
                AssemblyName = source.AssemblyName,
                TargetFramework = source.TargetFramework,
                IsTestProject = source.IsTestProject
            };
            var newProjectId = targetProjects.UpsertSnapshotProject(identity, snapshot, logicalId, now);

            var capability = capabilityByCanonical.GetValueOrDefault(source.LogicalCanonicalId) ?? manifest.CapabilityFingerprint;
            StampCapability(newProjectId, capability);
            targetSnapshots.MapProject(snapshot, newProjectId);
            projectMap[payloadProjectId] = newProjectId;

            CopyFilesAndVersions(payload, payloadProjectId, newProjectId, fileVersionMap);
            symbolsImported += CopySymbols(payload, payloadProjectId, newProjectId, fileVersionMap, symbolMap.Fresh);
        }

        if (plannedSolutions != null)
        {
            var all = reused.Count == 0 ? projectMap : projectMap.Concat(reused).ToDictionary();
            CopyPlanGraph(payload, all, projectMap.Keys, plannedSolutions, checkout!, now);
            var dependencies = new SnapshotDependencyStore(target);
            foreach (var edge in new SnapshotDependencyStore(payload).GetByConsumerSnapshot(payloadSnapshotId))
            {
                var provider = owners[edge.ProviderProjectId];
                dependencies.Insert(new SnapshotDependencyEdge
                {
                    ConsumerSnapshotId = targetSnapshotId, ConsumerProjectId = projectMap[edge.ConsumerProjectId],
                    ProviderSnapshotId = provider.Snapshot, ProviderProjectId = all[edge.ProviderProjectId],
                    ProviderRepositoryId = provider.Repository, ProviderCommitSha = provider.Input.Pin.Commit,
                    ReferenceKind = edge.ReferenceKind, CreatedAt = now
                });
            }
            var sourceApi = new ApiSurfaceStore(payload);
            var targetApi = new ApiSurfaceStore(target);
            foreach (var (original, imported) in projectMap)
                foreach (var entry in sourceApi.GetByProjectAndCommit(original, manifest.CommitSha))
                {
                    entry.ProjectId = imported;
                    if (entry.SymbolId is long symbol) entry.SymbolId = symbolMap.Resolve(symbol);
                    targetApi.Insert(entry);
                }
        }
        CopyComments(payload, projectMap, fileVersionMap, symbolMap);
        var occurrencesImported = CopyOccurrences(payload, projectMap, symbolMap, fileVersionMap, occurrenceMap);
        CopyRelationships(payload, symbolMap);
        CopyDataFlow(payload, occurrenceMap);

        return new ContributionImportSummary
        {
            ProjectsImported = projectMap.Count + reused.Count,
            SymbolsImported = symbolsImported,
            OccurrencesImported = occurrencesImported
        };
    }

    // A worker may see different declarations at the same pin. Resolve keys within
    // the published project without holding both projects' entire symbol sets in memory.
    private void MapReusedSymbols(SqliteConnection payload, long project, long existing, ImportIdMap map)
    {
        using var lookup = target.CreateCommand();
        lookup.CommandText = "SELECT id FROM symbols WHERE project_id = @project AND symbol_key = @key";
        lookup.Parameters.AddWithValue("@project", existing);
        var key = lookup.Parameters.Add("@key", SqliteType.Text);
        using var read = payload.CreateCommand();
        read.CommandText = "SELECT id, symbol_key FROM symbols WHERE project_id = @project";
        read.Parameters.AddWithValue("@project", project);
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            key.Value = reader.GetString(1);
            if (lookup.ExecuteScalar() is long mapped) map.Add(reader.GetInt64(0), mapped);
        }
    }

    private void CopyPlanGraph(SqliteConnection payload, Dictionary<long, long> projects,
        IEnumerable<long> fresh, IReadOnlyList<string> planned, string checkout, long now)
    {
        var source = new SolutionStore(payload);
        var destination = new SolutionStore(target);
        var solutions = source.GetAll();
        if (solutions.Count != planned.Count) throw new InvalidDataException("Solution count mismatch.");
        foreach (var path in planned.OrderByDescending(p => p.Length))
        {
            // Match the relative suffix only. Never persist the worker's absolute checkout path.
            var match = solutions.Single(s => s.filePath.Replace('\\', '/').EndsWith("/" + path, StringComparison.Ordinal));
            solutions.Remove(match);
            var id = destination.Upsert(Path.Combine(checkout, path), Path.GetFileNameWithoutExtension(path), now);
            foreach (var project in source.GetProjectIds(match.id))
                destination.AddProjectMapping(id, projects[project]);
        }
        var dependencies = new ProjectDependencyStore(payload);
        var output = new ProjectDependencyStore(target);
        foreach (var from in fresh)
            foreach (var edge in dependencies.GetByConsumer(from))
            {
                edge.ConsumerProjectId = projects[from];
                edge.DependencyProjectId = projects[edge.DependencyProjectId];
                output.Insert(edge);
            }
    }

    /// <summary>
    /// The logical project versions this contribution would import that are ALREADY mapped into the target
    /// (pending) assembly snapshot from an earlier contribution. Assembly (criterion 4) requires each
    /// environment to contribute DISJOINT capability-specific project versions into the one pending snapshot;
    /// a non-empty result means the contributions overlap, so the caller rejects it rather than letting the
    /// importer silently reuse/overwrite the earlier contribution's project row (non-atomic-persistence
    /// hazard). Pure read — never mutates either catalog.
    /// </summary>
    public IReadOnlyList<string> FindConflictingLogicalProjects(
        SqliteConnection payload, long payloadSnapshotId, long targetSnapshotId)
    {
        var payloadSnapshots = new SnapshotStore(payload);
        var targetSnapshots = new SnapshotStore(target);

        var alreadyMapped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var targetProjectId in targetSnapshots.GetSnapshotProjectIds(targetSnapshotId))
            alreadyMapped.Add(ReadLogicalCanonicalId(target, targetProjectId));

        var conflicts = new List<string>();
        foreach (var payloadProjectId in payloadSnapshots.GetSnapshotProjectIds(payloadSnapshotId).OrderBy(id => id))
        {
            var canonical = ReadLogicalCanonicalId(payload, payloadProjectId);
            if (alreadyMapped.Contains(canonical))
                conflicts.Add(canonical);
        }
        return conflicts;
    }

    private static string ReadLogicalCanonicalId(SqliteConnection conn, long projectId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(lp.canonical_id, p.canonical_id)
            FROM projects p
            LEFT JOIN logical_projects lp ON lp.id = p.logical_project_id
            WHERE p.id = @id;
            """;
        cmd.Parameters.AddWithValue("@id", projectId);
        return cmd.ExecuteScalar() as string
            ?? throw new InvalidOperationException($"project id {projectId} has no canonical id.");
    }

    private void StampCapability(long projectId, string? capability)
    {
        using var cmd = target.CreateCommand();
        cmd.CommandText = "UPDATE projects SET capability_fingerprint = @cap WHERE id = @id;";
        cmd.Parameters.AddWithValue("@cap", (object?)capability ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", projectId);
        cmd.ExecuteNonQuery();
    }

    private sealed record SourceProject(
        string LogicalCanonicalId, string GitRemoteUrl, string RepoRelativePath,
        string? AssemblyName, string? TargetFramework, bool IsTestProject);

    private static SourceProject ReadProject(SqliteConnection payload, long projectId)
    {
        using var cmd = payload.CreateCommand();
        cmd.CommandText = """
            SELECT p.git_remote_url, p.repo_relative_path, p.assembly_name, p.target_framework, p.is_test_project,
                   COALESCE(lp.canonical_id, p.canonical_id) AS logical_canonical
            FROM projects p
            LEFT JOIN logical_projects lp ON lp.id = p.logical_project_id
            WHERE p.id = @id;
            """;
        cmd.Parameters.AddWithValue("@id", projectId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException($"payload project id {projectId} vanished during import.");
        return new SourceProject(
            LogicalCanonicalId: reader.GetString(5),
            GitRemoteUrl: reader.GetString(0),
            RepoRelativePath: reader.GetString(1),
            AssemblyName: reader.IsDBNull(2) ? null : reader.GetString(2),
            TargetFramework: reader.IsDBNull(3) ? null : reader.GetString(3),
            IsTestProject: reader.GetInt64(4) != 0);
    }

    private void CopyFilesAndVersions(
        SqliteConnection payload, long payloadProjectId, long newProjectId, ImportIdMap fileVersionMap)
    {
        var fileMap = new Dictionary<long, long>();
        using (var read = payload.CreateCommand())
        {
            read.CommandText = "SELECT id, repo_relative_path FROM files WHERE project_id = @p ORDER BY id;";
            read.Parameters.AddWithValue("@p", payloadProjectId);
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var oldId = reader.GetInt64(0);
                using var ins = target.CreateCommand();
                ins.CommandText = "INSERT INTO files (project_id, repo_relative_path) VALUES (@p, @path) RETURNING id;";
                ins.Parameters.AddWithValue("@p", newProjectId);
                ins.Parameters.AddWithValue("@path", reader.GetString(1));
                fileMap[oldId] = (long)ins.ExecuteScalar()!;
            }
        }

        foreach (var (oldFileId, newFileId) in fileMap.OrderBy(kv => kv.Key))
        {
            using var read = payload.CreateCommand();
            read.CommandText =
                "SELECT id, content_hash, git_blob_hash, source_ref, last_indexed_at FROM file_versions WHERE file_id = @f ORDER BY id;";
            read.Parameters.AddWithValue("@f", oldFileId);
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var oldFvId = reader.GetInt64(0);
                using var ins = target.CreateCommand();
                ins.CommandText = """
                    INSERT INTO file_versions (file_id, content_hash, git_blob_hash, source_ref, last_indexed_at)
                    VALUES (@f, @hash, @git, @ref, @now) RETURNING id;
                    """;
                ins.Parameters.AddWithValue("@f", newFileId);
                ins.Parameters.AddWithValue("@hash", reader.GetValue(1));
                ins.Parameters.AddWithValue("@git", reader.IsDBNull(2) ? DBNull.Value : reader.GetValue(2));
                ins.Parameters.AddWithValue("@ref", reader.IsDBNull(3) ? DBNull.Value : reader.GetString(3));
                ins.Parameters.AddWithValue("@now", _importedAt);
                fileVersionMap.Add(oldFvId, (long)ins.ExecuteScalar()!);
            }
        }
    }

    private int CopySymbols(
        SqliteConnection payload, long payloadProjectId, long newProjectId,
        ImportIdMap fileVersionMap, ImportIdMap symbolMap)
    {
        var count = 0;
        using var read = payload.CreateCommand();
        read.CommandText = """
            SELECT id, symbol_key, fully_qualified_name, display_name, kind, accessibility, is_static, is_abstract,
                   is_virtual, is_override, signature, signature_hash, doc_comment, file_version_id, line_start,
                   line_end, attributes, last_indexed_at, declaration
            FROM symbols WHERE project_id = @p ORDER BY id;
            """;
        read.Parameters.AddWithValue("@p", payloadProjectId);
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            var oldId = reader.GetInt64(0);
            long? newFv = reader.IsDBNull(13) ? null : fileVersionMap.GetValueOrDefault(reader.GetInt64(13));
            using var ins = target.CreateCommand();
            ins.CommandText = """
                INSERT INTO symbols
                    (project_id, symbol_key, fully_qualified_name, display_name, kind, accessibility, is_static,
                     is_abstract, is_virtual, is_override, signature, signature_hash, doc_comment, file_version_id,
                     line_start, line_end, attributes, last_indexed_at, declaration)
                VALUES (@p, @key, @fqn, @name, @kind, @acc, @static, @abstract, @virtual, @override, @sig, @sighash,
                        @doc, @fv, @ls, @le, @attr, @now, @decl)
                RETURNING id;
                """;
            ins.Parameters.AddWithValue("@p", newProjectId);
            ins.Parameters.AddWithValue("@key", reader.GetString(1));
            ins.Parameters.AddWithValue("@fqn", reader.GetString(2));
            ins.Parameters.AddWithValue("@name", reader.GetString(3));
            ins.Parameters.AddWithValue("@kind", reader.GetInt64(4));
            ins.Parameters.AddWithValue("@acc", reader.GetInt64(5));
            ins.Parameters.AddWithValue("@static", reader.GetInt64(6));
            ins.Parameters.AddWithValue("@abstract", reader.GetInt64(7));
            ins.Parameters.AddWithValue("@virtual", reader.GetInt64(8));
            ins.Parameters.AddWithValue("@override", reader.GetInt64(9));
            ins.Parameters.AddWithValue("@sig", reader.IsDBNull(10) ? DBNull.Value : reader.GetString(10));
            ins.Parameters.AddWithValue("@sighash", reader.IsDBNull(11) ? DBNull.Value : reader.GetString(11));
            ins.Parameters.AddWithValue("@doc", reader.IsDBNull(12) ? DBNull.Value : reader.GetString(12));
            ins.Parameters.AddWithValue("@fv", (object?)newFv ?? DBNull.Value);
            ins.Parameters.AddWithValue("@ls", reader.GetInt64(14));
            ins.Parameters.AddWithValue("@le", reader.GetInt64(15));
            ins.Parameters.AddWithValue("@attr", reader.IsDBNull(16) ? DBNull.Value : reader.GetString(16));
            ins.Parameters.AddWithValue("@now", _importedAt);
            ins.Parameters.AddWithValue("@decl", reader.IsDBNull(18) ? DBNull.Value : reader.GetString(18));
            symbolMap.Add(oldId, (long)ins.ExecuteScalar()!);
            count++;
        }
        return count;
    }

    private sealed class SymbolMap(SqliteConnection payload, bool requireMappedTargets) : IDisposable
    {
        public ImportIdMap Fresh { get; } = new();
        public ImportIdMap Reused { get; } = new();

        public void Dispose()
        {
            Fresh.Dispose();
            Reused.Dispose();
        }

        public long Resolve(long id)
        {
            if (Fresh.TryGetValue(id, out var mapped) || Reused.TryGetValue(id, out mapped)) return mapped;

            // Look up diagnostics only on failure, without retaining every unmatched worker key.
            var symbol = new SymbolStore(payload).GetById(id)
                ?? throw new InvalidDataException($"missing payload symbol {id}");
            var project = ReadProject(payload, symbol.ProjectId);
            throw new InvalidDataException($"cannot resolve symbol '{symbol.SymbolKey}' in " +
                $"{project.RepoRelativePath} ({project.TargetFramework})");
        }

        // Ordinary contributions may omit targets outside the contributed projects.
        public long? ResolveTarget(long id)
        {
            if (RequireMappedTargets) return Resolve(id);
            return Fresh.TryGetValue(id, out var mapped) ? mapped : null;
        }

        public bool RequireMappedTargets { get; } = requireMappedTargets;
    }

    private int CopyOccurrences(
        SqliteConnection payload, Dictionary<long, long> projectMap, SymbolMap symbolMap,
        ImportIdMap fileVersionMap, ImportIdMap occurrenceMap)
    {
        var count = 0;
        using var read = payload.CreateCommand();
        read.CommandText = """
            SELECT id, in_project_id, target_symbol_id, source_symbol_id, file_version_id, line, col, kind, flags, last_indexed_at
            FROM occurrences ORDER BY id;
            """;
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            var oldId = reader.GetInt64(0);
            if (!projectMap.TryGetValue(reader.GetInt64(1), out var inProject)) continue;
            if (symbolMap.ResolveTarget(reader.GetInt64(2)) is not long targetSymbol) continue;
            if (!fileVersionMap.TryGetValue(reader.GetInt64(4), out var fileVersion))
            {
                if (symbolMap.RequireMappedTargets) throw new InvalidDataException("unmapped occurrence file");
                continue;
            }
            long? sourceSymbol = reader.IsDBNull(3) ? null : symbolMap.Resolve(reader.GetInt64(3));

            using var ins = target.CreateCommand();
            ins.CommandText = """
                INSERT INTO occurrences
                    (in_project_id, target_symbol_id, source_symbol_id, file_version_id, line, col, kind, flags, last_indexed_at)
                VALUES (@inp, @target, @source, @fv, @line, @col, @kind, @flags, @now)
                RETURNING id;
                """;
            ins.Parameters.AddWithValue("@inp", inProject);
            ins.Parameters.AddWithValue("@target", targetSymbol);
            ins.Parameters.AddWithValue("@source", (object?)sourceSymbol ?? DBNull.Value);
            ins.Parameters.AddWithValue("@fv", fileVersion);
            ins.Parameters.AddWithValue("@line", reader.GetInt64(5));
            ins.Parameters.AddWithValue("@col", reader.GetInt64(6));
            ins.Parameters.AddWithValue("@kind", reader.GetInt64(7));
            ins.Parameters.AddWithValue("@flags", reader.GetInt64(8));
            ins.Parameters.AddWithValue("@now", _importedAt);
            occurrenceMap.Add(oldId, (long)ins.ExecuteScalar()!);
            count++;
        }
        return count;
    }

    private void CopyRelationships(SqliteConnection payload, SymbolMap symbolMap)
    {
        using var read = payload.CreateCommand();
        read.CommandText = "SELECT from_symbol_id, to_symbol_id, kind, last_indexed_at FROM relationships ORDER BY id;";
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            if (!symbolMap.Fresh.TryGetValue(reader.GetInt64(0), out var from)) continue;
            if (symbolMap.ResolveTarget(reader.GetInt64(1)) is not long to) continue;
            using var ins = target.CreateCommand();
            ins.CommandText =
                "INSERT INTO relationships (from_symbol_id, to_symbol_id, kind, last_indexed_at) VALUES (@f, @t, @k, @now);";
            ins.Parameters.AddWithValue("@f", from);
            ins.Parameters.AddWithValue("@t", to);
            ins.Parameters.AddWithValue("@k", reader.GetInt64(2));
            ins.Parameters.AddWithValue("@now", _importedAt);
            ins.ExecuteNonQuery();
        }
    }

    private void CopyComments(
        SqliteConnection payload, Dictionary<long, long> projectMap,
        ImportIdMap fileVersionMap, SymbolMap symbolMap)
    {
        using var read = payload.CreateCommand();
        read.CommandText =
            "SELECT project_id, file_version_id, line, tag, text, enclosing_symbol_id, last_indexed_at FROM comments ORDER BY id;";
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            if (!projectMap.TryGetValue(reader.GetInt64(0), out var project)) continue;
            long? fv = reader.IsDBNull(1) ? null : fileVersionMap.GetValueOrDefault(reader.GetInt64(1));
            long? enclosing = reader.IsDBNull(5) ? null : symbolMap.Resolve(reader.GetInt64(5));
            using var ins = target.CreateCommand();
            ins.CommandText = """
                INSERT INTO comments (project_id, file_version_id, line, tag, text, enclosing_symbol_id, last_indexed_at)
                VALUES (@p, @fv, @line, @tag, @text, @sym, @now);
                """;
            ins.Parameters.AddWithValue("@p", project);
            ins.Parameters.AddWithValue("@fv", (object?)fv ?? DBNull.Value);
            ins.Parameters.AddWithValue("@line", reader.GetInt64(2));
            ins.Parameters.AddWithValue("@tag", reader.GetString(3));
            ins.Parameters.AddWithValue("@text", reader.GetString(4));
            ins.Parameters.AddWithValue("@sym", (object?)enclosing ?? DBNull.Value);
            ins.Parameters.AddWithValue("@now", _importedAt);
            ins.ExecuteNonQuery();
        }
    }

    private void CopyDataFlow(SqliteConnection payload, ImportIdMap occurrenceMap)
    {
        using (var read = payload.CreateCommand())
        {
            read.CommandText = """
                SELECT occurrence_id, parameter_ordinal, parameter_name, argument_expression, argument_kind,
                       source_symbol_fqn, last_indexed_at
                FROM argument_flow ORDER BY id;
                """;
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                if (!occurrenceMap.TryGetValue(reader.GetInt64(0), out var occ)) continue;
                using var ins = target.CreateCommand();
                ins.CommandText = """
                    INSERT INTO argument_flow
                        (occurrence_id, parameter_ordinal, parameter_name, argument_expression, argument_kind,
                         source_symbol_fqn, last_indexed_at)
                    VALUES (@o, @ord, @name, @expr, @kind, @fqn, @now);
                    """;
                ins.Parameters.AddWithValue("@o", occ);
                ins.Parameters.AddWithValue("@ord", reader.GetInt64(1));
                ins.Parameters.AddWithValue("@name", reader.GetString(2));
                ins.Parameters.AddWithValue("@expr", reader.GetString(3));
                ins.Parameters.AddWithValue("@kind", reader.GetString(4));
                ins.Parameters.AddWithValue("@fqn", reader.IsDBNull(5) ? DBNull.Value : reader.GetString(5));
                ins.Parameters.AddWithValue("@now", _importedAt);
                ins.ExecuteNonQuery();
            }
        }

        using (var read = payload.CreateCommand())
        {
            read.CommandText = """
                SELECT occurrence_id, destination_kind, destination_variable, destination_symbol_fqn, last_indexed_at
                FROM return_flow ORDER BY id;
                """;
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                if (!occurrenceMap.TryGetValue(reader.GetInt64(0), out var occ)) continue;
                using var ins = target.CreateCommand();
                ins.CommandText = """
                    INSERT INTO return_flow (occurrence_id, destination_kind, destination_variable, destination_symbol_fqn, last_indexed_at)
                    VALUES (@o, @kind, @var, @fqn, @now);
                    """;
                ins.Parameters.AddWithValue("@o", occ);
                ins.Parameters.AddWithValue("@kind", reader.GetString(1));
                ins.Parameters.AddWithValue("@var", reader.IsDBNull(2) ? DBNull.Value : reader.GetString(2));
                ins.Parameters.AddWithValue("@fqn", reader.IsDBNull(3) ? DBNull.Value : reader.GetString(3));
                ins.Parameters.AddWithValue("@now", _importedAt);
                ins.ExecuteNonQuery();
            }
        }
    }
}
