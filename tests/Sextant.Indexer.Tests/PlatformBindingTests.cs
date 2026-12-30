using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;

namespace Sextant.Indexer.Tests;

[TestClass, DoNotParallelize]
public sealed class PlatformBindingTests
{
    [TestMethod]
    [DataRow("ios")]
    [DataRow("android")]
    [DataRow("maccatalyst")]
    [DataRow("macos")]
    public Task ServiceLoaderBindsPlatformLibrary(string platform)
        => CheckBinding(platform, "enable", "", "", []);

    [TestMethod]
    [DataRow("disable", "", "", "Activity,TextView,Bundle")]
    [DataRow("true", "true", "", "Activity,TextView,Bundle")]
    [DataRow("true", "", "Android.Widget;Android.OS.Bundle", "TextView,Bundle")]
    public Task FallbackRespectsImplicitImportSettings(string implicitUsings, string disableImports, string remove, string missing)
        => CheckBinding("android", implicitUsings, disableImports, remove, missing.Split(','));

    private static async Task CheckBinding(string platform, string implicitUsings, string disableImports, string remove, string[] missing)
    {
        var root = PlatformReferencePacks.DefaultDotnetRoot();
        var target = PlatformReferencePacks.ParseTarget($"net10.0-{platform}");
        Assert.IsNotNull(target);
        var options = new PlatformPackOptions();
        if (root is null || PlatformReferencePacks.ResolvePack(root, target) is not { } pack
            || await PlatformReferencePacks.LocateAsync(pack, 10, options, root, null, CancellationToken.None) is null)
            Assert.Inconclusive($"The .NET 10 {platform} manifest or reference pack is unavailable offline.");

        if (missing.Length > 0 && PlatformReferencePacks.IsWorkloadInstalled(root, platform))
            Assert.Inconclusive("The Android workload is installed, so the fallback is inactive.");

        if (!MSBuildLocator.IsRegistered)
            MSBuildLocator.RegisterDefaults();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var solution = Path.Combine(dir.FullName, "App.slnx");
            File.WriteAllText(solution, """<Solution><Project Path="App.csproj" /></Solution>""");
            File.WriteAllText(Path.Combine(dir.FullName, "App.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0-{platform}</TargetFramework>
                    <ImplicitUsings>{implicitUsings}</ImplicitUsings>
                    <DisableImplicitNamespaceImports>{disableImports}</DisableImplicitNamespaceImports>
                  </PropertyGroup>
                  {(remove.Length == 0 ? "" : $"<ItemGroup><Using Remove=\"{remove}\" /></ItemGroup>")}
                </Project>
                """);
            File.WriteAllText(Path.Combine(dir.FullName, "View.cs"), platform switch
            {
                "android" => "class View : Activity { TextView Label => new(this); Bundle State => new(); }",
                "macos" => "class View { void Draw(CGContext context, NSNumber number, NSFont font) { } nfloat Width(CGRect rect) => rect.Width; }",
                _ => """
                    class View : UIView {
                        void Draw(CGContext context, CGBlendMode mode, NSNumber number, UIFont font) { }
                        nfloat Width(CGRect rect) => rect.Width;
                        void Align(UIView other) => LeftAnchor.ConstraintEqualTo(other.LeftAnchor);
                    }
                    """
            });
            var load = await MultiSolutionLoader.LoadAsync([solution], Console.WriteLine,
                platformPacks: options, enableAppleRestoreTargeting: true);
            var compilation = await load.Solution.Projects.Single().GetCompilationAsync();
            Assert.IsNotNull(compilation);
            Assert.IsNotNull(compilation.GetTypeByMetadataName("View"));
            var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            if (missing.Length > 0)
            {
                Assert.AreEqual(1, load.PlatformPackBindings.Count);
                var unresolved = errors.Where(d => d.Id == "CS0246")
                    .Select(d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan)).ToArray();
                CollectionAssert.AreEquivalent(missing, unresolved, string.Join(Environment.NewLine, errors));
                return;
            }
            Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
