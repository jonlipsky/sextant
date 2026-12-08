using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace Sextant.Indexer.Tests;

[TestClass]
public sealed class WpfCodeBehindSynthesizerTests
{
    private string _root = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "sextant-wpf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task ReferencedControl_BindsNameFieldAndFindsCallHierarchy()
    {
        var solution = CreateSolution(
            ("Lib", "namespace LibNs { public class WDToolbar { public void Ping() { } } }"),
            ("App", "namespace AppNs { public partial class MainWindow { public void Run() { toolbar.Ping(); } } }"));

        var app = solution.GetProject(solution.ProjectIds.First(p =>
            solution.GetProject(p)!.AssemblyName == "App"))!;
        var lib = solution.GetProject(solution.ProjectIds.First(p =>
            solution.GetProject(p)!.AssemblyName == "Lib"))!;
        solution = solution.AddProjectReference(app.Id, new ProjectReference(lib.Id));

        WriteAppProject(app.FilePath!, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><UseWPF>true</UseWPF><TargetFramework>net10.0-windows</TargetFramework></PropertyGroup>
</Project>
""");
        var xaml = Path.Combine(Path.GetDirectoryName(app.FilePath!)!, "MainWindow.xaml");
        File.WriteAllText(xaml, """
<Window x:Class="AppNs.MainWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:lib="clr-namespace:LibNs;assembly=Lib">
  <lib:WDToolbar x:Name="toolbar" />
</Window>
""");

        var synthesis = WpfCodeBehindSynthesizer.Synthesize(solution);
        solution = synthesis.Solution;
        app = solution.GetProject(app.Id)!;
        var synthetic = app.Documents.Single(d => d.Name.EndsWith(".g.cs", StringComparison.Ordinal));
        var text = (await synthetic.GetTextAsync()).ToString();
        StringAssert.Contains(text, "global::LibNs.WDToolbar toolbar;");

        var compilation = await app.GetCompilationAsync();
        Assert.IsNotNull(compilation);
        var syntaxRoot = await app.Documents.Single(d =>
            d.GetTextAsync().Result.ToString().Contains("toolbar.Ping", StringComparison.Ordinal))
            .GetSyntaxRootAsync();
        var invocation = syntaxRoot!.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var semantic = compilation!.GetSemanticModel(invocation.SyntaxTree);
        var ping = semantic.GetSymbolInfo(invocation).Symbol;
        Assert.IsNotNull(ping);
        Assert.AreEqual("Ping", ping!.Name);

        var callers = await SymbolFinder.FindCallersAsync(ping, solution);
        Assert.IsTrue(callers.Any(c => c.Locations.Any(l => l.SourceTree != null)));
    }

    [TestMethod]
    public void LocalControl_AndPresentationControl_AreResolved()
    {
        var solution = CreateSolution(("App", """
[assembly: System.Windows.Markup.XmlnsDefinition("http://schemas.microsoft.com/winfx/2006/xaml/presentation", "System.Windows.Controls")]
namespace System.Windows.Controls { public class Button { } public class Window { } }
namespace AppNs { public class LocalButton { }
public partial class MainWindow { } }
"""));
        var app = solution.GetProject(solution.ProjectIds.Single())!;
        WriteAppProject(app.FilePath!, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><UseWPF>true</UseWPF><TargetFramework>net10.0-windows</TargetFramework></PropertyGroup>
</Project>
""");
        var xaml = Path.Combine(Path.GetDirectoryName(app.FilePath!)!, "MainWindow.xaml");
        File.WriteAllText(xaml, """
<Window x:Class="AppNs.MainWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:local="clr-namespace:AppNs">
  <local:LocalButton x:Name="localButton" />
  <Button x:Name="okButton" x:FieldModifier="public" />
</Window>
""");

        var text = WpfCodeBehindSynthesizer.Synthesize(solution);
        app = text.Solution.GetProject(app.Id)!;
        var generated = app.Documents.Single(d => d.Name.EndsWith(".g.cs", StringComparison.Ordinal));
        var source = generated.GetTextAsync().Result.ToString();
        StringAssert.Contains(source, "global::AppNs.LocalButton localButton;");
        StringAssert.Contains(source, "public global::System.Windows.Controls.Button okButton;");
        StringAssert.Contains(source, "InitializeComponent");
        StringAssert.Contains(source, "IComponentConnector.Connect");
    }

    [TestMethod]
    public void UnresolvableTag_FallsBackToObject()
    {
        var solution = CreateSolution(("App", "namespace AppNs { public partial class MainWindow { } }"));
        var app = solution.GetProject(solution.ProjectIds.Single())!;
        WriteAppProject(app.FilePath!, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><UseWPF>true</UseWPF><TargetFramework>net10.0-windows</TargetFramework></PropertyGroup>
</Project>
""");
        var xaml = Path.Combine(Path.GetDirectoryName(app.FilePath!)!, "MainWindow.xaml");
        File.WriteAllText(xaml, """
<Window x:Class="AppNs.MainWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:missing="clr-namespace:MissingNs;assembly=MissingLib">
  <missing:UnknownControl x:Name="unknown" />
</Window>
""");

        var synthesis = WpfCodeBehindSynthesizer.Synthesize(solution);
        app = synthesis.Solution.GetProject(app.Id)!;
        var source = app.Documents.Single(d => d.Name.EndsWith(".g.cs", StringComparison.Ordinal))
            .GetTextAsync().Result.ToString();
        StringAssert.Contains(source, "object unknown;");
    }

    [TestMethod]
    [DataRow("<UseWinUI>true</UseWinUI>", false, 0)]
    [DataRow("<TargetPlatformIdentifier>UAP</TargetPlatformIdentifier>", false, 0)]
    [DataRow("", true, 0)]
    [DataRow("", false, 1)]
    public void SynthesisHonorsProjectTypeAndExclusion(string properties, bool excluded, int count)
    {
        var solution = CreateSolution(("App", "namespace AppNs { public partial class MainWindow { } }"));
        var app = solution.Projects.Single();
        // Windows can build the Windows TFM. Use an unavailable workload there to exercise the same exclusion.
        var targetFramework = excluded && OperatingSystem.IsWindows() ? "net10.0-android" : "net10.0-windows";
        var failure = OperatingSystem.IsWindows() ? "NETSDK1147: missing workload" : "XamlCompiler.exe could not run";
        WriteAppProject(app.FilePath!, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <UseWPF>true</UseWPF>
                <TargetFramework>{targetFramework}</TargetFramework>
                {properties}
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(app.FilePath!)!, "MainWindow.xaml"), """
            <Window x:Class="AppNs.MainWindow"
                    xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" />
            """);

        SolutionLoader.LoadFailure[] failures = excluded
            ? [new(app.Id, app.FilePath, failure)]
            : [];
        var result = SolutionLoader.ReconcileLoads([app.FilePath!], solution, failures, [],
            onDiagnostic: null);
        Assert.HasCount(count, result.WpfCodeBehindNotes);
    }

    [TestMethod]
    public void MalformedXaml_IsSkippedWithInfoDiagnosticAndNoLoadFailure()
    {
        var diagnostics = new List<string>();
        var solution = CreateSolution(("App", "namespace AppNs { public partial class MainWindow { } }"));
        var app = solution.GetProject(solution.ProjectIds.Single())!;
        WriteAppProject(app.FilePath!, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><UseWPF>true</UseWPF><TargetFramework>net10.0-windows</TargetFramework></PropertyGroup>
</Project>
""");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(app.FilePath!)!, "Broken.xaml"), "<Window x:Class=\"AppNs.MainWindow\">");

        var synthesis = WpfCodeBehindSynthesizer.Synthesize(solution, diagnostics.Add);

        Assert.AreEqual(0, synthesis.CoveredProjects.Count);
        Assert.IsTrue(diagnostics.Any(d => d.Contains("Skipped malformed or unreadable XAML", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("Msbuild failed when processing the file '/repo/TouchDraw2ForWindows.csproj' with message: The tag 'WDToolbar' does not exist in XML...", true)]
    [DataRow("error MC3074: The tag 'WDSpinner' does not exist in XML namespace 'example'.", true)]
    [DataRow("Unknown build error, 'Could not find a part of the path '/repo/Lib/bin/Debug/net10.0-windows/Lib.dll'. Line 5 Position 10.'", true)]
    [DataRow("The MarkupCompilePass2 target failed.", true)]
    [DataRow("CS0103: The name InitializeComponent does not exist in the current context", false)]
    public void MarkupFailureDetection(string message, bool expected) =>
        Assert.AreEqual(expected, WpfCodeBehindSynthesizer.IsMarkupFailure(message));

    [TestMethod]
    [Timeout(240_000)]
    public async Task SdkWpfSolution_BindsReferencedControlAndWindowMembers()
    {
        if (OperatingSystem.IsWindows())
            Assert.Inconclusive("This fixture exercises the non-Windows design-time WPF load.");

        var lib = Path.Combine(_root, "Lib", "Lib.csproj");
        var app = Path.Combine(_root, "App", "App.csproj");
        var solution = Path.Combine(_root, "Fixture.slnx");
        File.WriteAllText(solution, """
            <Solution><Project Path="App/App.csproj" /><Project Path="Lib/Lib.csproj" /></Solution>
            """);
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <UseWPF>true</UseWPF>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
            </Project>
            """);
        WriteAppProject(lib, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0-windows</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteAppProject(app, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "Lib", "WDToolbar.cs"), """
            namespace LibNs;
            public class WDToolbar : System.Windows.Controls.Control { public void Ping() { } }
            """);
        File.WriteAllText(Path.Combine(_root, "App", "MainWindow.xaml.cs"), """
            namespace AppNs;
            internal partial class MainWindow
            {
                public void Run()
                {
                    InitializeComponent();
                    toolbar.Ping();
                    this.Close();
                }
            }
            """);
        File.WriteAllText(Path.Combine(_root, "App", "MainWindow.xaml"), """
            <Window x:Class="AppNs.MainWindow"
                    xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:lib="clr-namespace:LibNs;assembly=Lib">
              <Grid><lib:WDToolbar x:Name="toolbar" /><Slider x:Name="slider" /></Grid>
            </Window>
            """);

        File.WriteAllText(Path.Combine(_root, "nuget.config"), """
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
            </configuration>
            """);

        // App's ProjectReference restores Lib in the same graph. Restoring the solution also presents
        // Lib as a separate entry point and can make NuGet write the same assets file twice.
        var restoreInfo = BoundedProcess.CreateDotnetRestoreStartInfo(app, _root);
        var restoreLog = Path.Combine(_root, "restore.log");
        // Keep the tiny restore in one MSBuild process so no worker can inherit the output pipes.
        restoreInfo.ArgumentList.Add("-maxcpucount:1");
        restoreInfo.ArgumentList.Add("-tl:off");
        restoreInfo.ArgumentList.Add($"-flp:logfile={restoreLog};errorsonly");

        // A previous workspace test may have registered MSBuildLocator in this test host.
        // Let the child CLI resolve its own SDK, as the service restore does.
        foreach (var variable in new[] { "MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBuildLoadMicrosoftTargetsReadOnly" })
            restoreInfo.Environment.Remove(variable);
        var restore = await Task.Run(() => BoundedProcess.Run(restoreInfo, TimeSpan.FromMinutes(2)));
        if (!restore.Succeeded)
        {
            var fileLog = File.Exists(restoreLog) ? File.ReadAllText(restoreLog) : "(MSBuild did not create the log)";
            Assert.Fail($"{restore.Describe()}\n--- MSBuild restore errors ---\n{fileLog}");
        }

        if (!MSBuildLocator.IsRegistered)
            MSBuildLocator.RegisterDefaults();

        var diagnostics = new List<string>();
        using var loadDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var load = await SolutionLoader.LoadSolutionResilientlyAsync(solution, diagnostics.Add, loadDeadline.Token)
            .WaitAsync(TimeSpan.FromSeconds(70));
        using var workspace = load.Solution.Workspace;
        var project = load.Solution.Projects.Single(p => p.FilePath == app);
        Assert.IsTrue(project.Documents.Any(d => d.Name == "App.GlobalUsings.g.cs"));
        Assert.IsTrue(diagnostics.Any(WpfCodeBehindSynthesizer.IsMarkupFailure), string.Join(Environment.NewLine, diagnostics));
        Assert.IsFalse(load.DegradedProjects.Any(p => p.ProjectPath == app), string.Join(Environment.NewLine, diagnostics));
        Assert.IsTrue(load.WpfCodeBehindNotes.Any(n => n.Contains("App: synthesized", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, diagnostics));
        Assert.HasCount(0, load.SkippedProjects);

        var document = project.Documents.Single(d => d.Name == "MainWindow.xaml.cs");
        var root = (await document.GetSyntaxRootAsync())!;
        var model = (await document.GetSemanticModelAsync())!;
        var methods = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(i => (IMethodSymbol?)model.GetSymbolInfo(i).Symbol).ToArray();
        Assert.AreEqual("InitializeComponent", methods[0]?.Name);
        Assert.AreEqual("LibNs.WDToolbar", methods[1]?.ContainingType.ToDisplayString());
        Assert.AreEqual("System.Windows.Window", methods[2]?.ContainingType.ToDisplayString());
        var window = model.Compilation.GetTypeByMetadataName("AppNs.MainWindow")!;
        Assert.AreEqual(Microsoft.CodeAnalysis.Accessibility.Internal, window.DeclaredAccessibility);
        Assert.AreEqual("System.Windows.Controls.Slider", ((IFieldSymbol)window.GetMembers("slider").Single()).Type.ToDisplayString());

        Assert.AreEqual("System.Windows.Window", window.BaseType!.ToDisplayString());
        var compilation = (await project.GetCompilationAsync())!;
        var generated = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith(
            "SextantWpfCodeBehind.g.cs", StringComparison.Ordinal));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.HasCount(0, errors, string.Join(Environment.NewLine, errors.AsEnumerable()));

        var counts = Measure(compilation, root);
        Assert.IsTrue(counts.NamesExamined > 0);
        Assert.AreEqual(0L, counts.UnboundNames);
        Assert.AreEqual(0L, counts.UnboundInvocations);
        var withoutSynthesis = Measure(compilation.RemoveSyntaxTrees(generated), root);
        CollectionAssert.IsSubsetOf(new[] { "InitializeComponent", "toolbar" },
            withoutSynthesis.UnboundNameSamples.Samples(_root).Select(s => s.Name).ToArray());
        Assert.IsTrue(withoutSynthesis.UnboundInvocations > 0);

        var detached = CompilationWindows.Detach(load.Solution)!;
        using var detachedWorkspace = detached.Workspace;
        var skeleton = (await new SkeletonCache(load.Solution).BuildAsync([project.Id], CancellationToken.None))!.Value;
        using var skeletonWorkspace = skeleton.Solution.Workspace;
        foreach (var rebuilt in new[] { detached, skeleton.Solution })
        {
            var rebuiltProject = rebuilt.GetProject(project.Id)!;
            var rebuiltRoot = (await rebuilt.GetDocument(document.Id)!.GetSyntaxRootAsync())!;
            var rebuiltCompilation = (await rebuiltProject.GetCompilationAsync())!;
            var rebuiltCounts = Measure(rebuiltCompilation, rebuiltRoot);
            Assert.AreEqual(counts.NamesExamined, rebuiltCounts.NamesExamined);
            Assert.AreEqual(0L, rebuiltCounts.UnboundNames);
            Assert.AreEqual(0L, rebuiltCounts.UnboundInvocations);
        }


        DocumentContributionSet Measure(Compilation input, SyntaxNode root)
        {
            var sink = new DocumentContributionSet();
            DocumentSemanticExtractor.ExtractDocument(root, input.GetSemanticModel(root.SyntaxTree),
                document.FilePath!, sink, includeDataflow: false);
            return sink;
        }

        var symbols = await SymbolExtractor.ExtractFromProjectAsync(project, 1);
        Assert.IsTrue(symbols.Any(s => s.SymbolKey == "M:AppNs.MainWindow.Run"));
        Assert.IsFalse(symbols.Any(s => s.SymbolKey.Contains("InitializeComponent", StringComparison.Ordinal)
            || s.SymbolKey.Contains("toolbar", StringComparison.Ordinal) || s.SymbolKey.Contains("slider", StringComparison.Ordinal)));
        Console.WriteLine(string.Join(Environment.NewLine, diagnostics));
    }

    private Solution CreateSolution(params (string Name, string Source)[] projects)
    {
        var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        foreach (var (name, source) in projects)
        {
            var projectId = ProjectId.CreateNewId();
            var projectPath = Path.Combine(_root, name, name + ".csproj");
            var sourcePath = Path.Combine(_root, name, name + ".cs");
            Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
            solution = solution
                .AddProject(projectId, name, name, LanguageNames.CSharp)
                .WithProjectFilePath(projectId, projectPath)
                .WithProjectAssemblyName(projectId, name)
                .WithProjectCompilationOptions(projectId,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithProjectMetadataReferences(projectId,
                    [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)])
                .AddDocument(DocumentId.CreateNewId(projectId), name + ".cs",
                    SourceText.From(source), filePath: sourcePath);
        }
        return solution;
    }

    private static void WriteAppProject(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
