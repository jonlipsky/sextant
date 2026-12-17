using System.Text.RegularExpressions;

namespace Sextant.Indexer;

internal sealed partial class RevisionNormalizer
{
    private readonly Regex? _revision;
    private readonly string? _prefix;

    public RevisionNormalizer(string commit, bool wholeTokensOnly = false)
    {
        if (commit.Length != 40 || !commit.All(char.IsAsciiHexDigit)) return;
        _prefix = commit[..7];
        var prefixes = Enumerable.Range(7, 33).Select(length => commit[..length]);
        _revision = new Regex((wholeTokensOnly ? "" : commit + "|") + @"\b(?:" + string.Join('|', prefixes.Append(commit)) + @")\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public string Normalize(string text) =>
        _prefix != null && text.Contains(_prefix, StringComparison.OrdinalIgnoreCase)
            ? _revision!.Replace(text, "<revision>")
            : text;

    // NuGet records the sandbox's per-job DOTNET_CLI_HOME in restore.configFilePaths.
    // Match only that scratch layout, including stale paths from replayed assets.
    [GeneratedRegex("""\x22[^"\r\n]*-[0-9a-f]{32}[/\\]+dotnet[/\\]+\.nuget[/\\]+NuGet[/\\]+NuGet\.Config\x22""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScratchConfig();

    public static string NormalizeAssets(string text) => ScratchConfig().Replace(text, "\"<sandbox-config>\"");
}
