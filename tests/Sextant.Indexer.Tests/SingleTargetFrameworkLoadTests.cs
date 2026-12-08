using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;

namespace Sextant.Indexer.Tests;

[TestClass]
public sealed class SingleTargetFrameworkLoadTests
{
    [TestMethod]
    public async Task SingleFrameworkInPluralProperty_LoadsSharedSourcesAndFrameworkReferences()
    {
        var root = Directory.CreateTempSubdirectory("sextant-shared-");
        try
        {
            var app = root.CreateSubdirectory("App");
            var shared = root.CreateSubdirectory("Shared");
            var projectPath = Path.Combine(app.FullName, "App.csproj");
            File.WriteAllText(projectPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFrameworks>netstandard2.0;</TargetFrameworks></PropertyGroup>
                  <Import Project="..\Shared\Shared.projitems" Label="Shared"
                          Condition="Exists('..\Shared\Shared.projitems')" />
                </Project>
                """);
            File.WriteAllText(Path.Combine(shared.FullName, "Shared.projitems"), """
                <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                  <ItemGroup><Compile Include="$(MSBuildThisFileDirectory)License.cs" /></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(shared.FullName, "License.cs"),
                "public class License { public System.DateTime Date; public System.Xml.Linq.XElement Data; }");
            var restoreInfo = BoundedProcess.CreateDotnetRestoreStartInfo(projectPath, root.FullName);
            foreach (var variable in new[] { "MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBuildLoadMicrosoftTargetsReadOnly" })
                restoreInfo.Environment.Remove(variable);
            restoreInfo.ArgumentList.Add("-p:NuGetAudit=false");
            var restore = await Task.Run(() => BoundedProcess.Run(restoreInfo, TimeSpan.FromMinutes(1)));
            Assert.IsTrue(restore.Succeeded, restore.Describe());

            if (!MSBuildLocator.IsRegistered)
                MSBuildLocator.RegisterDefaults();

            var diagnostics = new List<string>();
            var load = await SolutionLoader.LoadProjectsResilientlyAsync([projectPath], diagnostics.Add);
            using var workspace = load.Solution.Workspace;
            Assert.HasCount(1, load.Solution.ProjectIds, string.Join(Environment.NewLine, diagnostics.Concat(
                load.Solution.Projects.Select(p => $"{p.Name}: {p.Documents.Count()} documents, {p.MetadataReferences.Count} references"))));

            var project = load.Solution.Projects.Single();
            Assert.IsTrue(project.Documents.Any(d => d.Name == "License.cs"));
            var compilation = (await project.GetCompilationAsync())!;
            var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
            Assert.IsFalse(errors.Any(), string.Join(Environment.NewLine, diagnostics.Concat(errors.Select(e => e.ToString()))));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
