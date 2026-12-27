using Sextant.Indexer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Sextant.Indexer.Tests;

[TestClass]
public class CommentExtractorTests
{
    private static SyntaxTree ParseCode(string code)
    {
        return CSharpSyntaxTree.ParseText(code, path: "Test.cs");
    }

    [TestMethod]
    public void ExtractComments_TodoComment_ExtractsTagAndText()
    {
        var tree = ParseCode("""
            class Foo
            {
                // TODO: fix this
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(1, comments.Count);
        Assert.AreEqual("TODO", comments[0].Tag);
        Assert.AreEqual("fix this", comments[0].Text);
    }

    [TestMethod]
    public void ExtractComments_HackComment_ExtractsCorrectly()
    {
        var tree = ParseCode("""
            class Foo
            {
                // HACK: temporary workaround
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(1, comments.Count);
        Assert.AreEqual("HACK", comments[0].Tag);
        Assert.AreEqual("temporary workaround", comments[0].Text);
    }

    [TestMethod]
    public void ExtractComments_FixmeComment_ExtractsCorrectly()
    {
        var tree = ParseCode("""
            class Foo
            {
                // FIXME: off by one
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(1, comments.Count);
        Assert.AreEqual("FIXME", comments[0].Tag);
    }

    [TestMethod]
    public void ExtractComments_LowercaseTodo_ExtractsAsUppercase()
    {
        var tree = ParseCode("""
            class Foo
            {
                // todo: lowercase works
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(1, comments.Count);
        Assert.AreEqual("TODO", comments[0].Tag);
        Assert.AreEqual("lowercase works", comments[0].Text);
    }

    [TestMethod]
    public void ExtractComments_NormalComment_NotExtracted()
    {
        var tree = ParseCode("""
            class Foo
            {
                // This is a normal comment
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(0, comments.Count);
    }

    [TestMethod]
    public void ExtractComments_MultiLineComment_ExtractsTodo()
    {
        var tree = ParseCode("""
            class Foo
            {
                /* TODO: multi-line thing */
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(1, comments.Count);
        Assert.AreEqual("TODO", comments[0].Tag);
        Assert.AreEqual("multi-line thing", comments[0].Text);
    }

    [TestMethod]
    public void ExtractComments_MultipleTags_ReturnsAll()
    {
        var tree = ParseCode("""
            class Foo
            {
                // TODO: first task
                // FIXME: second issue
                // NOTE: important detail
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(3, comments.Count);
        Assert.AreEqual("TODO", comments[0].Tag);
        Assert.AreEqual("FIXME", comments[1].Tag);
        Assert.AreEqual("NOTE", comments[2].Tag);
    }

    [TestMethod]
    public void ExtractComments_BugTag_Extracted()
    {
        var tree = ParseCode("""
            class Foo
            {
                // BUG: null reference when empty
                void Bar() { }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(1, comments.Count);
        Assert.AreEqual("BUG", comments[0].Tag);
    }

    [TestMethod]
    public void ExtractComments_HasCorrectLineNumber()
    {
        var tree = ParseCode("""
            class Foo
            {
                void Bar()
                {
                    // TODO: line 5
                }
            }
            """);
        var comments = CommentExtractor.ExtractComments(tree);
        Assert.AreEqual(1, comments.Count);
        Assert.AreEqual(5, comments[0].Line);
    }

    [TestMethod]
    public async Task ParseUncached_LeavesNoTreeOnTheSolution_AndMatchesItsTree()
    {
        const string code = """
            class Foo
            {
            #if FEATURE
                // TODO: active
            #else
                // TODO: inactive
            #endif
            }
            """;
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(), VersionStamp.Create(), "P", "P", LanguageNames.CSharp,
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: ["FEATURE"])));
        var id = DocumentId.CreateNewId(project.Id);
        workspace.AddDocument(DocumentInfo.Create(id, "Foo.cs", filePath: Path.Combine("src", "Foo.cs"),
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(code), VersionStamp.Create()))));
        var document = workspace.CurrentSolution.GetDocument(id)!;

        var parsed = await CommentExtractor.ParseUncachedAsync(document, CancellationToken.None);

        Assert.IsFalse(document.TryGetSyntaxTree(out _), "the solution must not keep the tree (issue #492)");
        var own = await document.GetSyntaxTreeAsync();
        Assert.AreEqual(own!.FilePath, parsed!.FilePath);
        Assert.AreEqual(own.Options, parsed.Options);
        Assert.IsTrue(own.IsEquivalentTo(parsed));
        var comment = CommentExtractor.ExtractComments(parsed).Single();
        Assert.AreEqual("active", comment.Text);
        Assert.AreEqual(4, comment.Line);
        Assert.AreSame(own, await CommentExtractor.ParseUncachedAsync(document, CancellationToken.None),
            "a tree the document already has is not parsed again");
    }
}
