using Microsoft.Data.Sqlite;
using Sextant.Store;

namespace Sextant.Service.Contributions;

/// <summary>Observed membership and row counts, independent of producer paths and project IDs.</summary>
public sealed record ContributionReport(string Commit, string? Tree, string? Verdict,
    long Files, long Symbols, IReadOnlyList<CoveredProject> Projects)
{
    public static async Task<ContributionReport> InspectAsync(Stream input, long maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0 || maxBytes > ContributionPolicy.Default.MaxArtifactBytes)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var artifact = await ContributionArtifact.ReadFromAsync(input, maxBytes, ct);
        var scratch = Directory.CreateTempSubdirectory("contribution-");
        try
        {
            var path = Path.Combine(scratch.FullName, "payload.db");
            await using (var output = File.Create(path))
                await output.WriteAsync(artifact.Payload, ct);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema=OFF";
            command.ExecuteNonQuery();
            var result = ContributionValidator.ForService(ContributionPolicy.Default,
                UnavailableGitContentProvider.Instance, OpenContributionAuthorizer.Instance)
                .ValidateSnapshot(artifact.Manifest, db, null);
            if (!result.Ok)
                throw new InvalidDataException(result.Code);

            var id = result.PayloadSnapshotId!.Value;
            command.Parameters.AddWithValue("@id", id);
            long Count(string table)
            {
                command.CommandText = $"SELECT COUNT(*) FROM {table} JOIN snapshot_projects sp USING(project_id) WHERE sp.snapshot_id=@id";
                return (long)command.ExecuteScalar()!;
            }

            var projects = artifact.Manifest.Projects
                .Select(p => new CoveredProject(p.RepoRelativePath, p.TargetFramework))
                .OrderBy(p => p.Path, StringComparer.Ordinal).ThenBy(p => p.Framework, StringComparer.Ordinal).ToArray();
            return new(artifact.Manifest.CommitSha, artifact.Manifest.TreeSha,
                new SnapshotCoverageStore(db).Get(id)?.Verdict, Count("files"), Count("symbols"), projects);
        }
        finally
        {
            scratch.Delete(true);
        }
    }
}

public sealed record CoveredProject(string Path, string? Framework);
