using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using System.Security;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Sextant.Indexer;

/// <summary>Best-effort XAML code-behind synthesis for Linux design-time WPF loads.</summary>
internal sealed record WpfCodeBehindSynthesis(
    Solution Solution,
    IReadOnlyList<string> Notes,
    IReadOnlySet<ProjectId> CoveredProjects);

internal static class WpfCodeBehindSynthesizer
{
    internal const string SyntheticDocumentSuffix = ".SextantWpfCodeBehind.g.cs";

    private const long MaxXamlBytes = 1024 * 1024;
    private const string XamlXNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    internal static WpfCodeBehindSynthesis Synthesize(
        Solution solution,
        Action<string>? onDiagnostic = null,
        IReadOnlySet<ProjectId>? excluded = null)
    {
        var covered = new HashSet<ProjectId>();
        var notes = new List<string>();
        var types = new WpfXamlTypeCatalog();

        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.CSharp))
        {
            if (excluded?.Contains(project.Id) == true || Path.GetDirectoryName(project.FilePath) is not { } projectDir)
                continue;
            var projectXml = TryParseXaml(project.FilePath!, out var xml, out _) ? xml : null;
            bool Enabled(string name) => projectXml?.Descendants().Any(e => e.Name.LocalName == name
                && string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)) == true;
            if (Enabled("UseWinUI") || Enabled("UseUWP")
                || projectXml?.Descendants().Any(e =>
                    (e.Name.LocalName == "TargetPlatformIdentifier" && e.Value.Trim().Equals("UAP", StringComparison.OrdinalIgnoreCase))
                    || e.Attributes().Any(a => a.Name.LocalName is "Include" or "Update"
                        && a.Value.StartsWith("Microsoft.WindowsAppSDK", StringComparison.OrdinalIgnoreCase))) == true
                || project.MetadataReferences.Any(r => Path.GetFileNameWithoutExtension(r.Display)
                    is "Microsoft.WinUI" or "Windows" or "Microsoft.UI.Xaml"))
                continue;
            var useWpf = Enabled("UseWPF");

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var obj = Path.Combine(projectDir, "obj") + Path.DirectorySeparatorChar;
            var generatedPaths = project.Documents.Select(d => d.FilePath).OfType<string>()
                .Where(path => path.StartsWith(obj, pathComparison)
                    && (path.EndsWith(".g.cs", pathComparison) || path.EndsWith(".g.i.cs", pathComparison))).ToArray();
            var classes = new List<string>();
            var seenClasses = new HashSet<string>(StringComparer.Ordinal);
            var complete = true;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var resolve = new Lazy<WpfXamlTypeCatalog.ProjectTypes>(() => types.ForProject(project));
            var files = project.AdditionalDocuments.Where(d =>
                d.FilePath?.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) == true)
                .Select(d => d.FilePath!).ToArray();
            foreach (var xamlPath in (files.Length > 0 ? files : EnumerateXaml(projectDir))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                if (!TryParseXaml(xamlPath, out var root, out var error))
                {
                    complete = false;
                    if (useWpf)
                        onDiagnostic?.Invoke($"Skipped malformed or unreadable XAML '{xamlPath}': {error}");
                    continue;
                }

                if (!useWpf && root.Name.NamespaceName != "http://schemas.microsoft.com/winfx/2006/xaml/presentation")
                    continue;

                var xClass = root.Attribute(XName.Get("Class", XamlXNamespace))?.Value
                    ?? root.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2009/xaml"))?.Value;
                if (string.IsNullOrWhiteSpace(xClass))
                    continue;
                if (!xClass.Split('.').All(SyntaxFacts.IsValidIdentifier))
                {
                    complete = false;
                    continue;
                }
                if (!seenClasses.Add(xClass))
                    continue;

                var declarations = types.Source(project).Classes[xClass];
                if (declarations.Any(c => c.HasInitializeComponent)
                    || HasGeneratedDocument(generatedPaths, Path.GetRelativePath(projectDir, xamlPath), pathComparison))
                    continue;

                var fields = new List<(string Modifier, string Type, string Name)>();
                var seenFields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var element in root.DescendantsAndSelf())
                {
                    var name = element.Attribute(XName.Get("Name", XamlXNamespace))?.Value
                        ?? element.Attribute("Name")?.Value;
                    if (string.IsNullOrWhiteSpace(name) || !SyntaxFacts.IsValidIdentifier(name) || !seenFields.Add(name))
                        continue;

                    var modifier = element.Attribute(XName.Get("FieldModifier", XamlXNamespace))?.Value ?? "internal";
                    fields.Add((FieldModifier(modifier), resolve.Value.Resolve(element), name));
                }

                var baseType = resolve.Value.Resolve(root);
                complete &= baseType != "object";
                var explicitAccess = declarations.Any(c => c.HasExplicitAccess);
                var classModifier = root.Attribute(XName.Get("ClassModifier", XamlXNamespace))?.Value;
                var publicByDefault = classModifier == null || FieldModifier(classModifier) == "public";
                classes.Add(GeneratePartialClass(xClass, baseType, !explicitAccess && publicByDefault, fields));
            }

            if (classes.Count == 0)
                continue;

            var syntheticName = project.Name + SyntheticDocumentSuffix;
            solution = solution.AddDocument(DocumentId.CreateNewId(project.Id), syntheticName,
                SourceText.From(string.Join("\n\n", classes)), filePath: Path.Combine(projectDir, "obj", syntheticName));
            if (complete)
                covered.Add(project.Id);
            var count = classes.Count;
            notes.Add($"{project.Name}: synthesized WPF code-behind for {count} XAML " +
                      (count == 1 ? "class" : "classes") +
                      " because the markup compiler did not provide generated code-behind.");
            onDiagnostic?.Invoke($"WPF code-behind synthesized for '{project.Name}' ({count} class(es), {watch.ElapsedMilliseconds} ms).");
        }

        return new WpfCodeBehindSynthesis(solution, notes, covered);
    }

    // MSBuildWorkspace can drop MC1000 and retain just the markup compiler's
    // missing-reference message and XAML line/position.
    internal static bool IsMarkupFailure(string? message) =>
        message != null && Regex.IsMatch(message,
            @"\bMC[0-9]{4}\b|The tag '[^']+' does not exist in XML(?: namespace|\.{3})|\bMarkupCompilePass[12]\b"
                + @"|Unknown build error, 'Could not find (?:a part of the path|file) '[^']+\.dll'\. Line [0-9]+ Position [0-9]+\.'",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> EnumerateXaml(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.xaml"))
            yield return file;

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (Path.GetFileName(child) is "obj" or "bin" or ".git"
                || File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint)
                || Directory.EnumerateFiles(child, "*.*proj").Any())
                continue;
            foreach (var file in EnumerateXaml(child))
                yield return file;
        }
    }

    private static bool HasGeneratedDocument(string[] generatedPaths, string relativeXamlPath, StringComparison comparison)
    {
        var suffix = Path.DirectorySeparatorChar + Path.ChangeExtension(relativeXamlPath, null);
        return generatedPaths.Any(path => path.EndsWith(suffix + ".g.cs", comparison)
            || path.EndsWith(suffix + ".g.i.cs", comparison));
    }

    private static bool TryParseXaml(
        string path,
        out XElement root,
        out string error)
    {
        root = null!;
        error = string.Empty;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "file not found";
                return false;
            }
            if (info.Length > MaxXamlBytes)
            {
                error = $"file exceeds {MaxXamlBytes} bytes";
                return false;
            }
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = MaxXamlBytes
            };
            using var reader = XmlReader.Create(path, settings);
            root = XDocument.Load(reader, LoadOptions.None).Root!;
            if (root == null)
            {
                error = "document has no root element";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException
                                    or SecurityException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string FieldModifier(string modifier)
    {
        var compact = modifier.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return compact.ToLowerInvariant() switch
        {
            "public" => "public",
            "protected" => "protected",
            "private" => "private",
            "internal" or "assembly" or "friend" or "notpublic" => "internal",
            "protectedinternal" or "famORassem" => "protected internal",
            "privateprotected" or "famANDassem" => "private protected",
            _ => "private"
        };
    }

    private static string GeneratePartialClass(
        string xClass,
        string baseType,
        bool isPublic,
        IReadOnlyList<(string Modifier, string Type, string Name)> fields)
    {
        var dot = xClass.LastIndexOf('.');
        var namespaceName = dot > 0 ? xClass[..dot] : null;
        var className = dot > 0 ? xClass[(dot + 1)..] : xClass;
        var body = new List<string>();
        foreach (var field in fields)
            body.Add($"        {field.Modifier} {field.Type} {field.Name};");
        body.Add("        public void InitializeComponent() { }");
        body.Add("        void global::System.Windows.Markup.IComponentConnector.Connect(int connectionId, object target) { }");

        var bases = baseType == "object" ? "" : baseType + ", ";
        var access = isPublic ? "public " : "";
        var classDeclaration =
            $"    {access}partial class {className} : {bases}global::System.Windows.Markup.IComponentConnector\n" +
            "    {\n" +
            string.Join("\n", body) +
            "\n    }";
        if (namespaceName == null)
            return classDeclaration;
        return $"namespace {namespaceName}\n{{\n" + classDeclaration + "\n}";
    }
}
