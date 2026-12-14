namespace BrainstormBuddy.Tools;

/// <summary>Reserve the shared browser lazily, from the first browser action through the end
/// of its model loop. Unrelated turns do not acquire a slot. A direct voice call rents a single step.</summary>
internal sealed class BrowserTurnQueue
{
    internal static readonly BrowserTurnQueue Shared = new();
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly AsyncLocal<Sequence?> _current = new();

    internal IDisposable BeginSequence()
    {
        var previous = _current.Value;
        var sequence = new Sequence(_slot);
        _current.Value = sequence;
        return new Lease(() => { _current.Value = previous; sequence.Close(); });
    }

    internal async ValueTask<IDisposable?> EnterAsync(CancellationToken ct)
    {
        if (_current.Value is { } sequence)
        {
            return await sequence.EnterAsync(ct).ConfigureAwait(false);
        }
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(() => _slot.Release());
    }

    private sealed class Sequence(SemaphoreSlim slot)
    {
        private readonly SemaphoreSlim _entry = new(1, 1);
        private readonly object _sync = new();
        private bool _ownsSlot, _closed;
        private int _inFlight;

        public async ValueTask<IDisposable> EnterAsync(CancellationToken ct)
        {
            await _entry.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool acquire;
                lock (_sync) { ObjectDisposedException.ThrowIf(_closed, this); acquire = !_ownsSlot; }
                if (acquire) await slot.WaitAsync(ct).ConfigureAwait(false);
                lock (_sync)
                {
                    if (_closed) { if (acquire) slot.Release(); throw new OperationCanceledException(ct); }
                    _ownsSlot = true;
                    _inFlight++;
                }
                return new Lease(() => { lock (_sync) { _inFlight--; ReleaseIfFinished(); } });
            }
            finally { _entry.Release(); }
        }

        public void Close() { lock (_sync) { _closed = true; ReleaseIfFinished(); } }
        private void ReleaseIfFinished()
        {
            if (!_closed || _inFlight != 0 || !_ownsSlot) return;
            _ownsSlot = false;
            slot.Release();
        }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
