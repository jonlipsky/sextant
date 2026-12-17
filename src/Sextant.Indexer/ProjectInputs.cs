using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sextant.Core;

namespace Sextant.Indexer;

/// <summary>One pass per loaded solution. Missing inputs propagate to all consumers in dependency order.</summary>
internal sealed class ProjectInputs(string configuration, SnapshotContext context, IReadOnlyList<SubmoduleInfo> submodules, string? root)
{
    internal sealed class Failure
    {
        public string Reason { get; private set; } = "unknown";
        public string? Detail { get; private set; }
        public string? CurrentFile { get; set; }

        public bool Record(string reason, string? detail = null)
        {
            Reason = reason;
            Detail = detail;
            return false;
        }

        public override string ToString() => Detail == null ? Reason : $"{Reason}:{Detail}";
    }

    public Dictionary<ProjectId, Failure> Failures { get; } = [];

    private readonly Dictionary<(string Path, bool Binary, RevisionNormalizer? Revision), string> _files = new();

    private readonly Dictionary<string, RevisionNormalizer> _pins = new();
    private readonly RevisionNormalizer _revision = new(context.CommitSha);

    private string Digest(string path, bool binary, RevisionNormalizer? module = null)
    {
        var key = (path, binary, module);
        if (_files.TryGetValue(key, out var digest)) return digest;
        if (binary)
        {
            using var stream = File.OpenRead(path);
            return _files[key] = Convert.ToHexString(SHA256.HashData(stream));
        }

        var bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true));
        string original;
        try { original = reader.ReadToEnd(); }
        catch (DecoderFallbackException)
        {
            // Not UTF-8 (e.g. a legacy code page): hash the bytes as they are rather than losing reuse.
            return _files[key] = Convert.ToHexString(SHA256.HashData(bytes));
        }
        var normalized = _revision.Normalize(original);
        if (module != null) normalized = module.Normalize(normalized);
        if (Path.GetFileName(path) == "project.assets.json")
            normalized = RevisionNormalizer.NormalizeAssets(normalized);
        if (normalized != original)
        {
            var encoding = reader.CurrentEncoding;
            var preamble = encoding.GetPreamble();
            var hasPreamble = bytes.AsSpan().StartsWith(preamble);
            bytes = hasPreamble ? [.. preamble, .. encoding.GetBytes(normalized)] : encoding.GetBytes(normalized);
        }
        return _files[key] = Convert.ToHexString(SHA256.HashData(bytes));
    }

    public async Task<Dictionary<ProjectId, string>> ComputeAsync(Solution solution, CancellationToken token)
    {
        // GetSourceGeneratedDocumentsAsync compiles the entire dependency closure. Keep those
        // caches off the solution that survives into extraction, and only pay for a copy if needed.
        var order = solution.GetProjectDependencyGraph().GetTopologicallySortedProjects(token).ToArray();
        var generators = new CompilationWindows(solution, order, ExtractionParallelismOptions.DefaultCompilationWindow,
            new SkeletonCache(solution, token, useWorkspaceText: true));
        var result = new Dictionary<ProjectId, string>();
        foreach (var id in order)
        {
            token.ThrowIfCancellationRequested();
            var project = solution.GetProject(id)!;
            var failure = new Failure { CurrentFile = project.FilePath };
            try
            {
                if (project.FilePath is not { } path) failure.Record("no_project_path");
                else if (!project.Documents.Any()) failure.Record("no_documents");
                else if (project.AllProjectReferences.Any(r => !result.ContainsKey(r.ProjectId)))
                    failure.Record("dependency");
                else if (await ComputeOneAsync(project, path, result, failure, generators, token) is { } hash)
                {
                    result[id] = hash;
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException
                or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                // The normal extraction path remains authoritative when an input can't be read.
                failure.Record("exception", $"{ex.GetType().Name}:{failure.CurrentFile}");
            }
            Failures[id] = failure;
        }
        generators.ReleaseAll();
        return result;
    }

    private async Task<string?> ComputeOneAsync(Project project, string path, Dictionary<ProjectId, string> inputs, Failure failure,
        CompilationWindows generators, CancellationToken token)
    {
        string? Missing(string reason, string? detail = null)
        {
            failure.Record(reason, detail);
            return null;
        }
        if (project.ParseOptions is not CSharpParseOptions parse || project.CompilationOptions is not CSharpCompilationOptions options)
            return Missing("non_csharp_options", project.Language);
        var relative = Path.GetRelativePath(context.CheckoutDir ?? root ?? Path.GetDirectoryName(path)!, path).Replace('\\', '/');
        var identity = ProjectIdentityFactory.Create(project, submodules, root);
        if (context.IncompleteProjects?.Contains(path) == true) return Missing("incomplete");
        if (context.ProjectLoadIssues?.TryGetValue(relative, out var issue) == true)
            return Missing("load_issue", issue);
        if (context.Coverage?.EvaluationGaps?.FirstOrDefault(g => g.Project == relative) is { } gap)
            return Missing("evaluation_gap", gap.Reason);
        if ((context.Coverage?.AllExclusions ?? context.Coverage?.Exclusions)?.FirstOrDefault(e => e.Project == relative) is { } exclusion)
            return Missing("exclusion", exclusion.Reason + (exclusion.Detail == null ? "" : ":" + exclusion.Detail));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var module = root == null ? null : SubmoduleDiscovery.FindContainingSubmodule(path, submodules, root);
        if (module?.IsDirty == true) return Missing("dirty_submodule", module.Path);
        RevisionNormalizer? revision = null;
        if (module != null)
        {
            // Pin and mount are structural inputs. Never normalize them away with generated revision text.
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { module.Path, module.CommitSha }));
            if (!_pins.TryGetValue(module.CommitSha, out revision))
                _pins[module.CommitSha] = revision = new RevisionNormalizer(module.CommitSha, wholeTokensOnly: true);
        }
        string Normalize(string text)
        {
            var normalized = _revision.Normalize(text);
            return revision?.Normalize(normalized) ?? normalized;
        }
        void Add(object? value)
        {
            var json = JsonSerializer.Serialize(new[] { value });
            hash.AppendData(Encoding.UTF8.GetBytes(Normalize(json)));
        }
        void FileInput(string file) { failure.CurrentFile = file; Add(file); Add(Digest(file, false, revision)); }
        void BinaryInput(string file) { failure.CurrentFile = file; Add(file); Add(Digest(file, binary: true)); }
        // Frame each component independently so concatenated values cannot be ambiguous.
        Add(new
        {
            Format = 1, identity.CanonicalId, identity.IsTestProject, configuration,
            IndexConfigurationHash.AnalyzerVersion, ToolchainFingerprint.Current,
            context.CapabilityFingerprint, context.SdkPinPolicy, context.RestorePolicy, project.Name, project.AssemblyName,
            identity.TargetFramework, parse.LanguageVersion, parse.PreprocessorSymbolNames, parse.Features, parse.Kind, parse.DocumentationMode,
            options.OutputKind, options.Platform, options.Usings, options.NullableContextOptions, options.AllowUnsafe,
            options.CheckOverflow, options.OptimizationLevel, options.MainTypeName, options.ModuleName
        });
        foreach (var reference in project.ProjectReferences)
            Add(new { Input = inputs[reference.ProjectId], reference.Aliases, reference.EmbedInteropTypes });

        if (!AddBuildInputs(project, path, FileInput, failure)) return null;
        foreach (var reference in project.MetadataReferences)
        {
            if (reference is not PortableExecutableReference pe)
                return Missing("metadata_reference", reference.GetType().Name);
            if (pe.FilePath is not { } file)
                return Missing("metadata_reference", $"no_path:{pe.Display}");
            BinaryInput(file);
            Add(reference.Properties);
        }
        foreach (var analyzer in project.AnalyzerReferences)
        {
            if (analyzer.FullPath == null) return Missing("analyzer_no_path", analyzer.GetType().Name);
            BinaryInput(analyzer.FullPath);
        }
        // Include the actual workspace texts (WPF synthesis can replace/add documents without a disk change).
        async Task DocumentInput(TextDocument document)
        {
            failure.CurrentFile = document.FilePath ?? document.Name;
            Add(new { document.FilePath, document.Name });
            var text = await document.GetTextAsync(token);
            Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(text.ToString())))));
            if (document.FilePath is { } file && File.Exists(file)) FileInput(file);
        }
        foreach (var document in project.Documents.Cast<TextDocument>().Concat(project.AdditionalDocuments)
                     .Concat(project.AnalyzerConfigDocuments))
            await DocumentInput(document);
        bool HasGenerators(Microsoft.CodeAnalysis.Diagnostics.AnalyzerReference analyzer)
        {
            failure.CurrentFile = analyzer.FullPath;
            return analyzer.GetGenerators(project.Language).Length > 0;
        }
        if (project.AnalyzerReferences.Any(HasGenerators))
        {
            generators.ReleaseBefore(generators.WindowOf(project.Id));
            // Record the metadata image for later windows, just as symbol extraction does.
            if (await generators.CompileAsync(project.Id, token) == null)
                return Missing("generator_compilation");
            var generated = (await generators.OfAsync(project.Id, token)).Project!;
            foreach (var document in await generated.GetSourceGeneratedDocumentsAsync(token))
                await DocumentInput(document);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Follow static imports only. A property expansion, wildcard or unreadable import invalidates
    // the project rather than silently omitting a file from its digest.
    private bool AddBuildInputs(Project project, string path, Action<string> addFile, Failure failure)
    {
        var requiresAssets = false;
        var imports = new HashSet<string>(StringComparer.Ordinal);
        bool Import(string file, int depth = 0)
        {
            failure.CurrentFile = file;
            if (depth > 64) return failure.Record("import_depth", file);
            if (!imports.Add(file)) return true;
            var info = new FileInfo(file);
            if (info.LinkTarget != null) return failure.Record("symlink", file);
            if (info.Length > 16 * 1024 * 1024) return failure.Record("oversized_file", file);
            addFile(file);
            using var reader = System.Xml.XmlReader.Create(file, new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null
            });
            var build = XDocument.Load(reader);
            requiresAssets |= build.Descendants().Any(e => e.Name.LocalName == "PackageReference");
            foreach (var element in build.Descendants().Where(e => e.Name.LocalName == "Import"))
            {
                var target = (string?)element.Attribute("Project");
                failure.CurrentFile = file;
                if (target == null) return failure.Record("import_no_project", file);
                if (element.Attribute("Sdk") != null) return failure.Record("sdk_import", $"{file}:{target}");
                var directory = Path.GetDirectoryName(file)!;
                target = target.Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar)
                    .Replace("$(MSBuildProjectDirectory)", Path.GetDirectoryName(path)).Replace('\\', '/');
                if (target.IndexOfAny(['$', '*', '?', '@', '%', ';']) >= 0)
                    return failure.Record("dynamic_import", $"{file}:{target}");
                var fullPath = Path.GetFullPath(target, directory);
                if (root != null && Path.GetRelativePath(root, fullPath).StartsWith("..", StringComparison.Ordinal))
                    return failure.Record("outside_root", fullPath);
                if (!Import(fullPath, depth + 1)) return false;
            }
            return true;
        }
        if (!Import(path)) return false;
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir != null; dir = dir.Parent)
        {
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
            {
                var file = Path.Combine(dir.FullName, name);
                if (File.Exists(file) && !Import(file)) return false;
            }
            foreach (var name in new[] { "global.json", ".editorconfig", ".globalconfig" })
            {
                var file = Path.Combine(dir.FullName, name);
                if (File.Exists(file)) addFile(file);
            }
            if (dir.FullName == root) break;
        }
        var lockFile = Path.Combine(Path.GetDirectoryName(path)!, "packages.lock.json");
        if (File.Exists(lockFile)) addFile(lockFile);
        var foundAssets = false;
        foreach (var assets in SolutionLoader.AssetsFileCandidates(path,
                     project.CompilationOutputInfo.AssemblyPath is { } output ? [output] : []))
        {
            if (!File.Exists(assets)) continue;
            foundAssets = true;
            // The assets file includes resolved package versions and package content hashes.
            addFile(assets);
            foreach (var suffix in new[] { ".nuget.g.props", ".nuget.g.targets" })
            {
                var generated = Path.Combine(Path.GetDirectoryName(assets)!, Path.GetFileName(path) + suffix);
                if (File.Exists(generated)) addFile(generated);
            }
        }
        return !requiresAssets || foundAssets || failure.Record("missing_assets", "project.assets.json");
    }
}
