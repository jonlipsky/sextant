using System.Security.Cryptography;
using System.Text;

namespace Sextant.Core;

/// <summary>
/// Computes the stable configuration hash recorded in every index run and snapshot (Phase 8,
/// acceptance criterion 1). The hash captures the <em>semantic configuration</em> of an index — the
/// profile, its resolved feature bits, the generated-source policy, and the analyzer/extraction-logic
/// version — so that:
/// <list type="bullet">
///   <item>the same input/profile always produces the identical hash (deterministic, machine- and
///   path-independent); and</item>
///   <item>a profile change (e.g. <c>core</c>→<c>standard</c>, which means optional tables were never
///   built) yields a different hash, which the daemon treats as a generation-invalidating change and
///   forces a full rebuild for.</item>
/// </list>
/// It is deliberately <b>distinct from and composable with</b> the Phase-4 per-project evaluation
/// fingerprint (migration 010), which hashes each project's MSBuild evaluation inputs: the evaluation
/// fingerprint answers "did this project's compilation inputs change?", while this hash answers "was
/// this index built with the same feature configuration?". A Phase-9 snapshot identity composes both
/// (commit + per-project evaluation fingerprints + this configuration hash).
/// <para>
/// It is intentionally schema-independent: an incompatible on-disk schema is already caught by the
/// migration rebuild gate and <c>IndexDatabase.CheckReadiness</c>, so folding the schema version in
/// here would only duplicate that signal.
/// </para>
/// </summary>
public static class IndexConfigurationHash
{
    /// <summary>
    /// Version of the extraction/analysis logic that shapes stored output independently of the
    /// profile. Bump it when a change to extraction would make an otherwise identically-configured
    /// index produce different rows, so the daemon rebuilds. Part of the hashed input.
    /// </summary>
    /// <remarks>
    /// <c>"1"</c> → <c>"2"</c> (issue #109): the service checkout worker no longer indexes a single
    /// nondeterministically-picked solution but the deterministic union of the selected solution set. For a
    /// multi-solution monorepo that changes which projects (and therefore which rows) an otherwise
    /// identically-configured index produces, so a pre-#109 snapshot must not be reused for the same
    /// identity — the bump invalidates it and forces the new loader to run.
    /// <para>
    /// <c>"2"</c> → <c>"3"</c> (issue #124): with no <c>solutions</c> config the service worker no longer
    /// selects ONE default-root solution but the deterministic union of EVERY discovered solution. Selection
    /// policy is not otherwise part of the snapshot identity, so a pre-#124 narrow snapshot at the same commit
    /// must not be reused — the bump invalidates it. (Like every bump, it also makes a local daemon's index
    /// rebuild once on upgrade.)
    /// </para>
    /// <para>
    /// <c>"3"</c> → <c>"4"</c> (issue #125): the service's cloning checkout provider now recursively initializes
    /// submodules at their pinned gitlink commits. The checkout policy is not otherwise part of the snapshot
    /// identity, so without this bump a pre-#125 snapshot of the SAME commit — indexed with every submodule
    /// unpopulated (missing the submodule-provided projects and their Phase-12 provider snapshots /
    /// cross-repository usage edges) — would be reused instead of re-indexing with the submodules present.
    /// </para>
    /// <para>
    /// <c>"4"</c> → <c>"5"</c>: the document extractor now keeps a usage site that does not bind exactly as a
    /// candidate occurrence (occurrence flag bit 2) instead of dropping it, the loader closes each unrestored
    /// project's ProjectReferences transitively, and the service worker restores NuGet packages before the
    /// load, so the same commit now yields more references and call edges. The indexer also records each
    /// member's C# declaration (<c>symbols.declaration</c>, migration 026) for the tools' <c>signature</c> field,
    /// so a snapshot indexed before it has no declarations and must not be reused for the same identity.
    /// </para>
    /// <para>
    /// <c>"5"</c> to <c>"6"</c> (issue #253): the document extractor records the bound constructor
    /// overload's references and call edges for object creation and explicit constructor initializers,
    /// in addition to type usages. Old snapshots have no such edges and must not be reused as fixed.
    /// </para>
    /// <para>
    /// <c>"6"</c> to <c>"7"</c> (issue #246): the service worker restores the selected solutions' deduplicated
    /// project union in one bounded MSBuild traversal, preserving the final selected-solution globals per
    /// project. A repository previously left partially restored by repeated per-solution work must be indexed
    /// again under the new restore policy.
    /// </para>
    /// <para>
    /// <c>"7"</c> to <c>"8"</c>: a load diagnostic that only replays a Warning-level message from the project's own
    /// <c>project.assets.json</c> (MSBuildWorkspace reports MSBuild warnings as failures) no longer marks a loaded
    /// project degraded, so the same commit can now publish complete where it was partial.
    /// </para>
    /// <para>
    /// <c>"8"</c> to <c>"9"</c> (issues #294 and #293, one bump for one deploy). #294: the indexer's Roslyn moved from
    /// 5.0 to 5.9, so the .NET SDK's Razor source generator (built against the SDK's newer compiler) loads, and the loader
    /// drops duplicate additional files that made the generator fail; Razor components and the code using them now bind.
    /// #293: platform-targeting evaluation changes. The workspace load and the service's restore evaluate with
    /// <c>EnableWindowsTargeting=true</c> when the selection has a Windows target, so a project targeting
    /// <c>net*-windows*</c> (WPF, WinUI) restores its reference packs and loads on a non-Windows host where it failed with
    /// <c>NETSDK1100</c>; and the service worker image, deployed with this change, installs the <c>macos</c> workload, so
    /// a <c>net*-macos</c> project evaluates, restores and binds on the Linux worker. The same commit now yields more
    /// references and call edges, fewer candidate occurrences, and can publish complete where it was partial.
    /// </para>
    /// <para>
    /// <c>"9"</c> to <c>"10"</c> (issue #296): the service's package restore no longer fails on a restore warning
    /// (<c>TreatWarningsAsErrors=false</c> and an empty <c>WarningsAsErrors</c> as restore-only globals), and a per-solution
    /// restore that fails as a whole (an error raised while NuGet builds the restore graph leaves every project of the
    /// solution without <c>project.assets.json</c>) is retried project by project. Projects that were left unrestored now
    /// restore and bind, so the same commit yields more references and call edges and can publish complete where it was partial.
    /// </para>
    /// <para>
    /// <c>"10"</c> to <c>"11"</c> (issue #295): the service worker binds an iOS, Mac Catalyst or tvOS project that loaded
    /// degraded because its platform workload is missing (not installable on Linux) against the platform reference pack,
    /// and records a distinct coverage reason for it. Such projects now yield platform-typed references and call edges, and
    /// their repositories publish partial with that reason.
    /// </para>
    /// <para>
    /// <c>"11"</c> to <c>"12"</c> (issue #373): submodule discovery starts at the checkout root (the worker's
    /// <c>SnapshotContext.CheckoutDir</c>, else the outermost git root over the solution's projects) instead of the first
    /// project's git root. A solution listing a submodule project first used to register every submodule project in the
    /// parent snapshot under a submodule-relative path; they now land in their provider snapshots, so the stored parent
    /// and provider rows change for those repositories.
    /// </para>
    /// <para>
    /// <c>"12"</c> to <c>"13"</c> (issue #438): the service restore and workspace load supply manifest-derived platform
    /// versions for iOS, Mac Catalyst and tvOS targets when their workload is missing. Their package references now
    /// restore and bind, and reference-pack-bound projects are no longer misreported as excluded. Snapshots from before
    /// this change may lack those package symbols and must be rebuilt.
    /// </para>
    /// <para>
    /// <c>"14"</c> to <c>"15"</c> (issue #454): compilation windows keep synthesized WPF code-behind,
    /// and binding coverage reports the most frequent unbound names with sample locations.
    /// </para>
    /// <para>
    /// 19 to 20 (#501): platform reference pack fallback now supplies workload implicit imports.
    /// </para>
    /// </remarks>
    public const string AnalyzerVersion = "20";

    /// <summary>
    /// Computes the configuration hash for a resolved profile. The canonical pre-image is a fixed,
    /// ordered <c>key=value;</c> string over invariant-formatted components so the result is stable
    /// across machines, cultures, and runs.
    /// </summary>
    public static string Compute(string profile, IndexFeature features, string generatedSourcePolicy)
        => Compute(profile, features, generatedSourcePolicy, documentExtractor: true);

    /// <summary>
    /// Computes the configuration hash for a resolved profile, including the Phase-5
    /// <paramref name="documentExtractor"/> toggle. The extractor selection shapes stored output (the
    /// document-oriented extractor and the legacy declaration-driven path are not row-identical), so it
    /// belongs in the hash: flipping <c>document_extractor</c> now changes the configuration hash, which
    /// the daemon treats as a generation-invalidating change and rebuilds for (issue #39). The canonical
    /// pre-image is a fixed, ordered <c>key=value;</c> string over invariant-formatted components so the
    /// result is stable across machines, cultures, and runs.
    /// </summary>
    public static string Compute(string profile, IndexFeature features, string generatedSourcePolicy, bool documentExtractor)
    {
        var canonical =
            $"v=1;profile={IndexProfiles.Normalize(profile)};features={(long)features};" +
            $"generated={generatedSourcePolicy};extractor={(documentExtractor ? "document" : "legacy")};" +
            $"analyzer={AnalyzerVersion}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }
}
