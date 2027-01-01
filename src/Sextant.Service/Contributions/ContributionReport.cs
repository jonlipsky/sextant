using Microsoft.Data.Sqlite;
using Sextant.Store;

namespace Sextant.Service.Contributions;

/// <summary>Observed membership and row counts, independent of producer paths and project IDs.</summary>
public sealed record ContributionReport(string Commit, string? Tree, string? Verdict,
    long Files, long Symbols, IReadOnlyList<CoveredProject> Projects)
{
    public static async Task<ContributionReport> InspectAsync(Stream input, long maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var artifact = await StagedContribution.ReadAsync(input, maxBytes, null, ct);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = artifact.PayloadPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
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
}

public sealed record CoveredProject(string Path, string? Framework);
