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
    public async Task ServiceLoaderBindsPlatformLibrary(string platform)
    {
        var root = PlatformReferencePacks.DefaultDotnetRoot();
        var target = PlatformReferencePacks.ParseTarget($"net10.0-{platform}");
        Assert.IsNotNull(target);
        var options = new PlatformPackOptions();
        if (root is null || PlatformReferencePacks.ResolvePack(root, target) is not { } pack
            || await PlatformReferencePacks.LocateAsync(pack, 10, options, root, null, CancellationToken.None) is null)
            Assert.Inconclusive($"The .NET 10 {platform} manifest or reference pack is unavailable offline.");

        if (!MSBuildLocator.IsRegistered)
            MSBuildLocator.RegisterDefaults();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var solution = Path.Combine(dir.FullName, "App.slnx");
            File.WriteAllText(solution, """<Solution><Project Path="App.csproj" /></Solution>""");
            File.WriteAllText(Path.Combine(dir.FullName, "App.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0-{platform}</TargetFramework></PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(dir.FullName, "View.cs"), platform switch
            {
                "android" => "class View : Android.App.Activity { Android.Widget.TextView Label => new(this); }",
                "macos" => "class View { nfloat Width(CoreGraphics.CGRect rect) => rect.Width; }",
                _ => """
                    using UIKit;
                    class View : UIView {
                        nfloat Width(CoreGraphics.CGRect rect) => rect.Width;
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
            Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
