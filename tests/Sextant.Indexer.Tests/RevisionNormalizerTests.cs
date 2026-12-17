namespace Sextant.Indexer.Tests;

[TestClass]
public class RevisionNormalizerTests
{
    [TestMethod]
    public void ReplacesOnlyCurrentRevisionAndWholeShortTokens()
    {
        const string sha = "abcdef0123456789abcdef0123456789abcdef01";
        var revision = new RevisionNormalizer(sha);
        Assert.AreEqual("x<revision>y", revision.Normalize($"x{sha.ToUpperInvariant()}y"));
        for (int length = 7; length < 40; length++)
        {
            var prefix = sha[..length].ToUpperInvariant();
            Assert.AreEqual("+<revision>.", revision.Normalize($"+{prefix}."));
            Assert.AreEqual($"x{prefix} {prefix}_", revision.Normalize($"x{prefix} {prefix}_"));
        }
        Assert.AreEqual("abcdef abcdef1", revision.Normalize("abcdef abcdef1"));
        Assert.AreEqual(sha, new RevisionNormalizer("abcdef0").Normalize(sha));
    }

    [TestMethod]
    public void SubmoduleRevisionRequiresWholeTokensEvenForFullSha()
    {
        const string sha = "abcdef0123456789abcdef0123456789abcdef01";
        var revision = new RevisionNormalizer(sha, wholeTokensOnly: true);
        for (int length = 7; length <= 40; length++)
        {
            var token = sha[..length].ToUpperInvariant();
            Assert.AreEqual("+<revision>.", revision.Normalize($"+{token}."));
            Assert.AreEqual($"x{token} {token}_", revision.Normalize($"x{token} {token}_"));
        }
        Assert.AreEqual("abcdef abcdef1", revision.Normalize("abcdef abcdef1"));
    }

    [TestMethod]
    public void OnlySandboxConfigPathIsVolatile()
    {
        var input = $"""["/jobs/build-{Guid.NewGuid():N}/dotnet/.nuget/NuGet/NuGet.Config","/repo/NuGet.Config"]""";
        Assert.AreEqual("""["<sandbox-config>","/repo/NuGet.Config"]""", RevisionNormalizer.NormalizeAssets(input));
    }
}
