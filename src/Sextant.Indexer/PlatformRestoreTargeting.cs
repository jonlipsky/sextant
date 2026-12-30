using System.Security.Cryptography;
using System.Text;

namespace Sextant.Indexer;

internal static class PlatformRestoreTargeting
{
    private const string BeforeTargetFrameworkInferenceTargets = "BeforeTargetFrameworkInferenceTargets";
    private static readonly object FileGate = new();

    internal static IReadOnlyList<KeyValuePair<string, string>> PropertiesFor(string? dotnetRoot, bool apple, bool android)
    {
        if (string.IsNullOrWhiteSpace(dotnetRoot) || !Directory.Exists(dotnetRoot))
            return [];

        var defaults = apple ? PlatformReferencePacks.ResolveDefaultTargets(dotnetRoot)
            .Where(target => !PlatformReferencePacks.IsWorkloadInstalled(dotnetRoot, target.Platform))
            .ToList() : [];
        var androidDefault = android && !PlatformReferencePacks.IsWorkloadInstalled(dotnetRoot, "android");
        if (defaults.Count == 0 && !androidDefault)
            return [];

        var props = GenerateProps(defaults, androidDefault);
        if (props.Length == 0)
            return [];

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(props))).ToLowerInvariant();
        var directory = Path.Combine(Path.GetTempPath(), "sextant-platform-restore");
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

    internal static string GenerateProps(IReadOnlyList<PlatformPackDefaultTarget> defaults, bool androidDefault)
    {
        var lines = new List<string> { "<Project>" };
        void AddTarget(int major, string platform, string version)
        {
            var condition = $"'$(TargetFramework)' == 'net{major}-{platform}' Or '$(TargetFramework)' == 'net{major}.0-{platform}'";
            lines.Add($"  <PropertyGroup Condition=\"{condition}\">");
            lines.Add($"    <TargetPlatformVersion Condition=\"'$(TargetPlatformVersion)' == ''\">{version}</TargetPlatformVersion>");
            lines.Add("    <UseAppHost>false</UseAppHost>");
            lines.Add("  </PropertyGroup>");
        }

        foreach (var target in defaults.OrderBy(t => t.DotnetMajor).ThenBy(t => t.Platform.Tfm, StringComparer.Ordinal))
        {
            AddTarget(target.DotnetMajor, target.Platform.Tfm, target.PlatformVersion);
            // The Apple SDK normally generates this alias in GenerateGlobalnfloatUsing.
            if (target.DotnetMajor >= 6)
            {
                var platform = target.Platform.Tfm;
                lines.Add($"""
                      <ItemGroup Condition="'$(Language)' == 'C#' And '$(NoNFloatUsing)' != 'true'
                          And $([System.Text.RegularExpressions.Regex]::IsMatch('$(LangVersion)', '(?i)^(default|latest|latestMajor|preview|[1-9][0-9]+(\.0)?)?$'))
                          And $([System.Text.RegularExpressions.Regex]::IsMatch('$(TargetFramework)', '(?i)^net{target.DotnetMajor}(\.0)?-{platform}[0-9.]*$'))">
                        <Using Include="System.Runtime.InteropServices.NFloat" Alias="nfloat" />
                      </ItemGroup>
                    """);
            }
        }

        // API 36 is the .NET 10 SDK default for net10.0-android.
        if (androidDefault)
            AddTarget(10, "android", "36.0");
        lines.Add("</Project>");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }
}
