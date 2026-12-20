namespace TeamSlopworks.Application.Diagnostics;

public sealed class CorrelationContext : ICorrelationContext
{
    private sealed record ScopeState(string? CorrelationId, Guid? JobId);

    private readonly AsyncLocal<ScopeState?> _current = new();

    public string? CorrelationId => _current.Value?.CorrelationId;

    public Guid? JobId => _current.Value?.JobId;

    // A null correlation ID clears it (for legacy jobs); a null job ID inherits it.
    public IDisposable BeginScope(string? correlationId, Guid? jobId = null)
    {
        var previous = _current.Value;
        _current.Value = new ScopeState(correlationId, jobId ?? previous?.JobId);
        return new ScopeDisposable(this, previous);
    }

    private sealed class ScopeDisposable(CorrelationContext owner, ScopeState? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner._current.Value = previous;
        }
    }
}
