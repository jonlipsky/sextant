using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
    IReadOnlySet<ProjectId> SynthesizedProjects);

internal static class WpfCodeBehindSynthesizer
{
    private const long MaxXamlBytes = 1024 * 1024;
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlXNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    internal static WpfCodeBehindSynthesis Synthesize(
        Solution solution,
        Action<string>? onDiagnostic = null)
    {
        var synthesized = new HashSet<ProjectId>();
        var notes = new List<string>();

        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList())
        {
            if (!IsUseWpfProject(project))
                continue;
            if (HasRealGeneratedCodeBehind(project))
                continue;

            var projectPath = project.FilePath;
            if (string.IsNullOrWhiteSpace(projectPath))
                continue;
            var projectDir = Path.GetDirectoryName(projectPath);
            if (string.IsNullOrWhiteSpace(projectDir))
                continue;

            var xamlFiles = Directory.Exists(projectDir)
                ? Directory.EnumerateFiles(projectDir, "*.xaml", SearchOption.AllDirectories)
                    .Where(IsProjectItem)
                    .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                        StringComparison.OrdinalIgnoreCase)
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                            StringComparison.OrdinalIgnoreCase))
                : [];

            var classes = new List<string>();
            foreach (var xamlPath in xamlFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!TryParseXaml(xamlPath, out var root, out var error))
                {
                    onDiagnostic?.Invoke($"Skipped malformed or unreadable XAML '{xamlPath}': {error}");
                    continue;
                }

                if (root.Name.LocalName is not ("Page" or "Application" or "Window" or "UserControl"))
                    continue;

                var xClass = root.Attribute(XName.Get("Class", XamlXNamespace))?.Value
                    ?? root.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2009/xaml"))?.Value;
                if (string.IsNullOrWhiteSpace(xClass))
                    continue;

                var fields = new List<(string Modifier, string Type, string Name)>();
                var seenFields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var element in root.DescendantsAndSelf())
                {
                    var name = element.Attribute(XName.Get("Name", XamlXNamespace))?.Value
                        ?? element.Attribute("Name")?.Value;
                    if (string.IsNullOrWhiteSpace(name) || !SyntaxFacts.IsValidIdentifier(name))
                        continue;
                    if (!seenFields.Add(name))
                        continue;

                    var modifier = element.Attribute(XName.Get("FieldModifier", XamlXNamespace))?.Value
                        ?? "private";
                    var type = ResolveElementType(solution, project, element);
                    fields.Add((FieldModifier(modifier), type, name));
                }

                classes.Add(GeneratePartialClass(xClass, fields));
            }

            if (classes.Count == 0)
                continue;

            var syntheticName = $"{project.Name}.SextantWpfCodeBehind.g.cs";
            var syntheticPath = Path.Combine(projectDir, "obj", syntheticName);
            var source = string.Join(Environment.NewLine + Environment.NewLine,
                classes.Select(c => c));
            solution = solution.AddDocument(
                DocumentId.CreateNewId(project.Id),
                syntheticName,
                SourceText.From(source),
                filePath: syntheticPath);
            synthesized.Add(project.Id);
            var count = classes.Count;
            var note = $"{project.Name}: synthesized WPF code-behind for {count} XAML " +
                       (count == 1 ? "class" : "classes") +
                       " because the markup compiler did not provide generated code-behind.";
            notes.Add(note);
            onDiagnostic?.Invoke($"WPF code-behind synthesized for '{project.Name}' ({count} class(es)).");
        }

        return new WpfCodeBehindSynthesis(solution, notes, synthesized);
    }

    internal static bool IsMarkupFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;
        return message.Contains("The tag '", StringComparison.OrdinalIgnoreCase)
            || message.Contains("XamlCompiler", StringComparison.OrdinalIgnoreCase)
            || message.Contains("MarkupCompile", StringComparison.OrdinalIgnoreCase)
            || message.Contains("XamlCompiler.exe", StringComparison.OrdinalIgnoreCase)
            || message.Contains("InitializeComponent", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProjectItem(string path)
    {
        // SDK-style WPF projects include all Page and ApplicationDefinition XAML by default.
        // Parsing the root defensively is sufficient to distinguish resources and other XAML.
        return true;
    }

    private static bool HasRealGeneratedCodeBehind(Project project)
    {
        return project.Documents.Any(d =>
            d.FilePath is { } path
            && (path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsUseWpfProject(Project project)
    {
        var path = project.FilePath;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxXamlBytes)
                return false;
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = MaxXamlBytes
            };
            using var reader = XmlReader.Create(path, settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            return document.Descendants()
                .Any(e => e.Name.LocalName == "UseWPF"
                          && string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException
                                    or SecurityException or ArgumentException)
        {
            return false;
        }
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

    private static string ResolveElementType(Solution solution, Project project, XElement element)
    {
        var root = element.Document!.Root!;
        var clrDeclarations = root.Attributes()
            .Where(a => a.IsNamespaceDeclaration && a.Value.StartsWith("clr-namespace:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var elementPrefix = element.GetPrefixOfNamespace(element.Name.NamespaceName);
        foreach (var declaration in clrDeclarations)
        {
            var declaredPrefix = declaration.Name.LocalName == "xmlns" ? "" : declaration.Name.LocalName;
            if (string.Equals(declaredPrefix, elementPrefix, StringComparison.Ordinal))
                return ResolveClrNamespaceType(solution, project, declaration.Value, element.Name.LocalName);
        }
        if (element.Name.LocalName is "Window" or "Application" or "Page" or "UserControl"
            or "Grid" or "StackPanel" or "DockPanel" or "Canvas" or "WrapPanel"
            or "Button" or "TextBox" or "TextBlock" or "Label" or "Border"
            or "Image" or "ComboBox" or "CheckBox" or "RadioButton"
            or "ListBox" or "Menu" or "MenuItem" or "ToolBar"
            or "TabControl" or "ScrollViewer" or "ResourceDictionary")
            return PresentationType(element.Name.LocalName, solution, project);
        if (clrDeclarations.Count == 1)
            return ResolveClrNamespaceType(solution, project, clrDeclarations[0].Value, element.Name.LocalName);
        foreach (var declaration in clrDeclarations)
        {
            var uri = declaration.Value;
            var declaredPrefix = declaration.Name.LocalName == "xmlns" ? "" : declaration.Name.LocalName;
            var actualPrefix = element.GetPrefixOfNamespace(XNamespace.Get(uri));
            if (string.Equals(declaredPrefix, actualPrefix, StringComparison.Ordinal))
                return ResolveClrNamespaceType(solution, project, uri, element.Name.LocalName);
        }
        if (clrDeclarations.Count == 1
            && element.Name.LocalName is not ("Window" or "Application" or "Page" or "UserControl"
                or "Grid" or "StackPanel" or "DockPanel" or "Canvas" or "WrapPanel"
                or "Button" or "TextBox" or "TextBlock" or "Label" or "Border"
                or "Image" or "ComboBox" or "CheckBox" or "RadioButton"
                or "ListBox" or "Menu" or "MenuItem" or "ToolBar"
                or "TabControl" or "ScrollViewer" or "ResourceDictionary"))
            return ResolveClrNamespaceType(solution, project, clrDeclarations[0].Value, element.Name.LocalName);
        if (clrDeclarations.Count == 1)
        {
            var uri = clrDeclarations[0].Value;
            if (element.Name.NamespaceName == uri)
                return ResolveClrNamespaceType(solution, project, uri, element.Name.LocalName);
        }
        var hasPresentationDefault = root.Attributes()
            .Any(a => a.IsNamespaceDeclaration
                      && a.Name.LocalName == "xmlns"
                      && a.Value == XamlNamespace);
        if (clrDeclarations.Count > 0
            && element.Name.NamespaceName != XamlNamespace
            && (!hasPresentationDefault || !string.IsNullOrWhiteSpace(element.Name.NamespaceName)))
            return ResolveClrNamespaceType(solution, project, clrDeclarations[0].Value, element.Name.LocalName);

        var ns = element.Name.NamespaceName;
        if (string.IsNullOrWhiteSpace(ns) || ns == XamlNamespace)
        {
            var presentationDefault = root.Attributes()
                .Any(a => a.IsNamespaceDeclaration
                          && (a.Name.LocalName == "xmlns")
                          && a.Value == XamlNamespace);
            if (ns == XamlNamespace || presentationDefault)
                return PresentationType(element.Name.LocalName, solution, project);
            return "object";
        }
        if (ns.StartsWith("clr-namespace:", StringComparison.OrdinalIgnoreCase))
            return ResolveClrNamespaceType(solution, project, ns, element.Name.LocalName);

        var prefix = element.GetPrefixOfNamespace(ns);
        var mappings = root.Attributes()
            .Where(a => a.IsNamespaceDeclaration)
            .Select(a => (Prefix: a.Name.LocalName, Uri: a.Value))
            .ToList();
        var mapping = mappings.FirstOrDefault(m => m.Uri == ns);
        if (mapping.Uri == null)
            mapping = prefix.Length == 0
                ? mappings.FirstOrDefault(m => m.Prefix == "xmlns")
                : mappings.FirstOrDefault(m => m.Prefix == prefix);
        if (mapping.Uri == null)
            return "object";

        if (mapping.Uri == XamlNamespace)
            return PresentationType(element.Name.LocalName, solution, project);
        if (mapping.Uri.StartsWith("clr-namespace:", StringComparison.Ordinal))
            return ResolveClrNamespaceType(solution, project, mapping.Uri, element.Name.LocalName);
        return "object";
    }

    private static string ResolveClrNamespaceType(
        Solution solution,
        Project project,
        string mapping,
        string typeName)
    {
        var parts = mapping.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var clr = parts.FirstOrDefault(p => p.StartsWith("clr-namespace=", StringComparison.OrdinalIgnoreCase));
        if (clr == null)
            clr = parts.FirstOrDefault(p => p.StartsWith("clr-namespace:", StringComparison.OrdinalIgnoreCase));
        if (clr == null)
            return "object";
        var namespaceName = clr.Contains('=')
            ? clr[(clr.IndexOf('=') + 1)..].Trim()
            : clr[(clr.IndexOf(':') + 1)..].Trim();
        var assembly = parts
            .FirstOrDefault(p => p.StartsWith("assembly=", StringComparison.OrdinalIgnoreCase));
        if (assembly != null)
        {
            var assemblyName = assembly[(assembly.IndexOf('=') + 1)..].Trim();
            if (!AssemblyMatches(solution, project, assemblyName))
                return "object";
        }
        return $"global::{namespaceName}.{typeName}";
    }

    private static bool AssemblyMatches(Solution solution, Project project, string assemblyName)
    {
        assemblyName = assemblyName.Split(',')[0].Trim();
        foreach (var candidate in solution.Projects)
        {
            if (string.Equals(candidate.AssemblyName, assemblyName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Name, assemblyName, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(candidate.FilePath)
                    && string.Equals(Path.GetFileNameWithoutExtension(candidate.FilePath), assemblyName,
                        StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return project.MetadataReferences.Any(r =>
            r.Display is { } display
            && string.Equals(Path.GetFileNameWithoutExtension(display), assemblyName,
                StringComparison.OrdinalIgnoreCase));
    }

    private static bool TypeExists(Solution solution, Project project, string namespaceName, string typeName)
    {
        var fullName = $"{namespaceName}.{typeName}";
        foreach (var candidate in solution.Projects)
        {
            var compilation = candidate.GetCompilationAsync().GetAwaiter().GetResult();
            if (compilation?.GetTypeByMetadataName(fullName) != null)
                return true;
            if (TypeDeclaredInProject(candidate, namespaceName, typeName))
                return true;
        }
        return TypeDeclaredInProject(project, namespaceName, typeName);
    }

    private static bool NamespaceDeclared(Solution solution, Project project, string namespaceName)
    {
        foreach (var candidate in solution.Projects)
            if (TypeNamespaceDeclared(candidate, namespaceName))
                return true;
        return TypeNamespaceDeclared(project, namespaceName);
    }

    private static bool TypeNamespaceDeclared(Project project, string namespaceName)
    {
        foreach (var document in project.Documents)
        {
            var text = document.GetTextAsync().GetAwaiter().GetResult()?.ToString();
            if (text == null)
                continue;
            if (text.Contains($"namespace {namespaceName}", StringComparison.Ordinal)
                || text.Contains($"namespace global::{namespaceName}", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool TypeDeclaredInProject(Project project, string namespaceName, string typeName)
    {
        foreach (var document in project.Documents)
        {
            var text = document.GetTextAsync().GetAwaiter().GetResult()?.ToString();
            if (text != null)
            {
                var escapedNamespace = Regex.Escape(namespaceName);
                var escapedType = Regex.Escape(typeName);
                if (Regex.IsMatch(text,
                    $@"\bnamespace\s+(?:global::)?{escapedNamespace}(?:\.|\s*\{{)[\s\S]*?\b(?:class|record|struct)\s+{escapedType}\b",
                    RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(250)))
                    return true;
            }
            var root = document.GetSyntaxRootAsync().GetAwaiter().GetResult();
            if (root == null)
                continue;
            foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (!string.Equals(type.Identifier.Text, typeName, StringComparison.Ordinal))
                    continue;
                var namespaceDeclaration = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
                if (namespaceDeclaration != null
                    && string.Equals(namespaceDeclaration.Name.ToString(), namespaceName, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static string PresentationType(string typeName, Solution solution, Project project)
    {
        var namespaceName = typeName switch
        {
            "Line" or "Ellipse" or "Rectangle" or "Polygon" or "Polyline" or "Path" or "GeometryModel" => "System.Windows.Shapes",
            "Image" or "MediaElement" or "DrawingImage" => "System.Windows.Controls",
            _ => "System.Windows.Controls"
        };
        if (typeName is "Window" or "Application" or "Page" or "UserControl" or "Frame")
            namespaceName = "System.Windows.Controls";
        if (typeName is "ResourceDictionary")
            namespaceName = "System.Windows";
        var fullName = $"{namespaceName}.{typeName}";
        return TypeExists(solution, project, namespaceName, typeName)
            ? $"global::{fullName}"
            : $"global::{fullName}";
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

        var classDeclaration =
            $"    public partial class {className} : global::System.Windows.Markup.IComponentConnector\n" +
            "    {\n" +
            string.Join("\n", body) +
            "\n    }";
        if (namespaceName == null)
            return classDeclaration;
        return $"namespace {namespaceName}\n{{\n" + classDeclaration + "\n}";
    }
}
