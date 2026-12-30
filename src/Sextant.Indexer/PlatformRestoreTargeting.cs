using System.Security.Cryptography;
using System.Text;

namespace Sextant.Indexer;

internal static class PlatformRestoreTargeting
{
    private const string BeforeTargetFrameworkInferenceTargets = "BeforeTargetFrameworkInferenceTargets";
    private static readonly object FileGate = new();

    internal static IReadOnlyList<KeyValuePair<string, string>> PropertiesFor(string? dotnetRoot, bool apple, bool android, bool enableImplicitImports)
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
        var targeting = new KeyValuePair<string, string>(BeforeTargetFrameworkInferenceTargets, WriteProps(props));
        if (!enableImplicitImports)
            return [targeting];

        // Using items must precede project and Directory.Build.props removals. MSBuild evaluates
        // item conditions after properties, so the final TFM and opt-outs are available here.
        return [
            targeting,
            new("CustomBeforeDirectoryBuildProps", WriteProps(ImplicitImports(defaults, androidDefault)))
        ];
    }

    private static string ImplicitImports(IReadOnlyList<PlatformPackDefaultTarget> defaults, bool android)
    {
        // Ref packs contain assemblies only. Mirror Microsoft.{platform}.Sdk.ImplicitNamespaceImports.props
        // (Apple 26.0.11017) and Sdk/AutoImport.props (Microsoft.Android.Sdk 36.1.30).
        // Bundle is an alias: importing all of Android.OS introduces ambiguous names.
        var lines = new List<string> { "<Project>" };
        void Add(int major, string platform, params string[] namespaces)
        {
            var suffix = platform == "android" ? @"(36(\.0)?)?" : "[0-9.]*";
            lines.Add($"""
                  <ItemGroup Condition="'$(Language)' == 'C#' And '$(DisableImplicitNamespaceImports)' != 'true'
                      And ('$(ImplicitUsings)' == 'true' Or '$(ImplicitUsings)' == 'enable')
                      And $([System.Text.RegularExpressions.Regex]::IsMatch('$(TargetFramework)', '(?i)^net{major}(\.0)?-{platform}{suffix}$'))">
                """);
            foreach (var ns in namespaces)
                lines.Add($"    <Using Include=\"{ns}\" Platform=\"{platform}\" />");
            if (platform == "android")
                lines.Add("""    <Using Include="Android.OS.Bundle" Alias="Bundle" Platform="Android" />""");
            lines.Add("  </ItemGroup>");
        }

        foreach (var target in defaults)
        {
            var platform = target.Platform.Tfm;
            Add(target.DotnetMajor, platform, "CoreGraphics", "Foundation", platform == "macos" ? "AppKit" : "UIKit");
        }
        if (android)
            Add(10, "android", "Android.App", "Android.Widget");
        lines.Add("</Project>");
        return string.Join(Environment.NewLine, lines);
    }

    private static string WriteProps(string props)
    {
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

        return path;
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
