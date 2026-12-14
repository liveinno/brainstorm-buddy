using System.Collections.Concurrent;

namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockLedger
{
    private const int QueueCapacity = 16;
    // Persisted millisecond timestamps round down, so pad by one millisecond.
    private static readonly TimeSpan DispatchSpacing = TimeSpan.FromMilliseconds(1001);
    private static readonly TimeSpan LeaseWait = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, DispatchLane> Lanes = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed record Flight(string Root, bool IsRoutine)
    {
        public TaskCompletionSource<XmlStockExecutionResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DispatchLane
    {
        private readonly object _lock = new();
        private readonly LinkedList<TaskCompletionSource<Permit>> _interactive = new();
        private readonly LinkedList<TaskCompletionSource<Permit>> _background = new();
        private bool _active;

        public ConcurrentDictionary<string, Flight> Flights { get; } = new();

        public ValueTask<Permit?> EnterAsync(bool background, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (!_active)
                {
                    _active = true;
                    return ValueTask.FromResult<Permit?>(new(this));
                }
                if (_interactive.Count + _background.Count >= QueueCapacity) return ValueTask.FromResult<Permit?>(null);
                var tcs = new TaskCompletionSource<Permit>(TaskCreationOptions.RunContinuationsAsynchronously);
                var node = (background ? _background : _interactive).AddLast(tcs);
                return WaitAsync(node, ct);
            }
        }

        private async ValueTask<Permit?> WaitAsync(LinkedListNode<TaskCompletionSource<Permit>> node, CancellationToken ct)
        {
            using var registration = ct.Register(() =>
            {
                lock (_lock)
                {
                    if (node.List is not { } list) return;
                    list.Remove(node);
                    node.Value.TrySetCanceled(ct);
                }
            });
            return await node.Value.Task.ConfigureAwait(false);
        }

        private void Advance()
        {
            lock (_lock)
            {
                var next = _interactive.First ?? _background.First;
                if (next is null) _active = false;
                else
                {
                    next.List!.Remove(next);
                    next.Value.SetResult(new(this));
                }
            }
        }

        public sealed class Permit(DispatchLane lane) : IDisposable
        {
            private DispatchLane? _lane = lane;
            public void Dispose() => Interlocked.Exchange(ref _lane, null)?.Advance();
        }
    }

    private FileStream? TryLease()
    {
        try { return new FileStream(_leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when (!OperatingSystem.IsWindows() || (ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private async ValueTask<FileStream?> TakeLeaseAsync(CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var lease = TryLease();
            if (lease is not null || _time.GetElapsedTime(started) >= LeaseWait) return lease;
            await Task.Delay(TimeSpan.FromMilliseconds(100), _time, ct).ConfigureAwait(false);
        }
    }
}
