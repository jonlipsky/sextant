using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sextant.Indexer;

public static class CommentExtractor
{
    private static readonly Regex TagPattern = new(
        @"//\s*(TODO|HACK|FIXME|BUG|NOTE|UNDONE)\b[:\s]*(.*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MultiLineTagPattern = new(
        @"/\*.*?(TODO|HACK|FIXME|BUG|NOTE|UNDONE)\b[:\s]*(.*?)(?:\*/|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// The document's syntax tree, parsed for this caller alone. <see cref="Document.GetSyntaxTreeAsync"/> keeps the
    /// tree on the solution, so walking a large repository once held every tree of it until the job ended: 1.7 GiB
    /// on 257 projects (issue #492). A tree the document already has is used as is.
    /// </summary>
    internal static async Task<SyntaxTree?> ParseUncachedAsync(Document document, CancellationToken cancellationToken)
    {
        if (document.TryGetSyntaxTree(out var cached))
            return cached;
        if (document.Project.ParseOptions is not CSharpParseOptions options)
            return await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        return CSharpSyntaxTree.ParseText(
            text, options.WithKind(document.SourceCodeKind), document.FilePath ?? document.Name, cancellationToken);
    }

    public static List<CommentEntry> ExtractComments(SyntaxTree syntaxTree)
    {
        var root = syntaxTree.GetRoot();
        var results = new List<CommentEntry>();

        foreach (var trivia in root.DescendantTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
                continue;

            var text = trivia.ToString();
            var pattern = trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                ? TagPattern
                : MultiLineTagPattern;

            var match = pattern.Match(text);
            if (!match.Success) continue;

            var line = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            results.Add(new CommentEntry
            {
                FilePath = syntaxTree.FilePath,
                Line = line,
                Tag = match.Groups[1].Value.ToUpperInvariant(),
                Text = match.Groups[2].Value.Trim()
            });
        }

        return results;
    }
}

public sealed class CommentEntry
{
    public required string FilePath { get; init; }
    public int Line { get; init; }
    public required string Tag { get; init; }
    public required string Text { get; init; }
}
