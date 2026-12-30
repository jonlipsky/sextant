namespace Sextant.Service.Observability;

/// <summary>Share work per visibility scope. Only the caller's wait expires, never the refresh.</summary>
internal sealed class StatusRefresh<T> where T : class
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task<T>> _running = [];
    private readonly Dictionary<string, T> _last = [];

    public async Task<T?> ReadAsync(string scope, Func<Task<T>> collect, TimeSpan wait, CancellationToken ct)
    {
        Task<T> task;
        lock (_gate)
        {
            if (!_running.TryGetValue(scope, out task!))
            {
                task = _running[scope] = Task.Run(async () =>
                {
                    try
                    {
                        var value = await collect().ConfigureAwait(false);
                        lock (_gate)
                        {
                            if (_last.Count >= 64 && !_last.ContainsKey(scope))
                                _last.Remove(_last.Keys.First());
                            _last[scope] = value;
                        }
                        return value;
                    }
                    finally
                    {
                        lock (_gate)
                            _running.Remove(scope);
                    }
                });
                // All callers may have disconnected by the time a refresh fails.
                _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(wait);
        try
        {
            return await task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            lock (_gate)
                return _last.GetValueOrDefault(scope);
        }
    }
}
