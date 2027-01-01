using Sextant.Service.Contributions;

namespace Sextant.Service.Tests;

[TestClass]
public class ContributionReportTests
{
    [TestMethod]
    public async Task ChecksLimitAndPayloadBeforeReporting()
    {
        byte[] Sample(bool dirty) => ContributionTestFixtures.BuildArtifact("https://example.org/a/b",
            "abcd", "linux", [new("App.csproj", "net10.0")], workingTreeDirty: dirty).ToArray();
        var bytes = Sample(false);
        var report = await ContributionReport.InspectAsync(new MemoryStream(bytes), bytes.Length, default);
        Assert.AreEqual("abcd", report.Commit);
        Assert.AreEqual(new CoveredProject("App.csproj", "net10.0"), report.Projects.Single());
        Assert.AreEqual(2L, report.Symbols);
        Assert.IsNull(report.Verdict);
        var raised = await ContributionReport.InspectAsync(new MemoryStream(bytes), 3L * 1024 * 1024 * 1024, default);
        Assert.AreEqual(report.Commit, raised.Commit);
        await Assert.ThrowsExactlyAsync<ContributionTooLargeException>(() =>
            ContributionReport.InspectAsync(new MemoryStream(bytes), bytes.Length - 1, default));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            ContributionReport.InspectAsync(new MemoryStream(Sample(true)), 10000000, default));
    }
}
