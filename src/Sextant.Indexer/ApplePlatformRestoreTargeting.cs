using System.Security.Cryptography;
using System.Text;

namespace Sextant.Indexer;

internal static class ApplePlatformRestoreTargeting
{
    private const string BeforeTargetFrameworkInferenceTargets = "BeforeTargetFrameworkInferenceTargets";
    private static readonly object FileGate = new();

    internal static IReadOnlyList<KeyValuePair<string, string>> PropertiesFor(string? dotnetRoot)
    {
        if (string.IsNullOrWhiteSpace(dotnetRoot) || !Directory.Exists(dotnetRoot))
            return [];

        var defaults = PlatformReferencePacks.ResolveDefaultTargets(dotnetRoot)
            .Where(target => !PlatformReferencePacks.IsWorkloadInstalled(dotnetRoot, target.Platform))
            .ToList();
        if (defaults.Count == 0)
            return [];

        var props = GenerateProps(defaults);
        if (props.Length == 0)
            return [];

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(props))).ToLowerInvariant();
        var directory = Path.Combine(Path.GetTempPath(), "sextant-apple-restore");
        var path = Path.Combine(directory, hash + ".props");
        lock (FileGate)
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(directory);
                var staging = path + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(staging, props, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    try
                    {
                        File.Move(staging, path);
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                    }
                }
                finally
                {
                    if (File.Exists(staging))
                        File.Delete(staging);
                }
            }
        }

        return [new(BeforeTargetFrameworkInferenceTargets, path)];
    }

    internal static string GenerateProps(IReadOnlyList<PlatformPackDefaultTarget> defaults)
    {
        var lines = new List<string> { "<Project>" };
        foreach (var target in defaults.OrderBy(t => t.DotnetMajor).ThenBy(t => t.Platform.Tfm, StringComparer.Ordinal))
        {
            var tfms = new[]
            {
                $"net{target.DotnetMajor}-{target.Platform.Tfm}",
                $"net{target.DotnetMajor}.0-{target.Platform.Tfm}"
            };
            var condition = string.Join(" Or ", tfms.Select(tfm => $"'$(TargetFramework)' == '{tfm}'"));
            lines.Add($"  <PropertyGroup Condition=\"{condition}\">");
            lines.Add($"    <TargetPlatformVersion Condition=\"'$(TargetPlatformVersion)' == ''\">{target.PlatformVersion}</TargetPlatformVersion>");
            lines.Add("    <UseAppHost>false</UseAppHost>");
            lines.Add("  </PropertyGroup>");
        }
        lines.Add("</Project>");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }
}
