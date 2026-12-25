using Microsoft.Data.Sqlite;
using Sextant.Service.Grants;
using Sextant.Store;

namespace Sextant.Service.Observability;

/// <summary>
/// Index freshness of each tracked default branch (issue #355): the time since the indexed commit was first observed not
/// to be the remote head any more, 0 while it is the head. Heads come from <see cref="Record"/>, which the service's
/// freshness observer calls once per observation interval, and from <see cref="RecordProductionHead"/>, the reads a
/// production makes itself. The lag is computed at every collection, so publishing a newer commit lowers it at once and a
/// branch that is not indexed grows with the clock. It is a property of the indexed commit, not of the branch: a branch
/// that moves faster than it can be built never matches its remote, yet its lag stays under about two builds.
/// <para>
/// Each repository remembers its last <see cref="MaxRememberedHeads"/> heads and when each was superseded. A commit that
/// becomes the head again (a rewind, a revert of a force push) is current again. An indexed commit no read ever saw as
/// the head (pushed and replaced between two reads, or indexed by an explicit request) counts from the later of its
/// snapshot's creation and the first read of this process: every read since then saw another head, so a stuck branch is
/// never understated from there on, and nothing carries over from the commit indexed before it.
/// </para>
/// <para>
/// A repository whose remote could not be read on its last observation, or has not been read for
/// <c>staleAfter</c>, is reported <see cref="DefaultBranchFreshness.Unknown"/>, never as 0. A repository with no
/// observation yet is absent until the first pass. A branch whose pointer has no usable complete snapshot lags from when
/// its last indexed commit was superseded, or else from when the snapshot was first seen missing. A repository whose
/// current remote head was evaluated and holds no supported code is not reported: it can never catch up. Such a head does
/// not supersede anything either. That fact is resolved once per observation by the observer, never per collection.
/// Resolution of the lag is the observation interval.
/// </para>
/// </summary>
public sealed class DefaultBranchFreshnessTracker(TimeProvider time, TimeSpan staleAfter)
{
    // One remembered head. SupersededMs is null while it is the remote head (or was followed only by heads that hold no
    // supported code); SupersededBy is the head whose observation set it.
    private sealed class Head
    {
        public long? SupersededMs;
        public string? SupersededBy;
    }

    // One catalog repository row, so two spellings that share a label or a grant key never mix their indexed commits.
    private sealed class State(string repositoryKey)
    {
        public readonly string RepositoryKey = repositoryKey;
        public readonly Dictionary<string, Head> Heads = new(StringComparer.OrdinalIgnoreCase);
        public string? RemoteHead;
        public string? LastIndexed;
        public long FirstReadMs;
        public long LastSuccessMs;
        public long? UnindexedSinceMs;
        public bool LastFailed;
        public bool NoSupportedCode;
    }

    /// <summary>How many heads one repository remembers; the current and the last indexed one are never dropped.</summary>
    internal const int MaxRememberedHeads = 512;

    /// <summary>The longest repository label a metric carries.</summary>
    public const int MaxLabelLength = 256;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);

    /// <summary>
    /// The repository label of a metric: the grant key reduced to its scheme, host and path, at most
    /// <see cref="MaxLabelLength"/> characters. Everything up to the LAST <c>@</c> is dropped as userinfo (a password
    /// may itself hold <c>@</c>, <c>/</c>, <c>?</c> or <c>#</c>), then any query and fragment, so a legacy catalog row
    /// that holds a credential in its URL can never put one into a metric. Where the remainder is ambiguous it errs
    /// toward dropping text, never toward keeping it.
    /// </summary>
    public static string LabelOf(string? repositoryUrl)
    {
        var label = RepositoryGrantKey.Of(repositoryUrl);
        var scheme = string.Empty;
        var separator = label.IndexOf("://", StringComparison.Ordinal);
        if (separator >= 0)
        {
            scheme = label[..(separator + 3)];
            label = label[(separator + 3)..];
        }
        label = label[(label.LastIndexOf('@') + 1)..];
        var cut = label.IndexOfAny(['?', '#']);
        if (cut >= 0)
            label = label[..cut];
        label = scheme + label;
        return label.Length <= MaxLabelLength ? label : label[..MaxLabelLength];
    }

    /// <summary>
    /// Records one observation of a repository's default-branch head. <paramref name="indexedHead"/> is null when the
    /// branch has no usable complete snapshot; <paramref name="remoteHead"/> is null when unreadable;
    /// <paramref name="noSupportedCode"/> says the remote head was evaluated and holds no supported code.
    /// </summary>
    public void Record(string repositoryUrl, string? indexedHead, string? remoteHead, bool noSupportedCode = false)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (!_states.TryGetValue(repositoryUrl, out var state))
                _states[repositoryUrl] = state = new State(RepositoryGrantKey.Of(repositoryUrl));
            if (remoteHead is null)
            {
                state.LastFailed = true;
                return;
            }
            state.LastFailed = false;
            state.LastSuccessMs = now;
            state.LastIndexed = indexedHead ?? state.LastIndexed;
            ObserveHead(state, remoteHead, now);
            state.NoSupportedCode = noSupportedCode;
            if (!noSupportedCode)
            {
                if (indexedHead is null)
                    MarkUnindexed(state, now);
                return;
            }

            // Nothing can be indexed at this head, so it does not make the indexed commit stale: the clock starts at the
            // next head that can be.
            state.UnindexedSinceMs = null;
            foreach (var head in state.Heads.Values.Where(h => SameCommit(h.SupersededBy, remoteHead)))
                (head.SupersededMs, head.SupersededBy) = (null, null);
            if (indexedHead is not null)
                state.Heads.TryAdd(indexedHead, new Head());
        }
    }

    /// <summary>
    /// Records a default-branch head that a production read from the remote itself, so a commit pushed and replaced
    /// between two observations is still known as a former head. It never decides <c>unknown</c>, and does nothing for a
    /// repository the observer has not visited.
    /// </summary>
    public void RecordProductionHead(string repositoryUrl, string remoteHead)
    {
        var key = RepositoryGrantKey.Of(repositoryUrl);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            foreach (var state in _states.Values.Where(s => string.Equals(s.RepositoryKey, key, StringComparison.Ordinal)))
                ObserveHead(state, remoteHead, now);
        }
    }

    /// <summary>Forgets every repository that is not in <paramref name="repositoryUrls"/> (it left the catalog).</summary>
    public void Retain(IEnumerable<string> repositoryUrls)
    {
        var kept = repositoryUrls.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var url in _states.Keys.Where(url => !kept.Contains(url)).ToList())
                _states.Remove(url);
        }
    }

    internal int RememberedHeads(string repositoryUrl)
    {
        lock (_gate)
            return _states.TryGetValue(repositoryUrl, out var state) ? state.Heads.Count : 0;
    }

    private static void ObserveHead(State state, string remoteHead, long now)
    {
        if (state.RemoteHead is null)
            state.FirstReadMs = now;
        if (!SameCommit(state.RemoteHead, remoteHead))
            state.NoSupportedCode = false;
        state.RemoteHead = remoteHead;
        foreach (var (commit, head) in state.Heads)
            if (head.SupersededMs is null && !SameCommit(commit, remoteHead))
                (head.SupersededMs, head.SupersededBy) = (now, remoteHead);
        state.Heads[remoteHead] = new Head();
        while (state.Heads.Count > MaxRememberedHeads)
            state.Heads.Remove(state.Heads
                .Where(h => !SameCommit(h.Key, remoteHead) && !SameCommit(h.Key, state.LastIndexed))
                .MinBy(h => h.Value.SupersededMs ?? long.MaxValue).Key);
    }

    private static long MarkUnindexed(State state, long now) =>
        state.UnindexedSinceMs ??= state.LastIndexed is { } last && state.Heads.TryGetValue(last, out var head)
            ? head.SupersededMs ?? now : now;

    // When the indexed commit stopped being the remote head; the caller knows it is not the head now.
    private static long BehindSince(State state, DefaultBranchHead indexed, long now)
    {
        if (indexed.CommitSha is not { } commit)
            return MarkUnindexed(state, now);
        state.UnindexedSinceMs = null;
        state.LastIndexed = commit;
        if (!state.Heads.TryGetValue(commit, out var head))
            state.Heads[commit] = head = new Head
            {
                SupersededMs = Math.Max(state.FirstReadMs, Math.Min(indexed.SnapshotCreatedAt ?? now, now))
            };
        return head.SupersededMs ??= now;
    }

    /// <summary>
    /// The freshness of every tracked default branch that has been observed, ordered by repository, one entry per
    /// label. Rows that share a label (spellings of one repository) are measured separately and keep the larger lag;
    /// unknown wins only when no row has a lag. <paramref name="visibleRepositoryKeys"/> restricts the result to
    /// repositories whose <see cref="RepositoryGrantKey"/> is in the set (a caller's grants); null means every repository.
    /// </summary>
    public IReadOnlyList<DefaultBranchFreshness> Evaluate(
        SqliteConnection connection, IReadOnlySet<string>? visibleRepositoryKeys = null)
    {
        var heads = new SnapshotStore(connection).ListDefaultBranchHeads()
            .Where(h => RepositoryGrantKey.IsVisible(visibleRepositoryKeys, h.RepositoryRemoteUrl))
            .ToList();
        if (heads.Count == 0)
            return [];
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var result = new List<DefaultBranchFreshness>();
        foreach (var head in heads)
        {
            var label = LabelOf(head.RepositoryRemoteUrl);
            lock (_gate)
            {
                if (!_states.TryGetValue(head.RepositoryRemoteUrl, out var state))
                    continue;
                var stale = now - state.LastSuccessMs > staleAfter.TotalMilliseconds;
                var behind = !SameCommit(head.CommitSha, state.RemoteHead);
                if (state.NoSupportedCode && !stale && behind)
                    continue;
                if (state.LastFailed || state.RemoteHead is null || stale)
                {
                    result.Add(new DefaultBranchFreshness { Repository = label, Unknown = true });
                    continue;
                }
                if (!behind)
                {
                    state.UnindexedSinceMs = null;
                    state.LastIndexed = head.CommitSha;
                }
                result.Add(new DefaultBranchFreshness
                {
                    Repository = label,
                    BehindRemote = behind,
                    LagSeconds = behind ? Math.Max(0, (now - BehindSince(state, head, now)) / 1000.0) : 0
                });
            }
        }
        return result
            .GroupBy(f => f.Repository, StringComparer.Ordinal)
            .Select(g => g.Where(f => !f.Unknown).OrderByDescending(f => f.LagSeconds).FirstOrDefault() ?? g.First())
            .OrderBy(f => f.Repository, StringComparer.Ordinal)
            .ToList();
    }

    private static bool SameCommit(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
