namespace Sextant.Service;

/// <summary>
/// The service's single-writer turn gate (issue #333). Waiting turns are granted one at a time, first-in first-out within
/// a lane, except for repository scheduling in the default lanes. A release hands the gate DIRECTLY to the next waiter (the gate never becomes free in between, so a
/// newcomer cannot barge in). Maintenance writes use a PRIORITY lane and take precedence over indexing. Priority is
/// bounded so productions still progress: when a priority turn ends while a lower-lane waiter is queued, that turn's
/// WHOLE hold counts toward <see cref="PriorityBurstBudget"/>; once the counted holds since the last normal turn reach
/// it, the next turn goes to a lower lane. A priority turn that ends with no lower-lane waiter counts nothing.
/// The EXPEDITED lane (issue #403) serves default-branch ensures ahead of normal feature-branch work; due refresh turns
/// (issue #444) share its repository scheduling and lead equally ranked ensures. Refreshes still count
/// toward the expedited streak, which gives queued normal work a turn after a bounded burst.
/// </summary>
internal sealed class WriteGate
{
    /// <summary>How long consecutive priority turns may hold the gate while a normal waiter is queued.</summary>
    public static readonly TimeSpan DefaultPriorityBurstBudget = TimeSpan.FromSeconds(30);

    /// <summary>Consecutive default-branch turns allowed while a feature-branch turn waits.</summary>
    public const int DefaultExpeditedStreakLimit = 8;

    private readonly Lock _lock = new();
    private readonly LinkedList<Waiter> _normal = new();
    private readonly LinkedList<Waiter> _priority = new();
    private readonly LinkedList<Waiter> _refresh = new();
    private readonly LinkedList<Waiter> _expedited = new();
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly IReadOnlyDictionary<string, int> _repositoryPriorities;
    private readonly Dictionary<string, long> _lastDefaultGrant = new(StringComparer.Ordinal);
    private long _defaultGrants;
    private bool _held;
    // Completes when the current hold ends (a release, including one handed over to a waiter).
    private TaskCompletionSource _holdReleased = NewHoldSignal();

    private static TaskCompletionSource NewHoldSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _holderTurn;
    // A closing window stops new loans but the borrower keeps its protection until Release.
    private WriterLoan? _window;
    private WriterLoan? _loan;
    private bool _maintenanceLent;
    private DateTimeOffset? _maintenanceStarted;
    private TimeSpan _maintenanceHeld;
    private Task? _borrower;
    private TaskCompletionSource? _returned;
    private bool _holderIsPriority;
    private string? _holderRepository;
    private DefaultWriteTurn? _holderDefault;
    private long? _holderJobId;
    private bool _holderIsExpedited;
    private DateTimeOffset _holderSince;
    private TimeSpan _priorityBurst;
    private int _expeditedStreak;

    public WriteGate(TimeProvider? time = null, TimeSpan? priorityBurstBudget = null, int? expeditedStreakLimit = null,
        IReadOnlyDictionary<string, int>? repositoryPriorities = null, Action<string>? log = null)
    {
        _repositoryPriorities = repositoryPriorities ?? new Dictionary<string, int>();
        _time = time ?? TimeProvider.System;
        _log = log;
        PriorityBurstBudget = priorityBurstBudget ?? DefaultPriorityBurstBudget;
        ExpeditedStreakLimit = Math.Max(1, expeditedStreakLimit ?? DefaultExpeditedStreakLimit);
    }

    public TimeSpan PriorityBurstBudget { get; }
    public int ExpeditedStreakLimit { get; }

    /// <summary>Turns waiting in the expedited lane.</summary>
    public int ExpeditedWaiters
    {
        get
        {
            lock (_lock)
                return _refresh.Count + _expedited.Count;
        }
    }

    /// <summary>1 while the gate is free, 0 while a turn holds it (the <see cref="SemaphoreSlim"/> reading it replaces).</summary>
    public int CurrentCount
    {
        get
        {
            lock (_lock)
                return _held ? 0 : 1;
        }
    }

    /// <summary>Turns waiting in the priority lane.</summary>
    public int PriorityWaiters
    {
        get
        {
            lock (_lock)
                return _priority.Count;
        }
    }

    /// <summary>Turns waiting in the normal lane.</summary>
    public int NormalWaiters
    {
        get
        {
            lock (_lock)
                return _normal.Count;
        }
    }

    /// <summary>
    /// Queues a turn. The returned task completes when the caller owns the gate, which it must then <see cref="Release"/>
    /// exactly once. Cancelling the token removes a turn that is still queued; a turn already granted stays the caller's.
    /// </summary>
    public Task WaitAsync(
        CancellationToken cancellationToken = default, bool priority = false, bool expedited = false, bool refresh = false,
        string? defaultRepository = null, DefaultWriteTurn? defaultTurn = null) =>
        Queue(cancellationToken, priority, expedited, refresh, defaultRepository, defaultTurn, null);

    // Only bounded snapshot deletion and completed-status pruning opt in. Ordinary priority
    // writes (including the retention tail) still require their own turn.
    internal Task WaitForMaintenanceAsync(CancellationToken cancellationToken) =>
        Queue(cancellationToken, true, false, false, null, null, null, maintenance: true);

    private Task Queue(CancellationToken cancellationToken, bool priority, bool expedited, bool refresh,
        string? defaultRepository, DefaultWriteTurn? defaultTurn, string? publishRepository, bool maintenance = false)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        Waiter waiter;
        lock (_lock)
        {
            if (!_held)
            {
                var granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Take(priority, expedited || refresh, granted.Task, defaultRepository, defaultTurn);
                granted.SetResult();
                return granted.Task;
            }
            waiter = new Waiter(priority, expedited || refresh, defaultRepository, _defaultGrants, defaultTurn, publishRepository, maintenance);
            waiter.Node = (priority ? _priority : refresh ? _refresh : expedited ? _expedited : _normal).AddLast(waiter);
            // Registered under the lock, so a grant (Release disposes it after taking the lock) can never run before it
            // is assigned. A token cancelled in the meantime runs Cancel inline (the lock is re-entrant).
            if (cancellationToken.CanBeCanceled)
            {
                waiter.Registration = cancellationToken.Register(() => Cancel(waiter));
                if (waiter.Node is null)
                    waiter.Registration.Dispose();
            }
            if (publishRepository != null || maintenance)
                TryLendLocked();
        }
        return waiter.Turn.Task;
    }

    /// <summary>Blocks until the caller owns the gate (synchronous callers only).</summary>
    public void Wait(
        CancellationToken cancellationToken = default, bool priority = false, bool expedited = false, bool refresh = false) =>
        WaitAsync(cancellationToken, priority, expedited, refresh).GetAwaiter().GetResult();

    /// <summary>Ends the current turn and hands the gate to the next waiter, if any.</summary>
    public void Release()
    {
        Waiter? next;
        TaskCompletionSource released;
        lock (_lock)
        {
            if (!_held)
                throw new SemaphoreFullException("The write gate was released more often than it was taken.");
            if (_borrower != null)
            {
                if (_maintenanceStarted is { } started)
                {
                    _maintenanceHeld += _time.GetUtcNow() - started;
                    _maintenanceStarted = null;
                }
                _borrower = null;
                _loan = null;
                _returned!.SetResult();
                _returned = null;
                TryLendLocked();
                return;
            }
            released = _holdReleased;

            if (_holderIsPriority && _normal.Count + _refresh.Count + _expedited.Count > 0)
                _priorityBurst += _time.GetUtcNow() - _holderSince;

            if (_normal.Count == 0)
                _expeditedStreak = 0;
            else if (_holderIsExpedited)
                _expeditedStreak++;

            if (_holderDefault is { } work)
            {
                var outcome = _holderJobId is long jobId ? $"produced job_id={jobId}" : $"unused reason={work.UnusedReason}";
                _log?.Invoke($"default_write_released repository={_holderRepository} {work.Describe()} outcome={outcome}");
            }

            next = PickNext();
            if (next is null)
            {
                _held = false;
                _holderDefault = null;
                _holderRepository = null;
                _holderJobId = null;
                _holderIsPriority = false;
                _holderIsExpedited = false;
                _priorityBurst = TimeSpan.Zero;
                _expeditedStreak = 0;
            }
            else
            {
                next.Node!.List!.Remove(next.Node);
                next.Node = null;
                Take(next.Priority, next.Expedited, next.Turn.Task, next.Repository, next.DefaultTurn);
            }
        }
        released.TrySetResult();
        if (next is not null)
        {
            next.Registration.Dispose();
            next.Turn.TrySetResult();
        }
    }

    /// <summary>
    /// A task that completes when the hold current at the call ends (already completed when the gate is free). Used
    /// to look at the gate after the writer that produced a job has released it, not while it is still finishing.
    /// </summary>
    internal Task CurrentHoldReleased
    {
        get
        {
            lock (_lock)
                return _held ? _holdReleased.Task : Task.CompletedTask;
        }
    }

    // Caller holds _lock. Priority first, unless it has used up its burst while a normal waiter is queued.
    private Waiter? PickNext()
    {
        var lower = PickLower();
        var priority = _priority.First?.Value;
        if (priority is null)
            return lower;
        if (lower is null || _priorityBurst < PriorityBurstBudget)
            return priority;
        return lower;
    }

    private Waiter? PickLower()
    {
        var normal = _normal.First?.Value;
        if (normal is not null && _expeditedStreak >= ExpeditedStreakLimit)
            return normal;
        return PickDefault() ?? normal;
    }

    private Waiter? PickDefault()
    {
        var waiters = _refresh.Concat(_expedited);
        var oldestWaitingSince = long.MaxValue;
        foreach (var waiter in waiters)
        {
            if (waiter.Repository is { } repository)
                oldestWaitingSince = Math.Min(oldestWaitingSince,
                    Math.Max(waiter.QueuedAfterGrant, _lastDefaultGrant.GetValueOrDefault(repository)));
        }

        // A production restarts the waiting interval for that repository's next turn. A repository
        // that already went during any other repository's interval cannot go again yet.
        // Rank eligible repositories by priority, then by existing refresh/FIFO order.
        Waiter? best = null;
        var bestPriority = int.MinValue;
        foreach (var waiter in waiters)
        {
            var priority = 0;
            if (waiter.Repository is { } repository)
            {
                if (_lastDefaultGrant.GetValueOrDefault(repository) > oldestWaitingSince)
                    continue;
                priority = _repositoryPriorities.GetValueOrDefault(repository);
            }
            if (best is null || priority > bestPriority)
            {
                best = waiter;
                bestPriority = priority;
            }
        }
        return best;
    }

    // Caller holds _lock.
    private void Take(bool priority, bool expedited, Task turn, string? repository, DefaultWriteTurn? defaultTurn)
    {
        if (_refresh.Count == 0 && _expedited.Count == 0)
            _lastDefaultGrant.Clear();
        if (!priority && expedited)
        {
            var repositoryPriority = repository is null ? 0 : _repositoryPriorities.GetValueOrDefault(repository);
            _log?.Invoke($"default_write_granted repository={repository ?? "(unknown)"} priority={repositoryPriority} {defaultTurn?.Describe() ?? "kind=unspecified intent_id=none"}");
        }
        _held = true;
        if (_holdReleased.Task.IsCompleted)
            _holdReleased = NewHoldSignal();
        _holderTurn = turn;
        _holderIsPriority = priority;
        _holderRepository = repository;
        _holderDefault = defaultTurn;
        _holderJobId = null;
        _holderIsExpedited = !priority && expedited;
        _holderSince = _time.GetUtcNow();
        _maintenanceHeld = TimeSpan.Zero;
        if (priority)
            return;
        _priorityBurst = TimeSpan.Zero;
        if (!expedited)
            _expeditedStreak = 0;
    }

    // Open only outside a transaction, with no live readers. Closing stops new loans and ALWAYS
    // waits for the borrower, even on cancellation or an exception in the local worker.
    internal IAsyncDisposable AllowExternalPublish(Task turn, string repository, Action checkLease, long? runId = null,
        IReadOnlySet<long>? providerRepositories = null)
    {
        lock (_lock)
        {
            if (!_held || _holderTurn != turn || _borrower != null || _window != null)
                throw new InvalidOperationException("Only the local writer can lend its turn.");
            _window = new WriterLoan(repository, runId, providerRepositories);
            _maintenanceLent = false;
            TryLendLocked();
            return new PublishWindow(this, checkLease);
        }
    }

    private sealed class PublishWindow(WriteGate gate, Action checkLease) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Task? returned;
            lock (gate._lock)
            {
                gate._window = null;
                returned = gate._returned?.Task;
            }
            if (returned != null) await returned.ConfigureAwait(false);
            checkLease();
        }
    }

    // Uploads always have first choice. Admit at most one maintenance batch per checkpoint.
    // Across a production, stop granting maintenance once it has used 5% of elapsed time
    // (one batch can cross the threshold). Long builds keep earning time as they progress.
    private void TryLendLocked()
    {
        if (_window is not { } window || _borrower != null || _priority.Count == 0) return;
        var next = _priority.FirstOrDefault(w => w.PublishRepository != null && w.PublishRepository != window.Repository);
        if (next == null && !_maintenanceLent && _maintenanceHeld <= (_time.GetUtcNow() - _holderSince) / 20)
            next = _priority.FirstOrDefault(w => w.Maintenance);
        if (next == null) return;
        if (next.Maintenance)
        {
            _maintenanceLent = true;
            _maintenanceStarted = _time.GetUtcNow();
        }
        _priority.Remove(next.Node!);
        next.Node = null;
        // A racing cancellation sees the detached node. Never wait for its callback under _lock.
        next.Registration.Unregister();
        _borrower = next.Turn.Task;
        _loan = window;
        _returned = NewHoldSignal();
        next.Turn.SetResult();
    }

    internal sealed record WriterLoan(string Repository, long? RunId, IReadOnlySet<long>? ProviderRepositories);

    internal WriterLoan? CurrentLoan
    {
        get { lock (_lock) return _loan; }
    }

    internal long? LendingRunId => CurrentLoan?.RunId;

    internal bool IsBorrowed(Task turn)
    {
        lock (_lock) return _borrower == turn;
    }

    // A suspended production resumes at the back of the queue. Restore its logical
    // turn so the original caller can still verify ownership and release it once.
    // A short continuation (publishing an uploaded external artifact) may resume as priority, so it does not wait
    // behind every queued production for a write that takes seconds.
    internal async Task ResumeAsync(Task original, bool priority = false, string? publishRepository = null)
    {
        var replacement = Queue(CancellationToken.None, priority || publishRepository != null, false, false, null, null, publishRepository);
        await replacement.ConfigureAwait(false);
        lock (_lock)
        {
            if (_borrower == replacement) _borrower = original;
            else if (_holderTurn == replacement) _holderTurn = original;
            else throw new InvalidOperationException("Lost resumed turn");
        }
    }

    internal void RecordProduction(Task? turn, long jobId)
    {
        lock (_lock)
        {
            if (!_held || !_holderIsExpedited || !ReferenceEquals(turn, _holderTurn) || _holderJobId is not null)
                return;
            // A stale or attach-only turn did not give the repository a production slot.
            _holderJobId = jobId;
            if (_holderRepository is { } repository)
                _lastDefaultGrant[repository] = ++_defaultGrants;
        }
    }

    internal bool Produced(Task turn)
    {
        lock (_lock)
            return _held && ReferenceEquals(turn, _holderTurn) && _holderJobId is not null;
    }

    internal bool Owns(Task? turn)
    {
        lock (_lock)
            return _held && turn is not null &&
                ReferenceEquals(turn, _borrower ?? (_window == null ? _holderTurn : null));
    }

    private void Cancel(Waiter waiter)
    {
        lock (_lock)
        {
            if (waiter.Node is null)
                return;
            waiter.Node.List!.Remove(waiter.Node);
            waiter.Node = null;
        }
        waiter.Registration.Dispose();
        waiter.Turn.TrySetCanceled();
    }

    private sealed class Waiter(bool priority, bool expedited, string? repository, long queuedAfterGrant, DefaultWriteTurn? defaultTurn,
        string? publishRepository, bool maintenance)
    {
        public bool Maintenance { get; } = maintenance;
        public string? PublishRepository { get; } = publishRepository;
        public string? Repository { get; } = repository;
        public DefaultWriteTurn? DefaultTurn { get; } = defaultTurn;
        public long QueuedAfterGrant { get; } = queuedAfterGrant;
        public bool Priority { get; } = priority;
        public bool Expedited { get; } = expedited;
        public TaskCompletionSource Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
    }
}

internal sealed class DefaultWriteTurn(string kind, long? intentId = null, string? admissionId = null)
{
    private long _intentId = intentId ?? 0;

    public string UnusedReason { get; set; } = "not_started";

    public void SetIntent(long id) => Interlocked.Exchange(ref _intentId, id);

    public string Describe()
    {
        var id = Interlocked.Read(ref _intentId);
        return $"kind={kind} intent_id={(id == 0 ? "none" : id.ToString())} admission_id={admissionId ?? "none"}";
    }
}
