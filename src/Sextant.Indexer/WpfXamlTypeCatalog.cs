using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sextant.Indexer;

internal sealed class WpfXamlTypeCatalog
{
    private readonly Dictionary<string, TypeMappings> _metadata = new(StringComparer.Ordinal);
    private readonly Dictionary<ProjectId, SourceTypes> _source = new();

    internal sealed record TypeMappings(ILookup<string, string> Namespaces, HashSet<string> Types);
    internal sealed record SourceTypes(ILookup<string, PartialClass> Classes, TypeMappings Mappings);
    internal sealed record PartialClass(bool HasInitializeComponent, bool HasExplicitAccess);

    internal SourceTypes Source(Project project)
    {
        if (_source.TryGetValue(project.Id, out var cached))
            return cached;

        var declarations = new HashSet<string>(StringComparer.Ordinal);
        var classes = new List<(string Name, PartialClass Declaration)>();
        var mappings = new List<(string Uri, string Namespace)>();
        foreach (var document in project.Documents)
        {
            if (document.GetSyntaxRootAsync().GetAwaiter().GetResult() is not CompilationUnitSyntax root)
                continue;
            foreach (var type in root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<TypeDeclarationSyntax>())
            {
                var ns = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                    .Reverse().Select(n => n.Name.ToString()));
                var fullName = Qualified(ns, type.Identifier.ValueText);
                declarations.Add(fullName);
                if (type is ClassDeclarationSyntax @class)
                    classes.Add((fullName, new PartialClass(
                        @class.Members.OfType<MethodDeclarationSyntax>()
                            .Any(m => m.Identifier.ValueText == "InitializeComponent" && m.ParameterList.Parameters.Count == 0),
                        @class.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.InternalKeyword)
                            || m.IsKind(SyntaxKind.PrivateKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword)))));
            }

            foreach (var attribute in root.AttributeLists.Where(a => a.Target?.Identifier.ValueText == "assembly")
                .SelectMany(a => a.Attributes))
            {
                var name = attribute.Name.ToString().Split('.').Last();
                if (name is ("XmlnsDefinition" or "XmlnsDefinitionAttribute")
                    && attribute.ArgumentList?.Arguments is { Count: >= 2 } args
                    && args[0].Expression is LiteralExpressionSyntax uri && uri.IsKind(SyntaxKind.StringLiteralExpression)
                    && args[1].Expression is LiteralExpressionSyntax ns && ns.IsKind(SyntaxKind.StringLiteralExpression))
                    mappings.Add((uri.Token.ValueText, ns.Token.ValueText));
            }
        }

        cached = new SourceTypes(classes.ToLookup(c => c.Name, c => c.Declaration),
            new TypeMappings(mappings.ToLookup(m => m.Uri, m => m.Namespace), declarations));
        _source.Add(project.Id, cached);
        return cached;
    }

    internal ProjectTypes ForProject(Project project)
    {
        var sources = new List<Project> { project };
        var seen = new HashSet<ProjectId> { project.Id };
        for (var i = 0; i < sources.Count; i++)
            foreach (var reference in sources[i].ProjectReferences)
                if (seen.Add(reference.ProjectId) && project.Solution.GetProject(reference.ProjectId) is { } dependency)
                    sources.Add(dependency);

        var assemblies = new Dictionary<string, TypeMappings>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in sources.SelectMany(p => p.MetadataReferences.OfType<PortableExecutableReference>())
            .Select(r => r.FilePath).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (!_metadata.TryGetValue(path, out var mapping))
            {
                mapping = ReadMetadata(path);
                _metadata.Add(path, mapping);
            }
            assemblies.TryAdd(Path.GetFileNameWithoutExtension(path), mapping);
        }

        return new ProjectTypes(project.AssemblyName, sources.Select(p => (p.AssemblyName, Source(p).Mappings)).ToList(), assemblies);
    }

    internal sealed class ProjectTypes(
        string ownAssembly,
        IReadOnlyList<(string AssemblyName, TypeMappings Mappings)> sources,
        IReadOnlyDictionary<string, TypeMappings> assemblies)
    {
        private readonly Dictionary<XName, string> _resolved = new();
        private readonly TypeMappings[] _mappings = sources.Select(s => s.Mappings).Concat(assemblies.Values).ToArray();

        internal string Resolve(XElement element)
        {
            if (!_resolved.TryGetValue(element.Name, out var resolved))
            {
                resolved = ResolveName(element.Name);
                _resolved.Add(element.Name, resolved);
            }
            return resolved;
        }

        private string ResolveName(XName name)
        {
            const string prefix = "clr-namespace:";
            var uri = name.NamespaceName;
            var tag = name.LocalName;
            if (!SyntaxFacts.IsValidIdentifier(tag))
                return "object";

            if (uri.StartsWith(prefix, StringComparison.Ordinal))
            {
                var parts = uri[prefix.Length..].Split(';', 2);
                var ns = parts[0].Trim();
                if (ns.Length > 0 && !ns.Split('.').All(SyntaxFacts.IsValidIdentifier))
                    return "object";
                var assembly = parts.Length == 1 ? ownAssembly
                    : parts[1].StartsWith("assembly=", StringComparison.Ordinal)
                        ? parts[1]["assembly=".Length..].Split(',')[0].Trim() : null;
                var qualified = Qualified(ns, tag);
                if (sources.Any(s => string.Equals(s.AssemblyName, assembly, StringComparison.OrdinalIgnoreCase)
                        && s.Mappings.Types.Contains(qualified))
                    || (assembly != null && assemblies.TryGetValue(assembly, out var metadata) && metadata.Types.Contains(qualified)))
                    return "global::" + qualified;
                return "object";
            }

            foreach (var mapping in _mappings)
                foreach (var ns in mapping.Namespaces[uri])
                    if (_mappings.Any(candidate => candidate.Types.Contains(Qualified(ns, tag))))
                        return "global::" + Qualified(ns, tag);

            return "object";
        }
    }

    private static TypeMappings ReadMetadata(string path)
    {
        var mappings = new List<(string Uri, string Namespace)>();
        var types = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (pe.HasMetadata && pe.GetMetadataReader() is { IsAssembly: true } reader)
            {
                foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
                {
                    var attribute = reader.GetCustomAttribute(handle);
                    var parent = attribute.Constructor.Kind switch
                    {
                        HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
                        HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
                        _ => default(EntityHandle)
                    };
                    var (ns, name) = parent.Kind switch
                    {
                        HandleKind.TypeReference => Names(reader.GetTypeReference((TypeReferenceHandle)parent)),
                        HandleKind.TypeDefinition => DefinitionNames(reader.GetTypeDefinition((TypeDefinitionHandle)parent)),
                        _ => default
                    };
                    if (ns != "System.Windows.Markup" || name != "XmlnsDefinitionAttribute")
                        continue;

                    var blob = reader.GetBlobReader(attribute.Value);
                    if (blob.ReadUInt16() == 1 && blob.ReadSerializedString() is { } uri
                        && blob.ReadSerializedString() is { } clrNamespace)
                        mappings.Add((uri, clrNamespace));
                }

                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(handle);
                    if (!type.IsNested)
                        types.Add(Qualified(reader.GetString(type.Namespace), reader.GetString(type.Name)));
                }

                (string, string) Names(TypeReference type) =>
                    (reader.GetString(type.Namespace), reader.GetString(type.Name));
                (string, string) DefinitionNames(TypeDefinition type) =>
                    (reader.GetString(type.Namespace), reader.GetString(type.Name));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            // An unavailable or invalid reference can still be reported by the normal compilation.
        }
        return new TypeMappings(mappings.ToLookup(m => m.Uri, m => m.Namespace), types);
    }

    private static string Qualified(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;
}
